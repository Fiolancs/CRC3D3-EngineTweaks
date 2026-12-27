using BepInEx.Configuration;
using CRC3D_RenderOptimize.Mirrors;
using UnityEngine;

namespace CRC3D_RenderOptimize;

/// <summary>Whether mirrors show other mirrors. Auto: only at the game's highest mirror quality.</summary>
internal enum Recursion { Auto, On, Off }

internal sealed class Settings(ConfigFile config)
{
    public readonly ConfigEntry<KeyboardShortcut> KillKey = config.Bind("General", "KillSwitchKey", new KeyboardShortcut(KeyCode.F10),
        "Turns everything off, as if this plugin was not installed, and on again.");
    public readonly ConfigEntry<KeyboardShortcut> WindowKey = config.Bind("General", "SettingsWindowKey", new KeyboardShortcut(KeyCode.F9),
        "Opens and closes the settings window.");
    public readonly ConfigEntry<bool> UncappedFrameRate = config.Bind("General", "UncappedFrameRate", true,
        "Lifts the game's limit of 60 frames per second. No effect with vertical sync on.");

    public readonly ConfigEntry<bool> SkipHiddenBodies = config.Bind("Optimization", "SkipIKForHiddenCharacters", true,
        "Do not calculate the IK, twist bones and breast physics of characters that the game hides. Their animation goes on.");
    public readonly ConfigEntry<bool> FasterMapLoading = config.Bind("Optimization", "FasterMapLoading", true,
        "Load all characters of the map at the same time instead of one after another, which shortens the black screen. For the next time that the map loads.");
    public readonly ConfigEntry<bool> FasterOutfitChanges = config.Bind("Optimization", "FasterOutfitChanges", true,
        "Put on several small clothing items per frame instead of one. Takes up to 2 ms of a frame while someone changes.");
    public readonly ConfigEntry<bool> FasterTimeSkip = config.Bind("Optimization", "FasterTimeSkip", true,
        "Working characters only put on their last outfit when time is skipped, all at the same time, instead of one for each time of the day.");

    public readonly ConfigEntry<bool> Mirrors = config.Bind("Mirrors", "Enabled", true,
        "Render mirrors our way: only what can be seen in them, mirrors in mirrors, straight into the image.");
    public readonly ConfigEntry<Recursion> MirrorRecursion = config.Bind("Mirrors", "Recursion", Recursion.Auto,
        "Mirrors in mirrors. Auto: only if the game's mirror quality is High. Without, they look switched off.");
    public readonly ConfigEntry<int> MirrorDepth = config.Bind("Mirrors", "MaxRecursionDepth", 5, new ConfigDescription(
        "How many mirrors deep mirrors in mirrors go, and how many of them are drawn on average for each mirror you look at. Beyond it a mirror looks switched off. " +
        "0: no mirrors in mirrors. Only with Recursion.", new AcceptableValueRange<int>(0, 31)));
    public readonly ConfigEntry<float> MirrorMinPixels = config.Bind("Mirrors", "RecursionMinArea", 100f, new ConfigDescription(
        "Mirrors in mirrors of which fewer pixels than this can be seen look switched off. Those that you see directly are always on.", new AcceptableValueRange<float>(0f, 2000f)));
    public readonly ConfigEntry<int> MirrorDistance = config.Bind("Mirrors", "MaxDistance", 0, new ConfigDescription(
        "Metres that mirrors reflect, from the mirror on. Farther objects are left out, so more costs time in every mirror. 0: the game's distance, usually 30 from the camera.",
        new AcceptableValueRange<int>(0, 1000)));
    public readonly ConfigEntry<float> HideDelay = config.Bind("Mirrors", "HideDelay", 0.3f, new ConfigDescription(
        "Seconds that a mirror stays on after it was last seen. Too short: mirrors flicker behind bars and leaves. Too long: hidden mirrors cost time. " +
        "The log line says how many went off and were back soon.", new AcceptableValueRange<float>(0f, 2f)));
    public readonly ConfigEntry<float> Reflectivity = config.Bind("Mirrors", "Reflectivity", 0.9f, new ConfigDescription(
        "Share of the light that a mirror reflects when you look straight at it. The shallower the angle, the closer to 1. " +
        "Mirrors in mirrors get darker with each one. 1: as in the game.", new AcceptableValueRange<float>(0f, 1f)));

    public readonly ConfigEntry<bool> Debug = config.Bind("Debug", "Enabled", false,
        "Without it, nothing else in this section does anything.");
    public readonly ConfigEntry<bool> Profiling = config.Bind("Debug", "Profiling", false,
        "Name all cameras, passes and mirrors for RenderDoc, and measure every pass on the GPU, and every step of the frame and the game's slowest scripts on the CPU. " +
        "The times go to the log, and to Tracy if that plugin is installed. Costs time. Needs a restart of the game.");
    public readonly ConfigEntry<bool> DepthPriming = config.Bind("Debug", "DepthPriming", false,
        "Experiment, only with Profiling: use the depth prepass to skip hidden pixels. Some objects can disappear.");
    public readonly ConfigEntry<bool> LogStats = config.Bind("Debug", "LogStats", true,
        "Write the frame rate and the counts of mirrors and characters to the log, every mirror that goes on or off, and every mirror that is seen in another.");
    public readonly ConfigEntry<float> LogInterval = config.Bind("Debug", "LogInterval", 5f, new ConfigDescription(
        "Seconds between two log lines, of LogStats and of Profiling.", new AcceptableValueRange<float>(1f, 600f)));

    public bool LogsStats => Debug.Value && LogStats.Value;

    public void Apply()
    {
        MirrorViews.Recursion = MirrorRecursion.Value;
        MirrorViews.DepthLimit = MirrorDepth.Value;
        MirrorViews.HideDelay = HideDelay.Value;
        MirrorViews.MaxDistance = MirrorDistance.Value;
        MirrorViews.MinPixels = MirrorMinPixels.Value;
        StencilMirror.Reflectivity = Reflectivity.Value;
        MirrorViews.LogChanges = LogsStats;
    }
}
