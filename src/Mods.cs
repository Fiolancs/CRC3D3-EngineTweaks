using System;
using System.Linq;
using BepInEx.Logging;
using CRC3D_RenderOptimize.Common;
using CRC3D_RenderOptimize.Mirrors;
using HarmonyLib;

namespace CRC3D_RenderOptimize;

/// <summary>What this plugin changes in the game, and the switch for all of it.</summary>
internal static class Mods
{
    private static string folder;

    /// <summary>
    /// The kill switch. Off means that no method of the game is patched, nothing of ours renders, and everything we
    /// changed is put back. Only the hotkeys, the window and the log line stay. Not saved: the game always starts with it on.
    /// </summary>
    public static bool On = true;

    public static Feature Mirrors { get; private set; }

    public static void Configure(Settings settings, string id, string pluginFolder, ManualLogSource logger)
    {
        folder = pluginFolder;
        Feature.Configure(id, logger);
        Mirrors = new Feature("Mirror rendering", () => settings.Mirrors.Value, Install, Uninstall);
    }

    /// <summary>
    /// Follows the settings. Not while a frame is being rendered. Returns whether something was switched: all counts
    /// start again then, so that they are about one state only.
    /// </summary>
    public static bool Update()
    {
        if (!Mirrors.Update(On))
            return false;
        Cameras.TakeFrames();
        DepthTests.ResetCounts();
        MirrorViews.ResetCounts();
        if (!Mirrors.On)
            CheckPatches();
        return true;
    }

    private static void Install(Feature owner)
    {
        Cameras.Install(owner.Harmony);
        HiddenRenderers.Install();
        Native.Open(folder);
        DepthTests.Install();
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
            DepthTests.Uninstall();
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
        return Mirrors.Works ? $"mirrors: {MirrorViews.DescribeAndReset(frames)} | {DepthTests.DescribeAndReset(frames)}" : "mirrors: the game's";
    }
}
