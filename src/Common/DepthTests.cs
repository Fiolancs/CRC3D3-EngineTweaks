using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace CRC3D_RenderOptimize.Common;

/// <summary>
/// Someone who wants to know what the main camera can see. Any number of them share one test per frame. What goes
/// wrong in one of them only ends that one.
/// </summary>
internal sealed class DepthTestUser(DepthTestUser.AddFunction add, DepthTestUser.ReceiveFunction receive, Action jumped, Action<string> fail)
{
    /// <summary>Returns what Receive needs to understand the results, or null if there is nothing to test.</summary>
    public delegate object AddFunction(DepthTests.BoxList boxes, ref RenderingData renderingData);
    /// <summary>Called once for each request. test is null if there is no result, or none that still means anything.</summary>
    public delegate void ReceiveFunction(object request, DepthTests.Test test, uint[] results, int start);

    public readonly AddFunction Add = add;
    public readonly ReceiveFunction Receive = receive;
    /// <summary>The main camera is somewhere else now, and nothing is known about what it sees.</summary>
    public readonly Action Jumped = jumped;
    public readonly Action<string> Fail = fail;
}

/// <summary>
/// Compares boxes with the depth buffer that a camera just rendered, in a compute shader (native/culling.hlsl). The
/// answer arrives about two frames later.
/// </summary>
internal static unsafe class DepthTests
{
    private const int PollEvent = 1000; // any ID that is not a slot
    private const int MaxExtra = 36; // of the 48 slots in culling.cpp, so that the main camera always gets one
    private const float JumpDistance = 2f, JumpAngle = 25f;
    // Event IDs of views, the same as in culling.cpp.
    private const int MaxViews = 256, FirstViewEvent = 100000, EventsPerSlot = MaxViews + 1;
    public const int MaxDirections = 4, MaxSpheres = 16; // same as in culling.cpp

    // Bits 0-1 of a result: the object itself. Bits 2-3: what its shadow can fall on.
    public const int OnScreen = 1, Occluded = 2, NearScreen = 3; // 0: far off screen
    public const int Tiny = 16; // only hidden because of its size
    public const int PartOnScreen = 64; // in a view, for a box with parts

    [StructLayout(LayoutKind.Sequential)]
    public struct Box
    {
        public Vector3 Center, Extents; // a negative size makes it a sphere
    }

    /// <summary>All lights whose shadows matter. The same layout as in culling.cpp.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Lights
    {
        public fixed float Directions[4 * MaxDirections];
        public fixed float Spheres[4 * MaxSpheres]; // center, range
        public int DirectionCount, SphereCount;
        public float Drop;
    }

    /// <summary>The same layout as in culling.cpp.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct View
    {
        public Matrix4x4 ViewProjection;
        public int FirstX, FirstY, LastX, LastY;
        public int FirstBox, BoxCount, Mark;
        public float MinPixels, Guard;
    }

    /// <summary>What is in a box, see MeshParts. The same layout as in culling.cpp.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Content
    {
        public int Instance, FirstPart, PartCount, Kind;
    }

    /// <summary>From the mesh to the world. The same layout as in culling.cpp.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Instance
    {
        public Vector4 X, Y, Z;
    }

    public sealed class BoxList
    {
        private readonly Box[] own = new Box[Capacity];
        public Box[] Items { get; private set; }
        public int Count { get; private set; }
        public Lights Lights; // for boxes that cast shadows
        public float MinPixels, Guard;
        internal readonly View[] Views = new View[MaxViews];
        internal int ViewCount;

        public void Clear()
        {
            Items = own;
            Count = ViewCount = 0;
            Lights = default;
            MinPixels = 0;
        }

        public bool Add(Vector3 center, Vector3 extents)
        {
            if (Count >= Items.Length)
                return false;
            Items[Count++] = new Box { Center = center, Extents = extents };
            return true;
        }

        /// <summary>For SubmitViews: some of the boxes belong to a view. Those that are too many are not tested.</summary>
        public void AddView(in InnerView view, int firstBox, int boxCount)
        {
            if (ViewCount < MaxViews)
                Views[ViewCount++] = new View
                {
                    ViewProjection = view.ViewProjection,
                    FirstX = (int)view.Area.x,
                    FirstY = (int)view.Area.y,
                    LastX = (int)view.Area.z,
                    LastY = (int)view.Area.w,
                    FirstBox = firstBox,
                    BoxCount = boxCount,
                    Mark = view.Mark,
                    MinPixels = MinPixels,
                    Guard = Guard,
                };
        }

        /// <summary>For many boxes. The array has to have the full capacity: the others put theirs behind them, to save a copy.</summary>
        public void Add(Box[] boxes, int count)
        {
            if (Count == 0 && boxes.Length >= Items.Length)
                Items = boxes;
            else
                Array.Copy(boxes, 0, Items, Count, count);
            Count += count;
        }
    }

    public sealed class Test
    {
        public int Id, Frame;
        public Vector3 Position;
        public Quaternion Rotation;
        public float GpuMs;
        internal bool IsExtra;
        internal readonly List<(DepthTestUser User, object Request, int Start)> Parts = [];
    }

    // Pointers, because Mono copies whole arrays element by element: 2.6 ms for the boxes.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SubmitFunction(Box* boxes, int count, ref Matrix4x4 viewProjection, Lights* lights,
        float minPixels, IntPtr depth, int id);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SubmitViewsFunction(Box* boxes, Content* contents, int count, Instance* instances, int instanceCount, View* views, int viewCount, int id);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int FetchFunction(uint* results, int capacity, out int id, out float gpuMs);

    private static readonly List<DepthTestUser> users = [];
    private static readonly Queue<Test> inFlight = [];
    private static readonly Stack<Test> spare = [];
    private static readonly Stopwatch watch = new();

    private static FieldInfo depthTexture;
    private static TestPass pass;
    private static IntPtr renderEvent;
    private static SubmitFunction submit;
    private static FetchFunction fetch;
    private static SubmitViewsFunction submitViews;
    private static int viewSlot = -1, viewCount;
    private static Native.GetIntFunction takeError, takeViewError;
    private static uint[] results;
    private static BoxList mainBoxes, extraBoxes;
    private static int mainFrame = -1, validFrom, lastId, extras;
    private static float lastFieldOfView, gpuMs;
    private static int framesLate, received, jumps;
    private static double cpuMs;

    /// <summary>The tests of views do not work. All others may.</summary>
    public static Action<string> ViewsFailed;
    public static int Capacity { get; private set; }
    /// <summary>Why there are no tests, or null.</summary>
    public static string Problem { get; private set; } = "not started";
    /// <summary>The main camera in this frame.</summary>
    public static Vector3 Position { get; private set; }
    public static Quaternion Rotation { get; private set; }

    public static void Install()
    {
        if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11)
            throw new NotSupportedException($"needs Direct3D 11, not {SystemInfo.graphicsDeviceType}");
        depthTexture = AccessTools.Field(typeof(UniversalRenderer), "m_DepthTexture") ?? throw new MissingFieldException("m_DepthTexture");
        renderEvent = Native.Load<Native.GetPointerFunction>("CullGetRenderEvent")();
        submit = Native.Load<SubmitFunction>("CullSubmit");
        submitViews = Native.Load<SubmitViewsFunction>("CullSubmitViews");
        takeViewError = Native.Load<Native.GetIntFunction>("CullTakeViewError");
        fetch = Native.Load<FetchFunction>("CullFetch");
        takeError = Native.Load<Native.GetIntFunction>("CullTakeError");
        Capacity = Native.Load<Native.GetIntFunction>("CullGetCapacity")();
        results ??= new uint[Capacity];
        mainBoxes ??= new BoxList();
        extraBoxes ??= new BoxList();
        // URP has copied the depth of all opaque objects by then.
        pass ??= new TestPass { renderPassEvent = RenderPassEvent.BeforeRenderingTransparents };
        validFrom = Time.frameCount;
        Problem = null;
    }

    /// <summary>What needs the tests can ask here, and leave the game alone if they cannot run.</summary>
    public static void Require()
    {
        if (Problem != null)
            throw new InvalidOperationException($"the depth tests do not run: {Problem}");
    }

    public static void Fail(string reason)
    {
        Problem = reason;
        Feature.Log.LogError($"There are no depth tests: {reason}");
    }

    public static void Uninstall() => Problem = "not started";

    public static void Add(DepthTestUser user) => users.Add(user);

    public static void Remove(DepthTestUser user) => users.Remove(user);

    // ---- Results ----

    /// <summary>Hands out what has arrived, before anyone needs it for this frame.</summary>
    public static void BeforeMain(ref CameraData cameraData)
    {
        // Screenshots render the main camera again within the frame.
        if (Problem != null || mainFrame == Time.frameCount)
            return;
        mainFrame = Time.frameCount;
        try
        {
            int error = takeError();
            if (error != 0)
            {
                Fail(error < 0 ? $"cannot read depth format {-error}" : $"Direct3D call failed at culling.cpp:{error}");
                return;
            }
            error = takeViewError();
            if (error != 0)
                ViewsFailed?.Invoke(error < 0 ? $"cannot read depth and stencil of format {-error}" : $"Direct3D call failed at culling.cpp:{error}");
            CheckJump(cameraData.camera);
            while (Fetch(out int id, out float time))
            {
                while (inFlight.Count > 0 && inFlight.Peek().Id < id)
                    Deliver(TakeOldest(), valid: false);
                if (inFlight.Count == 0 || inFlight.Peek().Id != id)
                    continue;
                Test test = TakeOldest();
                test.GpuMs = time;
                if (!test.IsExtra)
                {
                    gpuMs = time;
                    framesLate = Time.frameCount - test.Frame;
                    received++;
                }
                Deliver(test, valid: test.Frame >= validFrom);
            }
            cameraData.renderer.EnqueuePass(pass);
        }
        catch (Exception exception)
        {
            Fail(exception.ToString());
        }
    }

    private static void CheckJump(Camera camera)
    {
        camera.transform.GetPositionAndRotation(out Vector3 position, out Quaternion rotation);
        bool jumped = (position - Position).sqrMagnitude > JumpDistance * JumpDistance || Quaternion.Angle(rotation, Rotation) > JumpAngle
            || Mathf.Abs(camera.fieldOfView - lastFieldOfView) > 10f;
        Position = position;
        Rotation = rotation;
        lastFieldOfView = camera.fieldOfView;
        if (!jumped)
            return;
        jumps++;
        validFrom = Time.frameCount;
        foreach (DepthTestUser user in users)
            try
            {
                user.Jumped();
            }
            catch (Exception exception)
            {
                user.Fail(exception.ToString());
            }
    }

    private static bool Fetch(out int id, out float time)
    {
        fixed (uint* target = results)
            return fetch(target, results.Length, out id, out time) != 0;
    }

    private static Test TakeOldest()
    {
        Test test = inFlight.Dequeue();
        if (test.IsExtra)
            extras--;
        return test;
    }

    private static void Deliver(Test test, bool valid)
    {
        foreach ((DepthTestUser user, object request, int start) in test.Parts)
            try
            {
                if (users.Contains(user))
                    user.Receive(request, valid ? test : null, results, start);
            }
            catch (Exception exception)
            {
                user.Fail(exception.ToString());
            }
        test.Parts.Clear();
        spare.Push(test);
    }

    // ---- Tests ----

    private sealed class TestPass : ScriptableRenderPass
    {
        public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
        {
            if (Problem != null)
                return;
            try
            {
                TestMain(context, ref renderingData);
            }
            catch (Exception exception)
            {
                Fail(exception.ToString());
            }
        }
    }

    private static void TestMain(ScriptableRenderContext context, ref RenderingData renderingData)
    {
        RenderTexture texture = DepthOf(ref renderingData.cameraData);
        Test test = NewTest(isExtra: false);
        mainBoxes.Clear();
        if (texture != null)
            foreach (DepthTestUser user in users)
            {
                int start = mainBoxes.Count;
                try
                {
                    if (user.Add(mainBoxes, ref renderingData) is { } request)
                        test.Parts.Add((user, request, start));
                }
                catch (Exception exception)
                {
                    user.Fail(exception.ToString());
                }
            }
        Send(context, ref renderingData.cameraData, texture, test, mainBoxes);
    }

    /// <summary>A test against the depth buffer of another view, in a pass of that view. Without shadows.</summary>
    public static void TestOther(ScriptableRenderContext context, ref CameraData cameraData, DepthTestUser user, object request, List<Bounds> boxes)
    {
        RenderTexture texture = DepthOf(ref cameraData);
        if (Problem != null || texture == null || extras >= MaxExtra)
        {
            user.Receive(request, null, results, 0);
            return;
        }
        Test test = NewTest(isExtra: true);
        extraBoxes.Clear();
        foreach (Bounds box in boxes)
            extraBoxes.Add(box.center, box.extents);
        test.Parts.Add((user, request, 0));
        Send(context, ref cameraData, texture, test, extraBoxes);
    }

    /// <summary>
    /// A test of several views inside the main camera's image, each against the depth where its mark is. It runs
    /// piece by piece while the image is drawn: TestView for each, then FinishViews. contents has one for each box.
    /// </summary>
    public static void SubmitViews(BoxList boxes, Content[] contents, Instance[] instances, int instanceCount, DepthTestUser user, object request)
    {
        Test test = NewTest(isExtra: true);
        test.Parts.Add((user, request, 0));
        viewSlot = -1;
        viewCount = boxes.ViewCount;
        if (Problem == null && boxes.Count > 0 && viewCount > 0 && extras < MaxExtra)
        {
            test.Id = ++lastId;
            fixed (Box* first = boxes.Items)
            fixed (Content* content = contents)
            fixed (Instance* instance = instances)
            fixed (View* views = boxes.Views)
                viewSlot = submitViews(first, content, boxes.Count, instance, instanceCount, views, viewCount, test.Id);
        }
        if (viewSlot < 0)
        {
            Deliver(test, valid: false);
            return;
        }
        inFlight.Enqueue(test);
        extras++;
    }

    public static void TestView(CommandBuffer commands, int view)
    {
        if (viewSlot >= 0 && view < viewCount)
            commands.IssuePluginEvent(renderEvent, FirstViewEvent + viewSlot * EventsPerSlot + view);
    }

    public static void FinishViews(CommandBuffer commands)
    {
        if (viewSlot >= 0)
            commands.IssuePluginEvent(renderEvent, FirstViewEvent + viewSlot * EventsPerSlot + MaxViews);
        viewSlot = -1;
    }

    private static Test NewTest(bool isExtra)
    {
        Test test = spare.Count > 0 ? spare.Pop() : new Test();
        test.IsExtra = isExtra;
        test.Frame = Time.frameCount;
        test.Position = Position;
        test.Rotation = Rotation;
        return test;
    }

    private static RenderTexture DepthOf(ref CameraData cameraData) => ((RTHandle)depthTexture.GetValue(cameraData.renderer))?.rt;

    private static void Send(ScriptableRenderContext context, ref CameraData cameraData, RenderTexture texture, Test test, BoxList boxes)
    {
        int slot = -1;
        if (boxes.Count > 0)
        {
            watch.Restart();
            // Depending on the pass that wrote it, this is a real depth buffer or a color texture holding depth.
            IntPtr pointer = texture.graphicsFormat == UnityEngine.Experimental.Rendering.GraphicsFormat.None
                ? texture.GetNativeDepthBufferPtr() : texture.GetNativeTexturePtr();
            Matrix4x4 viewProjection = GL.GetGPUProjectionMatrix(cameraData.GetProjectionMatrix(), true) * cameraData.GetViewMatrix();
            test.Id = ++lastId;
            fixed (Box* first = boxes.Items)
            fixed (Lights* lights = &boxes.Lights)
                slot = submit(first, boxes.Count, ref viewProjection, lights, boxes.MinPixels, pointer, test.Id);
            cpuMs += watch.Elapsed.TotalMilliseconds;
        }
        if (slot >= 0)
        {
            inFlight.Enqueue(test);
            if (test.IsExtra)
                extras++;
        }
        else
        {
            Deliver(test, valid: false);
            // Finished tests are only collected on the render thread.
            if (inFlight.Count == 0)
                return;
        }
        CommandBuffer commands = CommandBufferPool.Get("Depth tests");
        commands.IssuePluginEvent(renderEvent, slot >= 0 ? slot : PollEvent);
        context.ExecuteCommandBuffer(commands);
        CommandBufferPool.Release(commands);
    }

    public static string DescribeAndReset(int perFrame)
    {
        if (Problem != null)
            return "no depth tests";
        string text = $"{received} depth tests in {perFrame} frames, {framesLate} frames late, camera jumps {jumps}, GPU {gpuMs:0.00} ms, CPU {cpuMs / perFrame:0.00} ms/frame";
        ResetCounts();
        return text;
    }

    public static void ResetCounts()
    {
        received = jumps = 0;
        cpuMs = 0;
    }
}
