using System;
using System.Linq;
using BepInEx.Logging;
using CRC3D_RenderOptimize.Bodies;
using CRC3D_RenderOptimize.Common;
using CRC3D_RenderOptimize.Dressing;
using CRC3D_RenderOptimize.Frames;
using CRC3D_RenderOptimize.Loading;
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
    private static Feature frameRate, hiddenBodies, mapSetup, groupedItems, finalOutfits;

    public static void Configure(Settings newSettings, string id, string pluginFolder, ManualLogSource logger)
    {
        settings = newSettings;
        folder = pluginFolder;
        Feature.Configure(id, logger);
        if (settings.Debug.Value && settings.Profiling.Value)
        {
            DebugTools.Install(id, folder);
            Profile.Install(id);
        }
        Mirrors = new Feature("Mirror rendering", () => settings.Mirrors.Value, Install, Uninstall);
        frameRate = new Feature("Uncapped frame rate", () => settings.UncappedFrameRate.Value, FrameRate.Install, FrameRate.Uninstall);
        hiddenBodies = new Feature("Skip hidden bodies", () => settings.SkipHiddenBodies.Value, HiddenBodies.Install, HiddenBodies.Uninstall);
        mapSetup = new Feature("Faster map loading", () => settings.FasterMapLoading.Value, MapSetup.Install, () => { });
        groupedItems = new Feature("Faster outfit changes", () => settings.FasterOutfitChanges.Value, GroupedItems.Install, () => { });
        finalOutfits = new Feature("Faster time skip", () => settings.FasterTimeSkip.Value, FinalOutfits.Install, FinalOutfits.Uninstall);
    }

    /// <summary>
    /// Follows the settings. Not while a frame is being rendered. Returns whether something was switched: all counts
    /// have to start again then, so that they are about one state only.
    /// </summary>
    public static bool Update()
    {
        DebugTools.DepthPriming = On && settings.DepthPriming.Value;
        bool switched = frameRate.Update(On) | hiddenBodies.Update(On) | mapSetup.Update(On) | groupedItems.Update(On) | finalOutfits.Update(On) | Mirrors.Update(On);
        DebugTools.StockMirrors = !Mirrors.On;
        DebugTools.Collect();
        if (switched && !On)
            CheckPatches();
        return switched;
    }

    public static void ResetCounts()
    {
        DebugTools.Reset();
        Cameras.TakeFrames();
        MirrorViews.ResetCounts();
        HiddenBodies.Reset();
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

    public static string Describe()
    {
        int frames = Math.Max(1, Cameras.TakeFrames());
        return (Mirrors.Works ? $"mirrors: {MirrorViews.Describe(frames)}" : "mirrors: the game's")
            + (hiddenBodies.Works ? $" | bodies: {HiddenBodies.Describe()}" : " | bodies: the game's");
    }
}
