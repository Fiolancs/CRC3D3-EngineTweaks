using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using CRC3D_RenderOptimize.Common;
using CRC3D_RenderOptimize.Mirrors;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace CRC3D_RenderOptimize.Profiling;

/// <summary>
/// Where the time of a frame goes, on the CPU and the GPU. Goes into the log, and into Tracy
/// if that plugin is there. Changes nothing that the game does, and stays while the modifications are off, so that
/// the stock game is measured the same way. Decided once, when the game starts.
/// </summary>
internal static class Profile
{
    private const double Smallest = 0.02; // ms a frame, less is left out
    private const int MostRegions = 25, MostSteps = 15, MostScripts = 20, MostParts = 15;

    public static bool On { get; private set; }

    public static void Install(string id)
    {
        try
        {
            // Not our plugin's ID, because these patches stay when all modifications are off.
            Harmony harmony = new($"debug.{id}.profile");
            ScriptTimes.Install(harmony);
            RoomChanges.Install(harmony);
            harmony.Patch(AccessTools.DeclaredMethod(typeof(UniversalRenderPipeline), "RenderSingleCamera",
                [typeof(ScriptableRenderContext), typeof(CameraData).MakeByRefType()]) ?? throw new MissingMethodException("RenderSingleCamera"),
                prefix: new HarmonyMethod(typeof(Profile), nameof(BeforeCamera)), transpiler: new HarmonyMethod(typeof(Profile), nameof(ReplaceCalls)));
            // Not URP's Render, which Harmony can't patch. This is what Unity's native code calls.
            harmony.Patch(AccessTools.DeclaredMethod(typeof(RenderPipelineManager), "DoRenderLoop_Internal")
                ?? throw new MissingMethodException("RenderPipelineManager", "DoRenderLoop_Internal"),
                prefix: new HarmonyMethod(typeof(Profile), nameof(BeforePipeline)), finalizer: new HarmonyMethod(typeof(Profile), nameof(AfterPart)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(RenderPipelineManager), "BeginContextRendering")
                ?? throw new MissingMethodException("RenderPipelineManager", "BeginContextRendering"),
                prefix: new HarmonyMethod(typeof(Profile), nameof(BeforeHandlers)), finalizer: new HarmonyMethod(typeof(Profile), nameof(AfterPart)));
            EngineCounters.Install();
            CpuTimes.Start();
            On = true;
            Feature.Log.LogInfo("Profile: on. All times are somewhat too long because of it");
        }
        catch (Exception exception)
        {
            Feature.Log.LogError($"Profile: failed, nothing is measured: {exception}");
        }
    }

    // ---- The render pipeline ----

    // What its step of the frame takes before this is Unity's own native code, which can't be measured any closer.
    private static void BeforePipeline(out DebugTools.Zone __state) => __state = new("Unity.RenderPipeline, all cameras");

    // All that the game and the mods do right before the first camera.
    private static void BeforeHandlers(out DebugTools.Zone __state) => __state = new("Unity.BeginContextRendering");

    private static void AfterPart(DebugTools.Zone __state) => __state.Dispose();

    // ---- Unity's culling and submit, in the method that all cameras go through ----

    private static bool isMain;

    private static void BeforeCamera(ref CameraData cameraData) => isMain = Cameras.IsMain(cameraData.camera);

    // Unity's own methods are so short that they can be compiled into their callers, where a patch would not see them.
    private static IEnumerable<CodeInstruction> ReplaceCalls(IEnumerable<CodeInstruction> code)
    {
        MethodInfo cull = AccessTools.Method(typeof(ScriptableRenderContext), nameof(ScriptableRenderContext.Cull), [typeof(ScriptableCullingParameters).MakeByRefType()]);
        MethodInfo submit = AccessTools.Method(typeof(ScriptableRenderContext), nameof(ScriptableRenderContext.Submit), []);
        int culls = 0, submits = 0;
        foreach (CodeInstruction instruction in code)
        {
            string replacement = null;
            if (instruction.Calls(cull))
                (replacement, culls) = (nameof(Cull), culls + 1);
            else if (instruction.Calls(submit))
                (replacement, submits) = (nameof(Submit), submits + 1);
            // A method of a struct gets a reference to it first, just like these.
            if (replacement != null)
                (instruction.opcode, instruction.operand) = (OpCodes.Call, AccessTools.DeclaredMethod(typeof(Profile), replacement));
            yield return instruction;
        }
        if (culls != 1 || submits != 1)
            throw new InvalidOperationException($"RenderSingleCamera has {culls} calls of Cull and {submits} of Submit instead of one each");
    }

    private static CullingResults Cull(ref ScriptableRenderContext context, ref ScriptableCullingParameters parameters)
    {
        using DebugTools.Zone zone = new(isMain ? "Unity.Cull, main camera" : "Unity.Cull, other cameras");
        return context.Cull(ref parameters);
    }

    private static void Submit(ref ScriptableRenderContext context)
    {
        using DebugTools.Zone zone = new(isMain ? "Unity.Submit, main camera" : "Unity.Submit, other cameras");
        context.Submit();
    }

    // ---- The log ----

    /// <summary>Once per frame.</summary>
    public static void Update()
    {
        if (!On)
            return;
        EngineCounters.Collect();
    }

    /// <summary>All that was measured since the last Reset.</summary>
    public static void WriteLog(int frames)
    {
        if (!On)
            return;
        Write("engine, average frame", EngineCounters.Describe());
        // Without it no 0 ms, which would look like a result.
        if (DebugTools.On)
        {
            string ours = DebugTools.StockMirrors ? "" : $" | our mirrors: GPU {GpuTimer.Mirrors.Total / frames:0.00} ms/frame, CPU {StencilMirror.CpuTime / frames:0.00} ms/frame";
            Write("main camera", DebugTools.Describe(frames) + ours);
            WriteGpu(frames);
        }
        WriteCpu(frames);
        Write("rooms", RoomChanges.Take());
    }

    /// <summary>What is measured from now on is about another state, or other frames.</summary>
    public static void Reset()
    {
        if (!On)
            return;
        CpuTimes.Reset();
        EngineCounters.Reset();
        DebugTools.TakeRegions(out _);
        FrameSteps.Install();
    }

    private static void WriteGpu(int frames)
    {
        List<(string Name, float Ms, int Count)> regions = DebugTools.TakeRegions(out int lost);
        // Regions are inside a camera, and cameras are not inside each other.
        ILookup<bool, (string Name, double Ms, int Count)> byCamera = regions.Select(region => (region.Name, (double)region.Ms, region.Count))
            .OrderByDescending(region => region.Item2).ToLookup(region => region.Name.StartsWith(DebugTools.CameraName, StringComparison.Ordinal));
        // The main camera has its own line.
        if (byCamera[true].Count() > 1)
            Write("GPU, cameras", Table(byCamera[true], frames, MostRegions));
        ILookup<bool, (string Name, double Ms, int Count)> byOwner = byCamera[false].ToLookup(region => IsOurs(region.Name));
        Write($"GPU, parts of the cameras{(lost > 0 ? $", {lost} of {frames} frames could not be measured" : "")}", Table(byOwner[false], frames, MostRegions));
        Write("GPU, RenderOptimize", Table(byOwner[true], frames, MostRegions));
    }

    private static void WriteCpu(int frames)
    {
        (string Name, double Ms, int Calls)[] steps = [.. CpuTimes.Of(CpuTimes.Kind.Step)];
        double all = steps.Sum(step => step.Ms), waiting = steps.Where(step => step.Name == FrameSteps.Wait).Sum(step => step.Ms);
        Write("CPU, main thread", $"{(all - waiting) / frames:0.00} ms/frame, and {waiting / frames:0.00} waiting for the last image: {Table(steps, frames, MostSteps)}");
        ILookup<bool, (string Name, double Ms, int Calls)> parts = CpuTimes.Of(CpuTimes.Kind.Part).ToLookup(part => IsOurs(part.Name));
        Write("CPU, rendering", Table(parts[false], frames, MostParts));
        Write("CPU, RenderOptimize", Table(parts[true], frames, MostParts));
        Write("CPU, scripts", Table(CpuTimes.Of(CpuTimes.Kind.Script), frames, MostScripts));
    }

    private static bool IsOurs(string name) => name.StartsWith(DebugTools.Ours, StringComparison.Ordinal);

    // Times and how often, for an average frame. The longest first.
    private static string Table(IEnumerable<(string Name, double Ms, int Count)> rows, int frames, int most) =>
        string.Join(", ", rows.Where(row => row.Ms / frames >= Smallest).Take(most).Select(row => $"{row.Name} {row.Ms / frames:0.00} ({(double)row.Count / frames:0.#}x)"));

    private static void Write(string title, string text)
    {
        if (!string.IsNullOrEmpty(text))
            Feature.Log.LogInfo($"Profile: {title}: {text}");
    }
}
