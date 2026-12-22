using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using BepInEx.Logging;
using HarmonyLib;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace CRC3D_RenderOptimize;

internal struct CullingStats
{
    public int Objects, Moving, InView, InViewDraws, Hidden, HiddenDraws, ShadowsOff, Npcs, NpcsHidden, FramesLate;
    public float GpuMs;
}

/// <summary>
/// Replaces the game's occlusion culling. Every frame, a compute shader (native/culling.hlsl) compares the
/// bounding box of every background object with the depth buffer the main camera just rendered. The answer
/// arrives about two frames later. An object then is in one of three states:
///
///  - Visible: untouched. Unity still does its own frustum culling.
///  - ShadowOnly: the object is hidden, but what its shadow can fall on is not.
///  - Off: neither can be seen.
///
/// The test only speaks for the main camera. While a mirror renders, whatever is in the mirror's part of the
/// view is shown again (see Mirrors), and while any other camera renders, everything is.
/// </summary>
internal static unsafe class GpuCulling
{
    private const string Library = "CRC3D_Culling.dll";
    private const int PollEvent = 1000; // any ID that is not a slot
    private const int StillPerFrame = 400, HiddenPerFrame = 200, MovingPerFrame = 600; // bounds read per frame, about 1 us each
    private const int StillAfter = 60; // reads without movement
    private const int MaxHidesPerFrame = 2000;
    private const float ScanInterval = 30f, LoadingScanInterval = 5f;
    private const float JumpDistance = 2f, JumpAngle = 25f;
    // Since the last result. The zone around the screen that the shader watches is about 8 degrees wide.
    private const float TurnDistance = 0.3f, TurnAngle = 4f;
    private const int MaxResultAge = 8; // frames
    private const int MaxMirrorTests = 36; // of the 48 slots in culling.cpp, so that the main camera always gets one
    private const int MaxDirections = 4, MaxSpheres = 16; // same as in culling.cpp
    private const int LightTimeout = 10; // frames
    private const int Tiny = 16; // only hidden because of its size
    private const float MinParticleSize = 0.5f;
    private const int MainCameraTimeout = 10; // frames
    private const float DecalHold = 1f;

    private const byte Visible = 0, ShadowOnly = 1, Off = 2;
    private const byte Casts = 1, Alive = 2;
    private const int OnScreen = 1, Occluded = 2, NearScreen = 3; // 0: far off screen

    private sealed class Candidate
    {
        public Renderer Renderer;
        public GameObject Object;
        public ShadowCastingMode ShadowMode;
        public Vector3 Center, Extents;
        public int Index, Layer, Draws, Scan, HiddenIndex = -1, StillFor = StillAfter;
        public byte State;
        public ParticleSystem Particles;
        public bool Gated, Moving, Shown;
        public bool IsMirror; // never hidden: a single quad, and it would come back too late
        public byte ShownAs; // instead of State, while Shown
        public bool Mover; // a door, an elevator or something animated: read every frame even while it stands still
    }

    /// <summary>All objects of the loaded world. Results refer to it by index, so it is replaced as a whole.</summary>
    private sealed class World
    {
        public Candidate[] Items = [];
        public Box[] Boxes = [];
        public byte[] Flags = [], Votes = [], Results = [];
        public byte[] Hidden = []; // 0: visible, 1: hidden, 2: hidden with its shadow
        public int Layers;
    }

    private sealed class Test
    {
        public int Id, Frame;
        public Vector3 Position;
        public Quaternion Rotation;
        public World World; // null: only the mirrors in a mirror
        public readonly List<long> Mirrors = [];
        public readonly List<(int Slot, Bounds Bounds, bool IsPlane)> Npcs = []; // a plane is a mirror, otherwise a character
        public readonly List<(DecalProjector Decal, Vector3 Center, float Radius)> Decals = [];
        public readonly List<long> MainMirrors = []; // in the main camera's own view
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Box
    {
        public Vector3 Center, Extents;
    }

    /// <summary>All lights whose shadows matter. The same layout as in culling.cpp.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Lights
    {
        public fixed float Directions[4 * MaxDirections];
        public fixed float Spheres[4 * MaxSpheres]; // center, range
        public int DirectionCount, SphereCount;
        public float Drop;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr GetPointerFunction();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int GetIntFunction();

    // Pointers, because Mono copies whole arrays element by element: 2.6 ms for the boxes.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SubmitFunction(Box* boxes, int count, ref Matrix4x4 viewProjection, Lights* lights,
        float minPixels, IntPtr depth, int id);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int FetchFunction(uint* results, int capacity, out int id, out float gpuMs);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int FindInsideFunction(Box* boxes, byte* modes, int count, Vector4* planes, int planeCount, Lights* lights, int* found);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string path);

    [DllImport("kernel32", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern IntPtr GetProcAddress(IntPtr library, string name);

    private static readonly Dictionary<Renderer, Candidate> known = [];
    private static readonly List<Renderer> found = [];
    private static readonly Dictionary<Transform, bool> movers = []; // only during a scan
    private static readonly List<Material> materials = [];
    private static readonly List<Candidate> hidden = [], moving = [];
    private static readonly Queue<Test> inFlight = [];
    private static readonly Stack<Test> spare = [];
    private static readonly HashSet<int> hiddenNpcs = [];
    private static readonly Dictionary<DecalProjector, float> decalSeen = [];
    private static readonly HashSet<string> otherCameras = [];
    private static readonly Dictionary<Light, int> shadowLights = []; // and the frame they were last in a view
    private static readonly List<Light> oldLights = [];
    private static readonly List<Vector3> sunDirections = [];
    private static readonly List<Candidate> shown = [];
    private static readonly List<Bounds> mirrorBounds = [];
    private static readonly Box[] mirrorBoxes = new Box[64];
    private static readonly Stopwatch watch = new();

    private static FieldInfo depthTexture;
    private static ManualLogSource log;
    private static Harmony ownHarmony, mirrorHarmony;
    private static TestPass pass, mirrorPass;
    private static IntPtr renderEvent;
    private static SubmitFunction submit;
    private static FetchFunction fetch;
    private static FindInsideFunction findInside;
    private static int[] inside;
    private static bool inMirror;
    private static GetIntFunction takeError;
    private static int capacity;
    private static uint[] results;

    private static World world = new();
    private static OcclusionCullingMgr manager;
    private static float nextScan;
    private static int scans, stillCursor, hiddenCursor, movingCursor;
    private static int mainFrame = -1000, validFrom;
    private static int lastTestId;
    private static float otherCameraTime = float.MinValue;
    private static Lights lights;
    private static int mirrorTests; // in flight
    private static int resultFrame;
    private static Vector3 lastPosition, resultPosition;
    private static Quaternion lastRotation, resultRotation;
    private static float lastFieldOfView, gpuMs;
    private static int framesLate, npcCount;

    // Since the last log line.
    private static int frames, tests, jumps;
    private static long revealedObjects;
    private static long hides, shows, late, turned, unanswered;
    private static double cpuMs;

    public static bool Enabled, CullShadows;
    public static int HideAfter;
    public static float MinPixels, CharacterRadius, ShadowDrop;
    public static string Problem { get; private set; }
    public static bool Running => GameCulling.Active;

    public static void Install(Harmony harmony, string folder, ManualLogSource logger)
    {
        log = logger;
        Problem = null;
        ownHarmony = harmony;
        mirrorHarmony = new Harmony(harmony.Id + ".mirrors");
        try
        {
            depthTexture = AccessTools.Field(typeof(UniversalRenderer), "m_DepthTexture") ?? throw new MissingFieldException("m_DepthTexture");
            string path = Path.Combine(folder, Library);
            if (!File.Exists(path))
                throw new FileNotFoundException($"{Library} has to be next to the plugin, in {folder}");
            IntPtr library = LoadLibraryW(path);
            if (library == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error());

            // Earlier versions had the same file name with other parameters.
            if (GetProcAddress(library, "CullGetVersion") == IntPtr.Zero || Load<GetIntFunction>(library, "CullGetVersion")() != 7)
                throw new InvalidOperationException($"{Library} is from another version, copy both files");
            renderEvent = Load<GetPointerFunction>(library, "CullGetRenderEvent")();
            submit = Load<SubmitFunction>(library, "CullSubmit");
            fetch = Load<FetchFunction>(library, "CullFetch");
            findInside = Load<FindInsideFunction>(library, "CullFindInside");
            takeError = Load<GetIntFunction>(library, "CullTakeError");
            capacity = Load<GetIntFunction>(library, "CullGetCapacity")();
            results = new uint[capacity];
            inside = new int[capacity];

            GameCulling.Install(harmony, logger);
            // Private, but every camera goes through it, including the mirrors, which raise no camera events.
            MethodInfo render = AccessTools.DeclaredMethod(typeof(UniversalRenderPipeline), "RenderSingleCamera",
                [typeof(ScriptableRenderContext), typeof(CameraData).MakeByRefType()]) ?? throw new MissingMethodException("RenderSingleCamera");
            Mirrors.Install(mirrorHarmony, logger);
            StencilMirrors.Install(library, logger);
            harmony.Patch(render, new HarmonyMethod(typeof(GpuCulling), nameof(BeforeCamera)), new HarmonyMethod(typeof(GpuCulling), nameof(AfterCamera)));
        }
        catch (Exception exception)
        {
            harmony.UnpatchSelf();
            Mirrors.Uninstall(mirrorHarmony);
            StencilMirrors.Uninstall();
            Problem = exception.Message;
            log.LogError($"GPU culling is off, the game's own keeps running: {exception}");
            return;
        }
        // URP has copied the depth of all opaque objects by then.
        pass = new TestPass(RenderPassEvent.BeforeRenderingTransparents);
        // Unity may forget that triangles are flipped when it runs a plugin event, and mirrors depend on that.
        // So only when the mirror is finished.
        mirrorPass = new TestPass(RenderPassEvent.AfterRendering + 10);
        RenderPipelineManager.beginContextRendering += BeforeRender;
        log.LogInfo("GPU culling loaded");
    }

    /// <summary>Gives everything back to the game and removes all patches. Install starts it again.</summary>
    public static void Uninstall()
    {
        RenderPipelineManager.beginContextRendering -= BeforeRender;
        try
        {
            Stop();
        }
        finally
        {
            ownHarmony.UnpatchSelf();
            Mirrors.Uninstall(mirrorHarmony);
            StencilMirrors.Uninstall();
        }
    }

    internal static T Load<T>(IntPtr library, string name) where T : Delegate
    {
        IntPtr address = GetProcAddress(library, name);
        return address != IntPtr.Zero ? Marshal.GetDelegateForFunctionPointer<T>(address) : throw new MissingMethodException(Library, name);
    }

    private static void Fail(string reason)
    {
        Problem = reason;
        log.LogError($"GPU culling is off until restart, the game's own takes over: {reason}");
        try
        {
            Stop();
        }
        catch (Exception exception)
        {
            log.LogError(exception);
        }
    }

    // ---- Cameras ----

    private static void BeforeRender(ScriptableRenderContext context, List<Camera> cameras)
    {
        CheckMainCamera();
        if (!Running)
            return;
        foreach (Camera camera in cameras)
            if (IsMain(camera))
                Mirrors.Choose(camera);
    }

    // Minigames can render without the main camera. The game's culling handles all cameras, so let it.
    private static void CheckMainCamera()
    {
        if (!Running || (Enabled && Time.frameCount - mainFrame <= MainCameraTimeout))
            return;
        try
        {
            Stop();
        }
        catch (Exception exception)
        {
            Fail(exception.ToString());
        }
    }

    private static void Stop()
    {
        HideAgain();
        ShowAll();
        inFlight.Clear();
        mirrorTests = 0;
        shadowLights.Clear();
        decalSeen.Clear();
        Mirrors.Forget();
        validFrom = Time.frameCount + 1;
        GameCulling.Release();
    }

    public static bool IsMain(Camera camera)
    {
        CameraMain main = GameMain.MainCamera;
        return main != null && main.camera == camera;
    }

    // Right before Unity culls for this camera.
    private static void BeforeCamera(ref CameraData cameraData)
    {
        if (Problem != null || !Enabled)
            return;
        watch.Restart();
        try
        {
            Camera camera = cameraData.camera;
            inMirror = false;
            if (IsMain(camera))
            {
                HideAgain();
                BeforeMain(ref cameraData);
                StencilMirrors.BeforeMain(ref cameraData);
            }
            else if (Running && Mirrors.Prepare(ref cameraData, out Vector4[] planes))
            {
                inMirror = true;
                Reveal(camera.cullingMask, planes);
                cameraData.renderer.EnqueuePass(mirrorPass);
            }
            else if (Running && (camera.cullingMask & world.Layers) != 0)
            {
                otherCameraTime = Time.unscaledTime;
                if (otherCameras.Add(camera.name))
                    log.LogInfo($"Camera '{camera.name}' also sees the background, showing everything while it renders");
                Reveal(camera.cullingMask, null);
            }
        }
        catch (Exception exception)
        {
            Fail(exception.ToString());
        }
        CountTime();
    }

    private static void AfterCamera()
    {
        // The next view is often another mirror that needs the same objects. The main camera hides them again.
        if (shown.Count == 0 || inMirror)
            return;
        watch.Restart();
        HideAgain();
        CountTime();
    }

    private static void HideAgain()
    {
        foreach (Candidate candidate in shown)
        {
            candidate.Shown = false;
            if (candidate.Renderer != null)
                Write(candidate, candidate.State);
        }
        shown.Clear();
    }

    // Everything the camera could see. For mirrors that is little, and known exactly: these are this frame's planes.
    public static void Reveal(int mask, Vector4[] planes)
    {
        if (planes == null)
        {
            foreach (Candidate candidate in hidden)
                Reveal(candidate, mask);
            return;
        }
        int count = FindInside(planes);
        for (int i = 0; i < count; i++)
            Reveal(world.Items[inside[i]], mask);
    }

    /// <summary>Switches on the shadows that fall into the planes, but not the objects, until the camera is done.</summary>
    public static void RevealShadows(Vector4[] planes)
    {
        int count = FindInside(planes);
        for (int i = 0; i < count; i++)
        {
            Candidate candidate = world.Items[inside[i]];
            if (candidate.ShadowMode != ShadowCastingMode.Off)
                Reveal(candidate, ~0, ShadowOnly);
        }
    }

    // The hidden objects that reach into the planes, themselves or with a shadow, as indices in `inside`.
    private static int FindInside(Vector4[] planes)
    {
        fixed (Box* boxes = world.Boxes)
        fixed (byte* modes = world.Hidden)
        fixed (Vector4* first = planes)
        fixed (Lights* all = &lights)
        fixed (int* found = inside)
            return findInside(boxes, modes, world.Items.Length, first, planes.Length, all, found);
    }

    private static void Reveal(Candidate candidate, int mask, byte state = Visible)
    {
        if ((candidate.Shown ? candidate.ShownAs : candidate.State) <= state || (mask & (1 << candidate.Layer)) == 0 || candidate.Renderer == null)
            return;
        Write(candidate, state);
        candidate.ShownAs = state;
        if (candidate.Shown)
            return;
        candidate.Shown = true;
        shown.Add(candidate);
        revealedObjects++;
    }

    private static void CountTime() => cpuMs += watch.Elapsed.TotalMilliseconds;

    private static void BeforeMain(ref CameraData cameraData)
    {
        // Screenshots render the main camera again within the frame.
        if (mainFrame == Time.frameCount || SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11)
            return;
        int error = takeError();
        if (error != 0)
        {
            Fail(error < 0 ? $"cannot read depth format {-error}" : $"Direct3D call failed at culling.cpp:{error}");
            return;
        }
        frames++;
        mainFrame = Time.frameCount;
        UpdateWorld();
        if (world.Items.Length == 0)
            return;
        GameCulling.Replace(manager);
        CheckJump(cameraData.camera);
        while (true)
        {
            int received, id;
            float time;
            fixed (uint* target = results)
                received = fetch(target, results.Length, out id, out time);
            if (received == 0)
                break;
            while (inFlight.Count > 0 && inFlight.Peek().Id < id)
                Recycle(TakeOldest());
            if (inFlight.Count == 0 || inFlight.Peek().Id != id)
                continue;
            Test test = TakeOldest();
            // Results from before a camera jump, a mode change or a rescan mean nothing now.
            if (test.Frame >= validFrom)
            {
                for (int i = 0; i < test.Mirrors.Count; i++)
                    Mirrors.SetTested(test.Mirrors[i], (results[i] & 3) != Occluded);
                if (test.World != null && ReferenceEquals(test.World, world))
                {
                    gpuMs = time;
                    framesLate = Time.frameCount - test.Frame;
                    resultFrame = Time.frameCount;
                    resultPosition = test.Position;
                    resultRotation = test.Rotation;
                    Evaluate(test);
                }
            }
            Recycle(test);
        }
        RefreshBounds();
        if (hidden.Count > 0 && Time.frameCount - resultFrame > MaxResultAge)
        {
            // Without results nothing would ever come back into view.
            unanswered++;
            ShowAll();
        }
        RevealTurned(ref cameraData);
        cameraData.renderer.EnqueuePass(pass);
    }

    private static Test TakeOldest()
    {
        Test test = inFlight.Dequeue();
        if (test.World == null)
            mirrorTests--;
        return test;
    }

    // The results are from an earlier frame. What was off screen then may be in view after a fast turn.
    private static void RevealTurned(ref CameraData cameraData)
    {
        if (hidden.Count == 0 || (Quaternion.Angle(lastRotation, resultRotation) < TurnAngle
            && (lastPosition - resultPosition).sqrMagnitude < TurnDistance * TurnDistance))
            return;
        int count = FindInside(MirrorMath.FrustumPlanes(cameraData.GetProjectionMatrix() * cameraData.GetViewMatrix()));
        for (int i = 0; i < count; i++)
        {
            int index = inside[i];
            Candidate candidate = world.Items[index];
            if (candidate.State != Off)
                continue;
            int self = world.Results[index] & 3, shadow = world.Results[index] >> 2 & 3;
            if (self == Occluded && shadow == Occluded)
                continue; // It was on screen, behind something.
            turned++;
            SetState(candidate, self == Occluded ? ShadowOnly : Visible);
            world.Votes[index] = candidate.State;
        }
    }

    // A test for the mirrors in a mirror's view, against the depth buffer of that view.
    private static void SubmitMirror(ScriptableRenderContext context, ref RenderingData renderingData)
    {
        ref CameraData cameraData = ref renderingData.cameraData;
        CollectLights(ref renderingData);
        RenderTexture texture = DepthOf(ref cameraData);
        // Mirrors that are not tested count as visible.
        if (texture == null || mirrorTests >= MaxMirrorTests)
            return;
        Test test = NewTest();
        mirrorBounds.Clear();
        if (Mirrors.GetBoxesToTest(cameraData.camera, test.Mirrors, mirrorBounds) && mirrorBounds.Count <= mirrorBoxes.Length)
        {
            for (int i = 0; i < mirrorBounds.Count; i++)
                mirrorBoxes[i] = new Box { Center = mirrorBounds[i].center, Extents = mirrorBounds[i].extents };
            Send(context, ref cameraData, texture, test, mirrorBoxes, mirrorBounds.Count, withShadows: false, minPixels: 0);
        }
        else
            Recycle(test);
    }

    private static void CheckJump(Camera camera)
    {
        camera.transform.GetPositionAndRotation(out Vector3 position, out Quaternion rotation);
        if ((position - lastPosition).sqrMagnitude > JumpDistance * JumpDistance || Quaternion.Angle(rotation, lastRotation) > JumpAngle
            || Mathf.Abs(camera.fieldOfView - lastFieldOfView) > 10f)
        {
            jumps++;
            validFrom = Time.frameCount;
            resultFrame = Time.frameCount;
            resultPosition = position;
            resultRotation = rotation;
            ShowAll();
            Mirrors.Forget();
        }
        lastPosition = position;
        lastRotation = rotation;
        lastFieldOfView = camera.fieldOfView;
    }

    // ---- Finding the background objects ----

    private static void UpdateWorld()
    {
        OcclusionCullingMgr current = OcclusionCullingMgr.Instance;
        if (ReferenceEquals(current, manager) && Time.unscaledTime < nextScan)
            return;
        GameObject root = GameCulling.WorldRoot(current);
        if (root == null)
        {
            manager = null;
            nextScan = Time.unscaledTime + 1f;
            if (world.Items.Length > 0)
                Stop();
            world = new World();
            known.Clear();
            moving.Clear();
            return;
        }
        manager = current;
        nextScan = Time.unscaledTime + ScanInterval;
        // The world loads in pieces: look again soon as long as there is something new.
        if (Scan(root))
            nextScan = Time.unscaledTime + LoadingScanInterval;
    }

    private static bool Scan(GameObject root)
    {
        Stopwatch timer = Stopwatch.StartNew();
        root.GetComponentsInChildren(true, found);
        scans++;
        List<Candidate> list = new(found.Count);
        int added = 0, changed = 0;
        foreach (Renderer renderer in found)
        {
            // Characters are handled through the game's NPC slots.
            if (renderer is not (MeshRenderer or ParticleSystemRenderer))
                continue;
            if (!known.TryGetValue(renderer, out Candidate candidate))
            {
                known[renderer] = candidate = new Candidate { Renderer = renderer, Object = renderer.gameObject, Mover = IsMover(renderer.transform) };
                if (renderer is ParticleSystemRenderer)
                    renderer.TryGetComponent(out candidate.Particles);
                else
                    candidate.IsMirror = renderer.TryGetComponent<Mirror_2DandOculus>(out _);
                Inspect(candidate);
                added++;
            }
            // Materials can arrive after the object, and the game moves objects to other layers.
            else if (Inspect(candidate))
                changed++;
            candidate.Scan = scans;
            if (candidate.Draws > 0 && !candidate.IsMirror && list.Count < capacity - 2048)
                list.Add(candidate);
            else
                SetState(candidate, Visible); // Nobody would show it again.
        }
        found.Clear();
        movers.Clear();
        KeyValuePair<Renderer, Candidate>[] gone = known.Where(pair => pair.Value.Scan != scans).ToArray();
        foreach (KeyValuePair<Renderer, Candidate> pair in gone)
        {
            SetState(pair.Value, Visible);
            moving.Remove(pair.Value);
            known.Remove(pair.Key);
        }
        if (added == 0 && changed == 0 && gone.Length == 0)
            return false;

        Candidate[] items = list.ToArray();
        World next = new()
        {
            Items = items, Boxes = new Box[capacity],
            Flags = new byte[items.Length], Votes = new byte[items.Length], Results = new byte[items.Length],
            Hidden = new byte[items.Length],
        };
        world = next;
        moving.Clear();
        for (int i = 0; i < items.Length; i++)
        {
            next.Layers |= 1 << items[i].Layer;
            items[i].Index = i;
            items[i].Moving = false;
            items[i].StillFor = StillAfter;
            next.Results[i] = OnScreen;
            // Hidden objects stay hidden over a rescan, and a vote of 0 would mean "visible, nothing to do".
            next.Votes[i] = items[i].State;
            next.Hidden[i] = HiddenMode(items[i]);
            Refresh(i, first: true);
            if (!items[i].Mover)
                continue;
            items[i].Moving = true;
            moving.Add(items[i]);
        }
        stillCursor = hiddenCursor = movingCursor = 0;
        log.LogInfo($"GPU culling: {items.Length} background objects (+{added}, -{gone.Length}, {changed} changed, {items.Count(item => item.Mover)} that can move), scan took {timer.Elapsed.TotalMilliseconds:0} ms");
        return added + changed > 0;
    }

    /// <summary>Reads what can change later on. Returns whether it did.</summary>
    private static bool Inspect(Candidate candidate)
    {
        candidate.Renderer.GetSharedMaterials(materials);
        int draws = 0;
        foreach (Material material in materials)
            if (material != null)
                draws++;
        materials.Clear();
        int layer = candidate.Object.layer;
        bool changed = layer != candidate.Layer || draws != candidate.Draws;
        candidate.Layer = layer;
        candidate.Draws = draws;
        return changed;
    }

    private static bool IsMover(Transform transform)
    {
        if (transform == null)
            return false;
        if (movers.TryGetValue(transform, out bool result))
            return result;
        GameObject owner = transform.gameObject;
        return movers[transform] = OcclusionMovingObject.IsMovingRoot(owner) || owner.TryGetComponent<Animator>(out _)
            || owner.TryGetComponent<Animation>(out _) || owner.TryGetComponent<Rigidbody>(out _) || IsMover(transform.parent);
    }

    // Reading all bounds takes tens of milliseconds, so only what moves is read often.
    private static void RefreshBounds()
    {
        for (int i = Math.Min(StillPerFrame, world.Items.Length); i > 0; i--)
        {
            if (stillCursor >= world.Items.Length)
                stillCursor = 0;
            Refresh(stillCursor++, first: false);
        }
        // Hidden ones a second time: when they start to move they have to appear soon.
        for (int i = Math.Min(HiddenPerFrame, hidden.Count); i > 0 && hidden.Count > 0; i--)
        {
            if (hiddenCursor >= hidden.Count)
                hiddenCursor = 0;
            Refresh(hidden[hiddenCursor++].Index, first: false);
        }
        for (int i = Math.Min(MovingPerFrame, moving.Count); i > 0 && moving.Count > 0; i--)
        {
            if (movingCursor >= moving.Count)
                movingCursor = 0;
            Candidate candidate = moving[movingCursor];
            Refresh(candidate.Index, first: false);
            if (candidate.Mover || candidate.StillFor < StillAfter)
            {
                movingCursor++;
                continue;
            }
            candidate.Moving = false;
            moving[movingCursor] = moving[^1];
            moving.RemoveAt(moving.Count - 1);
        }
    }

    private static void Refresh(int index, bool first)
    {
        Candidate candidate = world.Items[index];
        Renderer renderer = candidate.Renderer;
        if (renderer == null)
        {
            world.Flags[index] = 0;
            return;
        }
        // An effect without particles draws nothing, and hiding it could keep it from ever starting.
        bool active = renderer.enabled && candidate.Object.activeInHierarchy
            && (candidate.Particles is null || candidate.Particles.particleCount > 0);
        if (candidate.State == Visible)
        {
            candidate.ShadowMode = renderer.shadowCastingMode;
            candidate.Gated = renderer.forceRenderingOff;
        }
        world.Flags[index] = (byte)((active ? Alive : 0) | (candidate.ShadowMode != ShadowCastingMode.Off ? Casts : 0));
        // An inactive object is never hidden, so that it is there at once when the game switches it on.
        if (!active)
        {
            SetState(candidate, Visible);
            candidate.StillFor = StillAfter;
            if (!first)
                return;
        }

        Bounds bounds = renderer.bounds;
        ref Box box = ref world.Boxes[index];
        Vector3 travelled = Vector3.Max(Abs(bounds.center - candidate.Center), Abs(bounds.extents - candidate.Extents));
        candidate.Center = box.Center = bounds.center;
        candidate.Extents = bounds.extents;
        box.Extents = candidate.Particles is null ? bounds.extents : Vector3.Max(bounds.extents * 1.5f, Vector3.one * MinParticleSize);
        if (first)
            return;
        if (travelled.x + travelled.y + travelled.z < 0.005f)
        {
            candidate.StillFor++;
            return;
        }
        // Room for as much movement again until the next read.
        box.Extents += Vector3.Min(travelled, Vector3.one * 5f);
        candidate.StillFor = 0;
        if (candidate.Moving)
            return;
        candidate.Moving = true;
        moving.Add(candidate);
    }

    private static Vector3 Abs(Vector3 v) => new(Math.Abs(v.x), Math.Abs(v.y), Math.Abs(v.z));

    // ---- Testing ----

    private sealed class TestPass : ScriptableRenderPass
    {
        public TestPass(RenderPassEvent when) => renderPassEvent = when;

        public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
        {
            if (Problem != null || !Running)
                return;
            watch.Restart();
            try
            {
                // Mirrors share the main camera's renderer.
                if (IsMain(renderingData.cameraData.camera))
                    Submit(context, ref renderingData);
                else
                    SubmitMirror(context, ref renderingData);
            }
            catch (Exception exception)
            {
                Fail(exception.ToString());
            }
            CountTime();
        }
    }

    private static RenderTexture DepthOf(ref CameraData cameraData) => ((RTHandle)depthTexture.GetValue(cameraData.renderer))?.rt;

    private static void Submit(ScriptableRenderContext context, ref RenderingData renderingData)
    {
        ref CameraData cameraData = ref renderingData.cameraData;
        CollectLights(ref renderingData);
        UpdateLights();
        RenderTexture texture = DepthOf(ref cameraData);
        if (texture == null)
        {
            Issue(context, PollEvent);
            return;
        }
        Test test = NewTest();
        test.World = world;
        int count = world.Items.Length;
        GameCulling.AddNpcs(test.Npcs, CharacterRadius);
        // A negative size makes it a sphere.
        foreach ((int _, Bounds bounds, bool isPlane) in test.Npcs)
            world.Boxes[count++] = new Box { Center = bounds.center, Extents = isPlane ? bounds.extents : -bounds.extents };
        foreach (DecalProjector decal in DecalPrepass.Live)
        {
            if (decal == null || count >= capacity)
                continue;
            Transform place = decal.transform;
            Vector3 scale = Abs(place.lossyScale);
            float radius = (decal.size.magnitude * .5f + decal.pivot.magnitude) * Math.Max(1f, Math.Max(scale.x, Math.Max(scale.y, scale.z)));
            Vector3 center = place.position;
            test.Decals.Add((decal, center, radius));
            world.Boxes[count++] = new Box { Center = center, Extents = Vector3.one * radius };
        }
        foreach ((long key, Bounds bounds) in Mirrors.MainBoxes)
        {
            if (count >= capacity)
                break;
            test.MainMirrors.Add(key);
            world.Boxes[count++] = new Box { Center = bounds.center, Extents = bounds.extents };
        }
        Send(context, ref cameraData, texture, test, world.Boxes, count, withShadows: true, MinPixels);
    }

    private static void Send(ScriptableRenderContext context, ref CameraData cameraData, RenderTexture texture, Test test, Box[] boxes, int count,
        bool withShadows, float minPixels)
    {
        test.Id = ++lastTestId;
        test.Frame = Time.frameCount;
        test.Position = lastPosition;
        test.Rotation = lastRotation;
        // Depending on the pass that wrote it, this is a real depth buffer or a color texture holding depth.
        IntPtr pointer = texture.graphicsFormat == UnityEngine.Experimental.Rendering.GraphicsFormat.None
            ? texture.GetNativeDepthBufferPtr() : texture.GetNativeTexturePtr();
        Matrix4x4 viewProjection = GL.GetGPUProjectionMatrix(cameraData.GetProjectionMatrix(), true) * cameraData.GetViewMatrix();
        int slot;
        fixed (Box* first = boxes)
        fixed (Lights* all = &lights)
            slot = submit(first, count, ref viewProjection, withShadows ? all : null, minPixels, pointer, test.Id);
        if (slot >= 0)
        {
            inFlight.Enqueue(test);
            if (test.World == null)
                mirrorTests++;
        }
        else
            Recycle(test);
        Issue(context, slot >= 0 ? slot : PollEvent);
    }

    private static void Issue(ScriptableRenderContext context, int eventId)
    {
        CommandBuffer commands = CommandBufferPool.Get("GPU culling");
        commands.IssuePluginEvent(renderEvent, eventId);
        context.ExecuteCommandBuffer(commands);
        CommandBufferPool.Release(commands);
    }

    // Every light that casts shadows in this view: the sun, the game's own indoor light, which is a second
    // directional one, and lamps.
    private static void CollectLights(ref RenderingData renderingData)
    {
        if (renderingData.cameraData.maxShadowDistance <= 0)
            return;
        NativeArray<VisibleLight> visible = renderingData.lightData.visibleLights;
        for (int i = 0; i < visible.Length; i++)
        {
            Light light = visible[i].light;
            if (light == null || light.shadows == LightShadows.None || light.shadowStrength <= 0)
                continue;
            bool casts = i == renderingData.lightData.mainLightIndex ? renderingData.shadowData.supportsMainLightShadows
                : light.type == LightType.Directional ? (light.renderingLayerMask & 2) != 0 // see DirectionalLightCustomShadowRendererFeature
                : renderingData.shadowData.supportsAdditionalLightShadows;
            if (casts)
                shadowLights[light] = Time.frameCount;
        }
    }

    private static void UpdateLights()
    {
        Lights next = default;
        next.Drop = ShadowDrop;
        oldLights.Clear();
        sunDirections.Clear();
        bool tooMany = false;
        foreach (KeyValuePair<Light, int> pair in shadowLights)
        {
            Light light = pair.Key;
            if (light == null || Time.frameCount - pair.Value > LightTimeout)
            {
                oldLights.Add(light);
                continue;
            }
            bool isSun = light.type == LightType.Directional;
            Vector3 value = isSun ? light.transform.forward : light.transform.position;
            if (isSun)
                sunDirections.Add(value);
            if (isSun && next.DirectionCount < MaxDirections)
            {
                int at = 4 * next.DirectionCount++;
                (next.Directions[at], next.Directions[at + 1], next.Directions[at + 2]) = (value.x, value.y, value.z);
            }
            else if (!isSun && next.SphereCount < MaxSpheres)
            {
                int at = 4 * next.SphereCount++;
                (next.Spheres[at], next.Spheres[at + 1], next.Spheres[at + 2], next.Spheres[at + 3]) = (value.x, value.y, value.z, light.range);
            }
            else
                tooMany = true;
        }
        if (tooMany)
        {
            // One lamp that reaches everything, so that no shadow is lost.
            next.SphereCount = Math.Max(next.SphereCount, 1);
            next.Spheres[3] = 1e6f;
        }
        foreach (Light light in oldLights)
            shadowLights.Remove(light);
        lights = next;
    }

    private static Test NewTest() => spare.Count > 0 ? spare.Pop() : new Test();

    private static void Recycle(Test test)
    {
        test.World = null;
        test.Npcs.Clear();
        test.Mirrors.Clear();
        test.Decals.Clear();
        test.MainMirrors.Clear();
        spare.Push(test);
    }

    // ---- Applying ----

    private static void Evaluate(Test test)
    {
        tests++;
        Candidate[] items = world.Items;
        byte[] flags = world.Flags;
        byte[] votes = world.Votes;
        byte[] latest = world.Results;
        int budget = MaxHidesPerFrame;
        for (int i = 0; i < items.Length; i++)
        {
            byte result = (byte)results[i];
            latest[i] = result;
            if ((flags[i] & Alive) == 0)
                continue;
            byte wanted = StateFor(result & 3, result >> 2 & 3, (flags[i] & Casts) != 0);
            // Without looking at the object itself, which is slow for this many.
            if (wanted == Visible && votes[i] == 0)
                continue;
            Candidate candidate = items[i];
            // The bounds of an effect say little about its size a moment later.
            if ((result & Tiny) != 0 && candidate.Particles is not null)
                wanted = Visible;
            if (wanted <= candidate.State)
            {
                votes[i] = wanted;
                if (wanted < candidate.State)
                {
                    // It was already on screen when this was tested, so it was missing from the picture until now.
                    if ((result & 3) == OnScreen)
                        late++;
                    SetState(candidate, wanted);
                }
                continue;
            }
            // Votes up to 2 are the current state, so counting starts above.
            votes[i] = (byte)(Math.Max(votes[i], (byte)2) + 1);
            if (votes[i] - 2 < HideAfter || budget == 0)
            {
                votes[i] = Math.Min(votes[i], (byte)200);
                continue;
            }
            budget--;
            SetState(candidate, wanted);
            votes[i] = wanted;
        }

        int next = items.Length;
        hiddenNpcs.Clear();
        npcCount = test.Npcs.Count;
        Mirrors.ForgetOldViews();
        // Nothing is known about other cameras than the main one and the mirrors.
        bool otherCamera = Time.unscaledTime - otherCameraTime < 0.5f;
        foreach ((int slot, Bounds bounds, bool isPlane) in test.Npcs)
        {
            int result = (int)results[next++];
            int self = result & 3, shadow = result >> 2 & 3;
            bool hide = isPlane ? self is not (OnScreen or NearScreen)
                : !otherCamera && StateFor(self, shadow, casts: true) == Off && !IsInMirror(bounds.center, bounds.extents.x);
            if (hide)
                hiddenNpcs.Add(slot);
        }
        GameCulling.SetHiddenNpcs(hiddenNpcs);

        foreach ((DecalProjector decal, Vector3 center, float radius) in test.Decals)
        {
            uint self = results[next++] & 3;
            if (!DecalPrepass.Live.Contains(decal))
                continue;
            // The prepass is on or off for all cameras together.
            if (otherCamera || self is OnScreen or NearScreen || Mirrors.Sees(center, radius))
                decalSeen[decal] = Time.unscaledTime;
            else if (!decalSeen.ContainsKey(decal))
                decalSeen[decal] = float.MinValue;
        }

        foreach (long key in test.MainMirrors)
        {
            uint result = results[next++];
            // Off screen says nothing about what is in front of it.
            if ((result & 3) is OnScreen or Occluded)
                Mirrors.SetTested(key, (result & 3) == OnScreen || (result & Tiny) != 0);
        }
    }

    // A character, or one of its shadows.
    private static bool IsInMirror(Vector3 center, float radius)
    {
        if (Mirrors.Sees(center, radius))
            return true;
        foreach (Vector3 light in sunDirections)
            // As long as in culling.hlsl.
            if (Mirrors.Sees(center, radius, light * Math.Min((2 * radius + ShadowDrop) / Math.Max(Math.Abs(light.y), .05f), 300)))
                return true;
        return false;
    }

    private static byte StateFor(int self, int shadow, bool casts)
    {
        if (self is OnScreen or NearScreen)
            return Visible;
        if (casts && (!CullShadows || shadow is OnScreen or NearScreen))
            return self == Occluded ? ShadowOnly : Visible;
        // Off screen without a shadow to worry about: Unity skips it by itself.
        return self == Occluded || casts ? Off : Visible;
    }

    private static void SetState(Candidate candidate, byte state)
    {
        if (state == candidate.State)
            return;
        if (state > candidate.State)
            hides++;
        else
            shows++;
        if (candidate.Renderer != null)
        {
            // Fresh, because the game may have changed it since the last read.
            if (candidate.State == Visible)
                candidate.ShadowMode = candidate.Renderer.shadowCastingMode;
            Write(candidate, state, from: candidate.State);
        }
        else if (candidate.State == Off)
            GameCulling.StopForcingOff(candidate.Renderer);
        candidate.State = state;
        if (candidate.Index < world.Hidden.Length)
            world.Hidden[candidate.Index] = HiddenMode(candidate);
        if (state != Visible && candidate.HiddenIndex < 0)
        {
            candidate.HiddenIndex = hidden.Count;
            hidden.Add(candidate);
        }
        else if (state == Visible)
        {
            Candidate last = hidden[^1];
            hidden[candidate.HiddenIndex] = last;
            last.HiddenIndex = candidate.HiddenIndex;
            hidden.RemoveAt(hidden.Count - 1);
            candidate.HiddenIndex = -1;
        }
    }

    private static byte HiddenMode(Candidate candidate) =>
        (byte)(candidate.State == Visible ? 0 : candidate.State == Off && candidate.ShadowMode != ShadowCastingMode.Off ? 2 : 1);

    private static void Write(Candidate candidate, byte state, byte from = 255)
    {
        Renderer renderer = candidate.Renderer;
        if (state == Off)
        {
            GameCulling.ForceOff(renderer);
            return;
        }
        if (from != Visible && from != ShadowOnly)
            GameCulling.StopForcingOff(renderer);
        if (candidate.ShadowMode != ShadowCastingMode.Off)
            renderer.shadowCastingMode = state == ShadowOnly ? ShadowCastingMode.ShadowsOnly : candidate.ShadowMode;
    }

    private static void ShowAll()
    {
        while (hidden.Count > 0)
            SetState(hidden[^1], Visible);
        Array.Clear(world.Votes, 0, world.Votes.Length);
        hiddenNpcs.Clear();
        GameCulling.SetHiddenNpcs(hiddenNpcs);
    }

    // ---- For the rest of the plugin ----

    /// <summary>Whether a decal is, or was moments ago, on screen. True as long as nothing is known.</summary>
    public static bool IsDecalVisible(DecalProjector decal) =>
        !decalSeen.TryGetValue(decal, out float seen) || Time.unscaledTime - seen < DecalHold;

    /// <summary>What was known about a decal means nothing once it was switched off.</summary>
    public static void ForgetDecal(DecalProjector decal) => decalSeen.Remove(decal);

    // Walks every object, so not for every frame.
    public static CullingStats GetStats()
    {
        CullingStats stats = new()
        {
            Objects = world.Items.Length, Moving = moving.Count, Npcs = npcCount, NpcsHidden = hiddenNpcs.Count, GpuMs = gpuMs, FramesLate = framesLate,
        };
        for (int i = 0; i < world.Items.Length; i++)
        {
            Candidate item = world.Items[i];
            if ((world.Flags[i] & Alive) == 0 || item.Gated)
                continue;
            if (item.State == Off && item.ShadowMode != ShadowCastingMode.Off)
                stats.ShadowsOff++;
            if ((world.Results[i] & 3) is not (OnScreen or Occluded))
                continue;
            stats.InView++;
            stats.InViewDraws += item.Draws;
            if (item.State == Visible)
                continue;
            stats.Hidden++;
            stats.HiddenDraws += item.Draws;
        }
        return stats;
    }

    public static string DescribeAndReset()
    {
        CullingStats stats = GetStats();
        int perFrame = Math.Max(1, frames);
        string text = $"hidden {stats.HiddenDraws} of {stats.InViewDraws} background draws in view ({stats.Hidden}/{stats.InView} objects), " +
            $"{stats.ShadowsOff} shadow casters off, NPCs hidden {stats.NpcsHidden}/{stats.Npcs}, {stats.Objects} objects, {stats.Moving} moving | " +
            $"hidden +{hides}, shown +{shows} ({late} late on screen, {turned} in time after a turn), {unanswered} times without results, camera jumps {jumps}, {(float)revealedObjects / perFrame:0} objects/frame back for mirrors and other cameras | mirrors: {Mirrors.DescribeAndReset(perFrame)}, {StencilMirrors.DescribeAndReset(perFrame)} | " +
            $"{tests} tests in {frames} frames, {stats.FramesLate} frames late, GPU {stats.GpuMs:0.00} ms, CPU {cpuMs / perFrame:0.00} ms/frame";
        frames = tests = jumps = 0;
        revealedObjects = 0;
        hides = shows = late = turned = unanswered = 0;
        cpuMs = 0;
        return text;
    }
}
