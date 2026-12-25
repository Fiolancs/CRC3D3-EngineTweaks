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
/// Names every camera and pass of the frame for RenderDoc, puts our own work into Tracy if that plugin is there, and
/// measures the main camera. Also for the stock game, to compare with. The game was built without URP's own names.
///
/// Decided once, when the game starts. When off, nothing is patched, and the calls here return at once.
/// </summary>
internal static class DebugTools
{
    private const int TracyVersion = 3; // of its TracyApi
    private const int EndNameEvent = 19999; // same as in mirror.cpp

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private delegate int AddNameFunction(string name);

    private static readonly Dictionary<string, int> names = [];
    private static readonly Dictionary<(Type Pass, RenderPassEvent Event), string> passNames = [];
    private static readonly Stopwatch mainCpu = new(), stockMirrorCpu = new();
    private static AddNameFunction addName;
    private static Action<string> beginZone; // null: no Tracy
    private static Action endZone;
    private static int otherName;
    private static Zone mainZone;
    private static UniversalRenderer primed;
    private static DepthPrimingMode primedBefore;

    public static bool On { get; private set; }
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
            // Not our plugin's ID, because these patches stay when all modifications are off.
            Harmony harmony = new($"debug.{id}");
            harmony.Patch(Method(typeof(ScriptableRenderer), "ExecuteRenderPass"),
                prefix: new HarmonyMethod(typeof(DebugTools), nameof(BeforePass)), finalizer: new HarmonyMethod(typeof(DebugTools), nameof(AfterPass)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(UniversalRenderPipeline), "RenderSingleCamera",
                [typeof(ScriptableRenderContext), typeof(CameraData).MakeByRefType()]) ?? throw new MissingMethodException("RenderSingleCamera"),
                prefix: new HarmonyMethod(typeof(DebugTools), nameof(BeforeCamera)), finalizer: new HarmonyMethod(typeof(DebugTools), nameof(AfterCamera)));
            harmony.Patch(Method(typeof(Mirror_2DandOculus), "Reflection"),
                prefix: new HarmonyMethod(typeof(DebugTools), nameof(BeforeReflection)), finalizer: new HarmonyMethod(typeof(DebugTools), nameof(AfterReflection)));
            On = true;
        }
        catch (Exception exception)
        {
            Feature.Log.LogError($"No names for RenderDoc and no times: {exception}");
        }
        ConnectTracy();
        Feature.Log.LogInfo($"Debugging: {(On ? "on" : "failed")}, Tracy {(beginZone != null ? "found" : "not used")}. This costs some time in every frame");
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
    }

    private static MethodInfo Method(Type type, string name) =>
        AccessTools.DeclaredMethod(type, name) ?? throw new MissingMethodException(type.Name, name);

    // ---- For our own code ----

    /// <summary>Part of a method, for Tracy: <c>using DebugTools.Zone zone = new("name")</c>. Does nothing without it.</summary>
    public readonly struct Zone : IDisposable
    {
        private readonly bool open;

        public Zone(string name)
        {
            open = beginZone != null;
            beginZone?.Invoke(name);
        }

        public void Dispose()
        {
            if (open)
                endZone();
        }
    }

    /// <summary>
    /// Opens a region for RenderDoc. Unity forgets that triangles are flipped after this and End, so set that afterwards.
    /// </summary>
    public static void Begin(CommandBuffer commands, string name)
    {
        if (!On || !Native.CreateObjects())
            return;
        if (!names.TryGetValue(name, out int id))
            names[name] = id = addName(name);
        commands.IssuePluginEvent(Native.RenderEvent, id != 0 ? id : otherName);
    }

    public static void End(CommandBuffer commands)
    {
        if (On && Native.CreateObjects())
            commands.IssuePluginEvent(Native.RenderEvent, EndNameEvent);
    }

    // ---- The game's cameras and passes ----

    // The game flips the triangles for a whole camera when it renders a reflection.
    private static void Issue(ScriptableRenderContext context, string name, GpuTimer timer = null)
    {
        CommandBuffer commands = CommandBufferPool.Get("Debug");
        if (name != null)
            Begin(commands, name);
        timer?.Mark(commands, name != null);
        if (name == null)
            End(commands);
        if (GL.invertCulling)
            commands.SetInvertCulling(true);
        context.ExecuteCommandBuffer(commands);
        CommandBufferPool.Release(commands);
    }

    private static void BeforePass(ScriptableRenderContext context, ScriptableRenderPass renderPass)
    {
        (Type, RenderPassEvent) key = (renderPass.GetType(), renderPass.renderPassEvent);
        if (!passNames.TryGetValue(key, out string name))
            passNames[key] = name = $"{key.Item1.Name}, {key.Item2}";
        Issue(context, name);
    }

    private static void AfterPass(ScriptableRenderContext context) => Issue(context, null);

    private static void BeforeCamera(ScriptableRenderContext context, ref CameraData cameraData)
    {
        bool main = Cameras.IsMain(cameraData.camera);
        if (main)
        {
            mainCpu.Start();
            mainZone = new Zone("Main camera");
            if (DepthPriming && cameraData.renderer is UniversalRenderer renderer)
            {
                primed = renderer;
                primedBefore = renderer.depthPrimingMode;
                renderer.depthPrimingMode = DepthPrimingMode.Forced;
            }
        }
        Issue(context, $"Camera {cameraData.camera.name}", main ? GpuTimer.MainCamera : null);
    }

    // Also runs when the game's code throws.
    private static void AfterCamera(ScriptableRenderContext context, ref CameraData cameraData)
    {
        bool main = Cameras.IsMain(cameraData.camera);
        Issue(context, null, main ? GpuTimer.MainCamera : null);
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
        GpuTimer.MainCamera.Collect();
        if (StockMirrors)
            GpuTimer.Mirrors.Collect();
    }

    public static string DescribeAndReset(int frames)
    {
        string text = "";
        if (On)
        {
            text = $" | main camera{(DepthPriming ? " with depth priming" : "")}: GPU {GpuTimer.MainCamera.TakeTotal() / frames:0.00} ms/frame, CPU {mainCpu.Elapsed.TotalMilliseconds / frames:0.00} ms/frame";
            if (StockMirrors)
                text += $" | the game's mirrors: GPU {GpuTimer.Mirrors.TakeTotal() / frames:0.00} ms/frame, CPU {stockMirrorCpu.Elapsed.TotalMilliseconds / frames:0.00} ms/frame";
        }
        Reset();
        return text;
    }

    public static void Reset()
    {
        GpuTimer.MainCamera.TakeTotal();
        if (StockMirrors)
            GpuTimer.Mirrors.TakeTotal();
        mainCpu.Reset();
        stockMirrorCpu.Reset();
    }
}
