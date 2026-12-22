using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using CRC3D_RenderOptimize.Common;
using CRC3D_RenderOptimize.Culling;
using CRC3D_RenderOptimize.Decals;
using CRC3D_RenderOptimize.Mirrors;
using HarmonyLib;

namespace CRC3D_RenderOptimize;

/// <summary>
/// The three modifications, each with its own switch. Only this and the window know all of them. What they share runs
/// as long as one of them is on.
/// </summary>
internal static class Mods
{
    private static Feature[] features;
    private static Func<bool> anyWanted;
    private static Harmony shared;
    private static bool sharing;
    private static string folder;

    /// <summary>
    /// The kill switch. Off means that no method of the game is patched, nothing of ours renders, and everything we
    /// changed is put back. Only the hotkeys, the window and the log line stay. Not saved: the game always starts with it on.
    /// </summary>
    public static bool On = true;

    public static Feature Decals { get; private set; }
    public static Feature Culling { get; private set; }
    public static Feature Mirrors { get; private set; }

    public static void Configure(Settings settings, string id, string pluginFolder, ManualLogSource logger)
    {
        folder = pluginFolder;
        Feature.Configure(id, logger);
        shared = new Harmony($"{id}.shared");
        // The culling first: the others can add their boxes to its long list without a copy.
        Culling = new Feature("Occlusion culling", () => settings.Culling.Value, GpuCulling.Install, GpuCulling.Uninstall);
        Decals = new Feature("Decal prepass skipping", () => settings.Decals.Value, DecalPrepass.Install, DecalPrepass.Uninstall);
        Mirrors = new Feature("Mirror rendering", () => settings.Mirrors.Value, MirrorViews.Install, MirrorViews.Uninstall);
        features = [Culling, Decals, Mirrors];
        anyWanted = () => settings.Culling.Value || settings.Decals.Value || settings.Mirrors.Value;
    }

    /// <summary>
    /// Follows the settings. Not while a frame is being rendered. Returns whether something was switched: all counts
    /// start again then, so that they are about one combination only.
    /// </summary>
    public static bool Update()
    {
        bool share = On && anyWanted();
        if (share && !sharing)
            StartSharing();
        bool switched = false;
        foreach (Feature feature in features)
            switched |= feature.Update(On);
        if (!share && sharing)
            StopSharing();
        if (switched)
        {
            Cameras.TakeFrames();
            DepthTests.ResetCounts();
            GpuCulling.ResetCounts();
            MirrorViews.ResetCounts();
        }
        return switched;
    }

    private static void StartSharing()
    {
        sharing = true;
        try
        {
            Cameras.Install(shared);
            HiddenRenderers.Install(shared);
            Native.Open(folder);
            DepthTests.Install();
        }
        catch (Exception exception)
        {
            // Whoever cannot do without will say so.
            DepthTests.Fail(exception.ToString());
        }
    }

    private static void StopSharing()
    {
        sharing = false;
        DepthTests.Uninstall();
        Cameras.Uninstall();
        shared.UnpatchSelf();
        string[] left = Harmony.GetAllPatchedMethods()
            .Where(method => Harmony.GetPatchInfo(method)?.Owners.Any(owner => owner.StartsWith(Feature.Id, StringComparison.Ordinal)) == true)
            .Select(method => $"{method.DeclaringType?.Name}.{method.Name}").ToArray();
        Feature.Log.LogInfo(left.Length == 0 ? "All modifications are off, no patches left" : $"Patches that could not be removed: {string.Join(", ", left)}");
    }

    /// <summary>Null if nothing keeps flickering, or the culling is off.</summary>
    public static string DescribeFlicker() => Culling.Works && GpuCulling.Running ? GpuCulling.DescribeFlicker() : null;

    public static string DescribeAndReset()
    {
        int frames = Math.Max(1, Cameras.TakeFrames());
        List<string> parts =
        [
            $"decal prepass: {(!Decals.Works ? "stock" : DecalPrepass.Skipping ? "skipped" : "needed")}",
            $"culling: {(!Culling.Works || !GpuCulling.Running ? "the game's" : GpuCulling.DescribeAndReset(frames))}",
            $"mirrors: {(!Mirrors.Works ? "the game's" : MirrorViews.DescribeAndReset(frames))}",
            DepthTests.DescribeAndReset(frames),
        ];
        return string.Join(" | ", parts);
    }
}
