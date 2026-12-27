using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Rendering.Universal.Internal;

namespace CRC3D_RenderOptimize.Common;

/// <summary>
/// Names every camera and pass of the frame for RenderDoc, puts our own work into Tracy if that plugin is there, and
/// measures the main camera, and every region for Profile. Also for the stock game, to compare with. The game was built without URP's own names.
///
/// Decided once, when the game starts. When off, nothing is patched, and the calls here return at once.
/// </summary>
internal static class DebugTools
{
    private const int TracyVersion = 3; // of its TracyApi
    private const int BeginFrameEvent = 19997, EndFrameEvent = 19998, EndNameEvent = 19999; // same as in mirror.cpp

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private delegate int AddNameFunction(string name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int TakeRegionTimeFunction(int id, out float ms);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void RenderEventFunction(int frameEvent);

    // Kept for good: recorded commands point at it.
    private static readonly RenderEventFunction onRenderThread = OnRenderThread;
    private static readonly Dictionary<string, int> names = [];
    private static readonly Dictionary<(Type Pass, RenderPassEvent Event, bool Main), string> passNames = [];
    private static readonly Stopwatch mainCpu = new(), stockMirrorCpu = new();
    private static AddNameFunction addName;
    private static FieldInfo outlineQueue; // whether an outline pass is for opaque or transparent objects
    private static Action<string> beginZone; // null: no Tracy
    private static Action endZone;
    private static Action<CommandBuffer, string> beginGpuZone;
    private static Action<CommandBuffer> endGpuZone;
    private static Action<string, double> plot;
    private static TakeRegionTimeFunction takeRegionTime;
    private static Native.GetIntFunction takeLostFrames;
    private static bool ready, inMain; // ready: the DLL can take events. Only changes between frames, so that every begin gets its end
    private static bool? hasRenderPasses;
    private static bool flipped; // the triangles of the camera that is being rendered
    private static int otherName;
    private static IntPtr renderThreadEvent; // null: not measured
    private static bool renderThreadOpen; // only used on the render thread
    private static Zone mainZone;
    private static UniversalRenderer primed;
    private static DepthPrimingMode primedBefore;

    /// <summary>What the name of every camera's region starts with.</summary>
    public const string CameraName = "Unity.Camera ";

    public static bool On { get; private set; }
    public static bool HasTracy => beginZone != null;
    /// <summary>The game draws its mirrors itself, so their time is measured here.</summary>
    public static bool StockMirrors;
    /// <summary>
    /// An experiment: the main camera's depth prepass is drawn with the image's samples and used for the opaque objects, so
    /// that hidden pixels are not shaded. What has no prepass disappears.
    /// </summary>
    public static bool DepthPriming;

    public static void Install(string id, string folder)
    {
        try
        {
            Native.Open(folder);
            addName = Native.Load<AddNameFunction>("MirrorAddName");
            otherName = addName("(other)");
            outlineQueue = AccessTools.Field(AccessTools.Inner(typeof(OutlineRenderObjectsFeature), "OutlinePass"), "m_queueType") ?? throw new MissingFieldException("OutlinePass", "m_queueType");
            // Not our plugin's ID, because these patches stay when all modifications are off.
            Harmony harmony = new($"debug.{id}");
            harmony.Patch(Require.Method(typeof(ScriptableRenderer), "ExecuteRenderPass"),
                prefix: new HarmonyMethod(typeof(DebugTools), nameof(BeforePass)), finalizer: new HarmonyMethod(typeof(DebugTools), nameof(AfterPass)));
            harmony.Patch(Require.Method(typeof(UniversalRenderPipeline), "RenderSingleCamera",
                typeof(ScriptableRenderContext), typeof(CameraData).MakeByRefType()),
                prefix: new HarmonyMethod(typeof(DebugTools), nameof(BeforeCamera)), finalizer: new HarmonyMethod(typeof(DebugTools), nameof(AfterCamera)));
            harmony.Patch(Require.Method(typeof(Mirror_2DandOculus), "Reflection"),
                prefix: new HarmonyMethod(typeof(DebugTools), nameof(BeforeReflection)), finalizer: new HarmonyMethod(typeof(DebugTools), nameof(AfterReflection)));
            takeRegionTime = Native.Load<TakeRegionTimeFunction>("MirrorTakeRegionTime");
            takeLostFrames = Native.Load<Native.GetIntFunction>("MirrorTakeLostFrames");
            RenderPipelineManager.beginContextRendering += (context, _) => IssueFrame(context, BeginFrameEvent);
            RenderPipelineManager.endContextRendering += (context, _) =>
            {
                IssueFrame(context, EndFrameEvent);
                using Zone zone = new("RenderOptimize.Profiling.Submit");
                context.Submit(); // nothing else comes after the last camera
            };
            On = true;
        }
        catch (Exception exception)
        {
            Feature.Log.LogError($"No names for RenderDoc and no times: {exception}");
        }
        ConnectTracy();
        Feature.Log.LogInfo($"Profiling: {(On ? "on" : "failed")}, Tracy {(beginZone != null ? "found" : "not used")}. This costs some time in every frame");
    }

    // Only by name: this plugin has to build and run without Tracy.
    private static void ConnectTracy()
    {
        if (AccessTools.TypeByName("CRC3D_Tracy.TracyApi") is not { } api)
            return;
        object version = AccessTools.Field(api, "Version")?.GetValue(null);
        MethodInfo begin = AccessTools.Method(api, "BeginZone", [typeof(string)]), end = AccessTools.Method(api, "EndZone", []);
        if (version is not TracyVersion || begin == null || end == null)
        {
            Feature.Log.LogWarning($"No zones in Tracy: its interface has version {version ?? "unknown"}, and we need {TracyVersion} with BeginZone and EndZone");
            return;
        }
        endZone = AccessTools.MethodDelegate<Action>(end);
        beginZone = AccessTools.MethodDelegate<Action<string>>(begin);
        beginGpuZone = AccessTools.MethodDelegate<Action<CommandBuffer, string>>(Require.Method(api, "BeginGpuZone"));
        endGpuZone = AccessTools.MethodDelegate<Action<CommandBuffer>>(Require.Method(api, "EndGpuZone"));
        plot = AccessTools.MethodDelegate<Action<string, double>>(Require.Method(api, "Plot"));
        renderThreadEvent = Marshal.GetFunctionPointerForDelegate(onRenderThread);
    }

    // ---- For our own code ----

    /// <summary>What the names of all our own regions and zones start with.</summary>
    public const string Ours = "RenderOptimize.";

    /// <summary>Whose code a type is, as the beginning of a name.</summary>
    public static string OwnerOf(Type type)
    {
        string assembly = type.Assembly.GetName().Name;
        if (type.Assembly == typeof(DebugTools).Assembly)
            return Ours;
        return assembly.StartsWith("Unity", StringComparison.Ordinal) ? "Unity." : "Game.";
    }

    /// <summary>
    /// Only with the profile: makes Unity work through all that was recorded so far, which it otherwise does at the end of
    /// the camera in one go, so that the time of it can be told apart. URP's own debug views do the same inside a pass.
    /// </summary>
    public static void SubmitApart(ScriptableRenderContext context, ScriptableRenderer renderer, string name)
    {
        if (!CpuTimes.On || (hasRenderPasses ??= FindRenderPasses(renderer)))
            return;
        using Zone zone = new(name);
        context.Submit();
    }

    /// <summary>For CpuTimes. Everyone else uses Zone. Each needs one EndZone on the same thread.</summary>
    public static void BeginZone(string name) => beginZone?.Invoke(name);

    public static void EndZone() => endZone?.Invoke();

    /// <summary>A point in a graph of that name in Tracy.</summary>
    public static void Plot(string name, double value) => plot?.Invoke(name, value);

    /// <summary>
    /// Part of a method, for Tracy and the profile: <c>using DebugTools.Zone zone = new("name")</c>. Does nothing without them.
    /// </summary>
    public readonly struct Zone : IDisposable
    {
        private readonly bool open;
        private readonly int clock;

        public Zone(string name)
        {
            open = true;
            clock = CpuTimes.On ? CpuTimes.PartOf(name) : -1;
            if (clock >= 0)
                CpuTimes.Begin(clock);
            else
                BeginZone(name);
        }

        public void Dispose()
        {
            if (!open)
                return;
            if (clock >= 0)
                CpuTimes.End(clock);
            else
                EndZone();
        }
    }

    // Nothing can be submitted inside a native render pass. It is a setting of the game that never changes.
    private static bool FindRenderPasses(ScriptableRenderer renderer)
    {
        bool found = (bool)(AccessTools.Field(typeof(ScriptableRenderer), "useRenderPassEnabled") ?? throw new MissingFieldException("useRenderPassEnabled")).GetValue(renderer);
        if (found)
            Feature.Log.LogWarning("Profile: the game uses native render passes, so the submit of the mirrors is not measured apart");
        return found;
    }

    /// <summary>
    /// Opens a region for RenderDoc. Unity forgets that triangles are flipped after this and End, so set that afterwards.
    /// </summary>
    public static void Begin(CommandBuffer commands, string name)
    {
        if (!ready)
            return;
        beginGpuZone?.Invoke(commands, name);
        BeginRegion(commands, name);
    }

    public static void End(CommandBuffer commands)
    {
        if (!ready)
            return;
        EndRegion(commands);
        endGpuZone?.Invoke(commands);
    }

    /// <summary>
    /// The same around what Unity does outside of all cameras. The log has no time of it, because that is only measured
    /// while the cameras render. Without a name it ends the region.
    /// </summary>
    public static void IssueNow(string name)
    {
        if (!ready)
            return;
        CommandBuffer commands = CommandBufferPool.Get("Debug");
        if (name != null)
            Begin(commands, name);
        else
            End(commands);
        Graphics.ExecuteCommandBuffer(commands);
        CommandBufferPool.Release(commands);
    }

    private static void BeginRegion(CommandBuffer commands, string name)
    {
        if (!ready)
            return;
        if (!names.TryGetValue(name, out int id))
            names[name] = id = addName(name);
        commands.IssuePluginEvent(Native.RenderEvent, id != 0 ? id : otherName);
    }

    private static void EndRegion(CommandBuffer commands)
    {
        if (ready)
            commands.IssuePluginEvent(Native.RenderEvent, EndNameEvent);
    }

    // ---- The game's cameras and passes ----

    // Without a name it ends the region. Cameras have no zone of ours in Tracy: its plugin has one for each, so that all
    // plugins that measure something share it.
    private static void Issue(ScriptableRenderContext context, string name, bool isCamera = false, GpuTimer timer = null)
    {
        CommandBuffer commands = CommandBufferPool.Get("Debug");
        if (name != null && isCamera)
            BeginRegion(commands, name);
        else if (name != null)
            Begin(commands, name);
        timer?.Mark(commands, name != null);
        if (name == null && isCamera)
            EndRegion(commands);
        else if (name == null)
            End(commands);
        if (flipped)
            commands.SetInvertCulling(true);
        context.ExecuteCommandBuffer(commands);
        CommandBufferPool.Release(commands);
    }

    private static void IssueFrame(ScriptableRenderContext context, int frameEvent)
    {
        if (!ready)
            return;
        CommandBuffer commands = CommandBufferPool.Get("Debug");
        commands.IssuePluginEvent(Native.RenderEvent, frameEvent);
        if (renderThreadEvent != IntPtr.Zero)
            commands.IssuePluginEvent(renderThreadEvent, frameEvent);
        context.ExecuteCommandBuffer(commands);
        CommandBufferPool.Release(commands);
    }

    // Between two of these zones the render thread draws the UI, shows the image, or has nothing to do.
    private static void OnRenderThread(int frameEvent)
    {
        // Without an end when the game's code threw in between.
        if (renderThreadOpen)
            EndZone();
        renderThreadOpen = frameEvent == BeginFrameEvent;
        if (renderThreadOpen)
            BeginZone("RenderOptimize.RenderThread.Frame");
    }

    private static void BeforePass(ScriptableRenderContext context, ScriptableRenderPass renderPass)
    {
        (Type, RenderPassEvent, bool) key = (renderPass.GetType(), renderPass.renderPassEvent, inMain);
        if (!passNames.TryGetValue(key, out string name))
            passNames[key] = name = $"{NameOf(renderPass)}{(inMain ? "" : ", other camera")}";
        Issue(context, name);
    }

    // The type's name, and which one it is if a camera has several of that type.
    private static string NameOf(ScriptableRenderPass renderPass)
    {
        Type type = renderPass.GetType();
        // Unity's template for a new feature calls its pass that, and the game has many of them.
        string name = OwnerOf(type) + (type.Name == "CustomRenderPass" ? type.DeclaringType.Name : type.Name);
        return renderPass switch
        {
            DrawObjectsPass => name + (renderPass.renderPassEvent < RenderPassEvent.BeforeRenderingTransparents ? ", Opaques" : ", Transparents"),
            CopyDepthPass when renderPass.renderPassEvent == RenderPassEvent.AfterRenderingPrePasses => $"{name}, DepthPriming",
            CopyDepthPass when renderPass.renderPassEvent < RenderPassEvent.BeforeRenderingOpaques => $"{name}, Decals",
            _ when type.DeclaringType == typeof(OutlineRenderObjectsFeature) => $"{name}, {outlineQueue.GetValue(renderPass)}s",
            _ => name,
        };
    }

    private static void AfterPass(ScriptableRenderContext context) => Issue(context, null);

    private static void BeforeCamera(ScriptableRenderContext context, ref CameraData cameraData)
    {
        bool main = inMain = Cameras.IsMain(cameraData.camera);
        if (main)
        {
            mainCpu.Start();
            mainZone = new Zone("Unity.RenderSingleCamera, main camera");
            if (DepthPriming && cameraData.renderer is UniversalRenderer renderer)
            {
                primed = renderer;
                primedBefore = renderer.depthPrimingMode;
                renderer.depthPrimingMode = DepthPrimingMode.Forced;
            }
        }
        // The game flips the triangles for a whole camera when it renders a reflection.
        flipped = !main && GL.invertCulling;
        Issue(context, CameraName + cameraData.camera.name, true, main ? GpuTimer.MainCamera : null);
    }

    // Also runs when the game's code throws.
    private static void AfterCamera(ScriptableRenderContext context, ref CameraData cameraData)
    {
        bool main = Cameras.IsMain(cameraData.camera);
        // This camera has been submitted, so these commands run with the next one, which must not be flipped.
        flipped = false;
        Issue(context, null, true, main ? GpuTimer.MainCamera : null);
        if (!main)
            return;
        // The other cameras can have the same renderer.
        if (primed != null)
            primed.depthPrimingMode = primedBefore;
        primed = null;
        mainZone.Dispose();
        mainZone = default;
        mainCpu.Stop();
    }

    private static void BeforeReflection(ScriptableRenderContext context, out bool __state)
    {
        __state = StockMirrors;
        if (!__state)
            return;
        stockMirrorCpu.Start();
        GpuTimer.Mirrors.Mark(context, true);
    }

    private static void AfterReflection(ScriptableRenderContext context, bool __state)
    {
        if (!__state)
            return;
        GpuTimer.Mirrors.Mark(context, false);
        stockMirrorCpu.Stop();
    }

    // ---- Times ----

    /// <summary>Once per frame, whether anything is modified or not.</summary>
    public static void Collect()
    {
        if (!On)
            return;
        ready = Native.CreateObjects();
        GpuTimer.MainCamera.Collect();
        if (StockMirrors)
            GpuTimer.Mirrors.Collect();
    }

    /// <summary>
    /// GPU time of every region since the last call. That of a region includes those inside it. Empty without the profile.
    /// </summary>
    public static List<(string Name, float Ms, int Count)> TakeRegions(out int lostFrames)
    {
        lostFrames = 0;
        List<(string, float, int)> regions = [];
        if (takeRegionTime == null || takeLostFrames == null)
            return regions;
        lostFrames = takeLostFrames();
        foreach ((string name, int id) in names)
        {
            int count = takeRegionTime(id, out float ms);
            if (count > 0)
                regions.Add((name, ms, count));
        }
        return regions;
    }

    public static string Describe(int frames)
    {
        string text = $"GPU {GpuTimer.MainCamera.Total / frames:0.00} ms/frame, CPU {mainCpu.Elapsed.TotalMilliseconds / frames:0.00} ms/frame{(DepthPriming ? ", with depth priming" : "")}";
        return StockMirrors ? $"{text} | the game's mirrors: GPU {GpuTimer.Mirrors.Total / frames:0.00} ms/frame, CPU {stockMirrorCpu.Elapsed.TotalMilliseconds / frames:0.00} ms/frame" : text;
    }

    public static void Reset()
    {
        GpuTimer.MainCamera.Reset();
        GpuTimer.Mirrors.Reset();
        mainCpu.Reset();
        stockMirrorCpu.Reset();
    }
}
