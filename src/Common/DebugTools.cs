using System;
using System.Diagnostics;
using System.Reflection;
using BepInEx;
using BepInEx.Bootstrap;
using HarmonyLib;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace CRC3D3_EngineTweaks.Common;

/// <summary>
/// Names our own work in RenderDoc and puts it into Tracy, through their plugins, if they are there. Also measures the main
/// camera and the game's own mirrors for the log, also for the stock game, to compare with.
///
/// Decided once, when the game starts. When off, nothing is patched, and the calls here return at once.
/// </summary>
internal static class DebugTools
{
    /// <summary>The IDs of the two plugins. They have to load before ours.</summary>
    public const string TracyPlugin = "fiolancs.crc3d3.tracy", RenderDocPlugin = "fiolancs.crc3d3.renderdoc";

    private const int TracyVersion = 3; // of its TracyApi
    private const int RenderDocVersion = 1; // of its RenderDoc class

    private static readonly Stopwatch mainCpu = new(), stockMirrorCpu = new();
    private static Action<string> beginZone; // null: no Tracy
    private static Action endZone;
    private static Action<CommandBuffer, string> beginGpuZone;
    private static Action<CommandBuffer> endGpuZone;
    private static Action<string, double> plot;
    private static Func<bool> hasRenderDoc; // null: its plugin is not installed
    private static Action<CommandBuffer, string> beginRegion;
    private static Action<CommandBuffer> endRegion;
    private static bool? hasRenderPasses;
    private static Zone mainZone;

    public static bool On { get; private set; }
    public static bool HasTracy => beginZone != null;
    /// <summary>Someone sees the names that are given to Begin.</summary>
    public static bool HasNames => beginGpuZone != null || hasRenderDoc?.Invoke() == true;
    /// <summary>The game draws its mirrors itself, so their time is measured here.</summary>
    public static bool StockMirrors;

    public static void Install(string id, string folder)
    {
        try
        {
            Native.Open(folder);
            // Not our plugin's ID, because these patches stay when all modifications are off.
            Harmony harmony = new($"debug.{id}");
            harmony.Patch(Require.Method(typeof(UniversalRenderPipeline), "RenderSingleCamera",
                typeof(ScriptableRenderContext), typeof(CameraData).MakeByRefType()),
                prefix: new HarmonyMethod(typeof(DebugTools), nameof(BeforeCamera)), finalizer: new HarmonyMethod(typeof(DebugTools), nameof(AfterCamera)));
            harmony.Patch(Require.Method(typeof(Mirror_2DandOculus), "Reflection"),
                prefix: new HarmonyMethod(typeof(DebugTools), nameof(BeforeReflection)), finalizer: new HarmonyMethod(typeof(DebugTools), nameof(AfterReflection)));
            RenderPipelineManager.endContextRendering += (context, _) =>
            {
                using Zone zone = new("EngineTweaks.Profiling.Submit");
                context.Submit(); // nothing else comes after the last camera
            };
            On = true;
        }
        catch (Exception exception)
        {
            Feature.Log.LogError($"No times of the cameras: {exception}");
        }
        ConnectTracy();
        Feature.Log.LogInfo($"Profiling: {(On ? "on" : "failed")}, Tracy {(beginZone != null ? "found" : "not used")}. This costs some time in every frame");
    }

    // Null without the plugin. Not AccessTools.TypeByName: it searches every DLL, and logs a warning if there is no such type.
    private static Type ApiOf(string plugin, string type) =>
        Chainloader.PluginInfos.TryGetValue(plugin, out PluginInfo info) ? info.Instance.GetType().Assembly.GetType(type) : null;

    /// <summary>Whether there is a profile or not. Only by name, like Tracy: this plugin has to build and run without it.</summary>
    public static void ConnectRenderDoc()
    {
        if (ApiOf(RenderDocPlugin, "CRC3D3_RenderDoc.RenderDoc") is not { } api)
            return;
        object version = AccessTools.Field(api, "Version")?.GetValue(null);
        if (version is not RenderDocVersion)
        {
            Feature.Log.LogWarning($"No names in RenderDoc: the interface of its plugin has version {version ?? "unknown"}, and we need {RenderDocVersion}");
            return;
        }
        beginRegion = AccessTools.MethodDelegate<Action<CommandBuffer, string>>(Require.Method(api, "Begin"));
        endRegion = AccessTools.MethodDelegate<Action<CommandBuffer>>(Require.Method(api, "End"));
        hasRenderDoc = AccessTools.MethodDelegate<Func<bool>>(Require.Method(api, "get_Available"));
    }

    // Only by name: this plugin has to build and run without Tracy.
    private static void ConnectTracy()
    {
        if (ApiOf(TracyPlugin, "CRC3D3_Tracy.TracyApi") is not { } api)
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
    }

    // ---- For our own code ----

    /// <summary>What the names of all our own regions and zones start with.</summary>
    public const string Ours = "EngineTweaks.";

    /// <summary>Whose code a type is, as the beginning of a name.</summary>
    public static string OwnerOf(Type type)
    {
        string assembly = type.Assembly.GetName().Name;
        if (type.Assembly == typeof(DebugTools).Assembly)
            return Ours;
        return assembly.StartsWith("Unity", StringComparison.Ordinal) ? "Unity." : "CRC3D3.";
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

    /// <summary>Of the commands recorded so far, how many have a Begin without its End.</summary>
    public static int OpenNames { get; private set; }

    /// <summary>Names the commands from here to End, in RenderDoc and in Tracy.</summary>
    public static void Begin(CommandBuffer commands, string name)
    {
        if (!HasNames)
            return;
        OpenNames++;
        beginGpuZone?.Invoke(commands, name);
        beginRegion?.Invoke(commands, name);
    }

    public static void End(CommandBuffer commands)
    {
        if (!HasNames)
            return;
        OpenNames--;
        endRegion?.Invoke(commands);
        endGpuZone?.Invoke(commands);
    }

    /// <summary>After an error: ends the names that were open when the commands last ran. What was recorded since is lost.</summary>
    public static void EndOpen(CommandBuffer commands, int open)
    {
        OpenNames = open;
        for (int i = 0; i < open; i++)
            End(commands);
    }

    // ---- The game's cameras ----

    private static void BeforeCamera(ScriptableRenderContext context, ref CameraData cameraData)
    {
        if (!Cameras.IsMain(cameraData.camera))
            return;
        mainCpu.Start();
        mainZone = new Zone("Unity.RenderSingleCamera, main camera");
        GpuTimer.MainCamera.Mark(context, true);
    }

    // Also runs when the game's code throws.
    private static void AfterCamera(ScriptableRenderContext context, ref CameraData cameraData)
    {
        if (!Cameras.IsMain(cameraData.camera))
            return;
        GpuTimer.MainCamera.Mark(context, false);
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

    public static string Describe(int frames)
    {
        string text = $"GPU {GpuTimer.MainCamera.Total / frames:0.00} ms/frame, CPU {mainCpu.Elapsed.TotalMilliseconds / frames:0.00} ms/frame";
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
