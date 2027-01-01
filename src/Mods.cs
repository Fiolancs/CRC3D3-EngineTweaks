using System;
using System.Linq;
using BepInEx.Logging;
using CRC3D3_EngineTweaks.Characters;
using CRC3D3_EngineTweaks.Common;
using CRC3D3_EngineTweaks.Dressing;
using CRC3D3_EngineTweaks.Frames;
using CRC3D3_EngineTweaks.Loading;
using CRC3D3_EngineTweaks.Mirrors;
using CRC3D3_EngineTweaks.Profiling;
using HarmonyLib;

namespace CRC3D3_EngineTweaks;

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
    private static Feature frameRate, hiddenCharacters, mapSetup, mapPreload, groupedItems, boneSearch, finalOutfits;

    public static void Configure(Settings newSettings, string id, string pluginFolder, ManualLogSource logger)
    {
        settings = newSettings;
        folder = pluginFolder;
        Feature.Configure(id, logger);
        DebugTools.ConnectRenderDoc();
        if (settings.Debug.Value && settings.Profiling.Value)
        {
            DebugTools.Install(id, folder);
            Profile.Install(id);
        }
        Mirrors = new Feature(settings.Mirrors, Install, Uninstall);
        frameRate = new Feature(settings.UncappedFrameRate, FrameRate.Install, FrameRate.Uninstall);
        hiddenCharacters = new Feature(settings.SkipHiddenCharacters, HiddenCharacters.Install, HiddenCharacters.Uninstall);
        mapSetup = new Feature(settings.FasterMapLoading, MapSetup.Install, () => { });
        // What is loaded stays until the game exits.
        mapPreload = new Feature(settings.PreloadMap, MapPreload.Install, () => { });
        groupedItems = new Feature(settings.FasterOutfitChanges, GroupedItems.Install, () => { });
        boneSearch = new Feature(settings.FasterBoneSearch, BoneSearch.Install, () => { });
        finalOutfits = new Feature(settings.FasterTimeSkip, FinalOutfits.Install, FinalOutfits.Uninstall);
    }

    /// <summary>
    /// Follows the settings. Not while a frame is being rendered. Returns whether something was switched: all counts
    /// have to start again then, so that they are about one state only.
    /// </summary>
    public static bool Update()
    {
        bool switched = frameRate.Update(On) | hiddenCharacters.Update(On) | mapSetup.Update(On) | mapPreload.Update(On) | groupedItems.Update(On) | boneSearch.Update(On) | finalOutfits.Update(On) | Mirrors.Update(On);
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
        // If an update of the game removed what it needs, even this would throw.
        if (hiddenCharacters.Works)
            HiddenCharacters.Reset();
    }

    private static void Install(Feature owner)
    {
        Cameras.Install(owner.Harmony);
        HiddenRenderers.Install();
        Native.Open(folder);
        MirrorShader.Load(folder);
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
            + (hiddenCharacters.Works ? $" | characters: {HiddenCharacters.Describe()}" : " | characters: the game's");
    }
}
