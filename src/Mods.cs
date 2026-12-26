using System;
using System.Linq;
using BepInEx.Logging;
using CRC3D_RenderOptimize.Bodies;
using CRC3D_RenderOptimize.Common;
using CRC3D_RenderOptimize.Frames;
using CRC3D_RenderOptimize.Mirrors;
using CRC3D_RenderOptimize.Profiling;
using HarmonyLib;

namespace CRC3D_RenderOptimize;

/// <summary>What this plugin changes in the game, and the switch for all of it.</summary>
internal static class Mods
{
    private static string folder;

    /// <summary>
    /// The kill switch. Off means that no method of the game is patched, nothing of ours renders, and everything we
    /// changed is put back. Only the hotkeys, the window, the log, DebugTools and Profile stay. Not saved: the game always starts with it on.
    /// </summary>
    public static bool On = true;

    private static Settings settings;

    public static Feature Mirrors { get; private set; }
    private static Feature frameRate, hiddenBodies;

    public static void Configure(Settings newSettings, string id, string pluginFolder, ManualLogSource logger)
    {
        settings = newSettings;
        folder = pluginFolder;
        Feature.Configure(id, logger);
        if (settings.Debug.Value)
        {
            DebugTools.Install(id, folder, settings.Profiling.Value);
            if (settings.Profiling.Value)
                Profile.Install(id);
        }
        Mirrors = new Feature("Mirror rendering", () => settings.Mirrors.Value, Install, Uninstall);
        frameRate = new Feature("Uncapped frame rate", () => settings.UncappedFrameRate.Value, FrameRate.Install, FrameRate.Uninstall);
        hiddenBodies = new Feature("Skip hidden bodies", () => settings.SkipHiddenBodies.Value, HiddenBodies.Install, HiddenBodies.Uninstall);
    }

    /// <summary>
    /// Follows the settings. Not while a frame is being rendered. Returns whether something was switched: all counts
    /// start again then, so that they are about one state only.
    /// </summary>
    public static bool Update()
    {
        DebugTools.DepthPriming = On && settings.DepthPriming.Value;
        bool switched = frameRate.Update(On) | hiddenBodies.Update(On) | Mirrors.Update(On);
        DebugTools.StockMirrors = !Mirrors.On;
        DebugTools.Collect();
        if (!switched)
            return false;
        GpuTimer.Mirrors.TakeTotal();
        DebugTools.Reset();
        Cameras.TakeFrames();
        MirrorViews.ResetCounts();
        HiddenBodies.Reset();
        if (!On)
            CheckPatches();
        return true;
    }

    private static void Install(Feature owner)
    {
        Cameras.Install(owner.Harmony);
        HiddenRenderers.Install();
        Native.Open(folder);
        MirrorViews.Install(owner);
    }

    private static void Uninstall()
    {
        try
        {
            MirrorViews.Uninstall();
        }
        finally
        {
            Cameras.Uninstall();
        }
    }

    // What is compared with the stock game has to be the stock game.
    private static void CheckPatches()
    {
        string[] left = Harmony.GetAllPatchedMethods()
            .Where(method => Harmony.GetPatchInfo(method)?.Owners.Any(owner => owner.StartsWith(Feature.Id, StringComparison.Ordinal)) == true)
            .Select(method => $"{method.DeclaringType?.Name}.{method.Name}").ToArray();
        Feature.Log.LogInfo(left.Length == 0 ? "No patches left, this is the stock game" : $"Patches that could not be removed: {string.Join(", ", left)}");
    }

    public static string DescribeAndReset()
    {
        int frames = Math.Max(1, Cameras.TakeFrames());
        return (Mirrors.Works ? $"mirrors: {MirrorViews.DescribeAndReset(frames)}" : "mirrors: the game's")
            + (hiddenBodies.Works ? $" | bodies: {HiddenBodies.DescribeAndReset()}" : " | bodies: the game's");
    }
}
