using BepInEx.Configuration;
using CRC3D_RenderOptimize.Frames;
using CRC3D_RenderOptimize.Mirrors;
using UnityEngine;

namespace CRC3D_RenderOptimize;

/// <summary>Whether mirrors show other mirrors. Auto: only at the game's highest mirror quality.</summary>
internal enum Recursion { Auto, On, Off }

internal sealed class Settings(ConfigFile config)
{
    public readonly ConfigEntry<bool> Mirrors = config.Bind("Mirrors", "Enabled", true,
        "Render mirrors our way: only what can be seen in them, mirrors in mirrors, straight into the image.");

    public readonly ConfigEntry<KeyboardShortcut> KillKey = config.Bind("General", "KillSwitchKey", new KeyboardShortcut(KeyCode.F10),
        "Turns everything off, as if this plugin was not installed, and on again.");
    public readonly ConfigEntry<bool> UncappedFrameRate = config.Bind("General", "UncappedFrameRate", true,
        "Lifts the game's limit of 60 frames per second. No effect with vertical sync on. Also in the game's graphics settings.");

    public readonly ConfigEntry<Recursion> MirrorRecursion = config.Bind("Mirrors", "Recursion", Recursion.Auto,
        "Mirrors in mirrors. Auto: only if the game's mirror quality is High. Without, they look switched off.");
    public readonly ConfigEntry<int> MirrorDepth = config.Bind("Mirrors", "MaxDepth", 6, new ConfigDescription(
        "How many mirrors deep a reflection goes, and how many views are drawn on average for each mirror you look at. Beyond it a mirror looks switched off. " +
        "Only with Recursion.", new AcceptableValueRange<int>(1, 32)));
    public readonly ConfigEntry<int> MirrorDistance = config.Bind("Mirrors", "Distance", 0, new ConfigDescription(
        "Metres that mirrors reflect at least. Farther objects are left out, so more costs time in every mirror. 0: the game's distance, usually 30.",
        new AcceptableValueRange<int>(0, 1000)));
    public readonly ConfigEntry<float> MirrorMinPixels = config.Bind("Mirrors", "MinArea", 100f, new ConfigDescription(
        "Mirrors in mirrors of which fewer pixels than this can be seen look switched off. Those that you see directly are always on.", new AcceptableValueRange<float>(0f, 2000f)));

    public readonly ConfigEntry<float> HideDelay = config.Bind("Mirrors", "HideDelay", 0.3f, new ConfigDescription(
        "Seconds that a mirror stays on after it was last seen. Too short: mirrors flicker behind bars and leaves. Too long: hidden mirrors cost time. " +
        "The log line says how often either happens.", new AcceptableValueRange<float>(0f, 2f)));

    public readonly ConfigEntry<int> Reflectivity = config.Bind("Mirrors", "Reflectivity", 90, new ConfigDescription(
        "Percent of the light that a mirror reflects when you look straight at it. The shallower the angle, the closer to 100. " +
        "Mirrors in mirrors get darker with each one. 100: as in the game.", new AcceptableValueRange<int>(50, 100)));

    public readonly ConfigEntry<KeyboardShortcut> WindowKey = config.Bind("Window", "Key", new KeyboardShortcut(KeyCode.F9),
        "Opens and closes the settings window.");
    public readonly ConfigEntry<bool> Debug = config.Bind("Debug", "Enabled", false,
        "Name all cameras, passes and mirrors for RenderDoc, measure the main camera, log every mirror that goes on or off and every mirror that is seen in another, " +
        "and add zones to Tracy if that plugin is installed. Costs time. Only read when the game starts.");
    public readonly ConfigEntry<bool> Profiling = config.Bind("Debug", "Profiling", false,
        "Only with Enabled: measure every pass on the GPU, and every step of the frame and every script of the game on the CPU, with what the slow ones call, and count what is in the scene. " +
        "Goes to the log together with LogStats, and to Tracy if that plugin is installed. Costs time. Only read when the game starts.");
    public readonly ConfigEntry<float> SceneInterval = config.Bind("Debug", "SceneInterval", 30f, new ConfigDescription(
        "Only with Profiling: seconds between two counts of everything in the scene. Each stops the game for a moment, which is not part of the times. 0: never.",
        new AcceptableValueRange<float>(0f, 600f)));
    public readonly ConfigEntry<bool> DepthPriming = config.Bind("Debug", "DepthPriming", false,
        "Experiment, only with Enabled: use the depth prepass to skip hidden pixels. Some objects can disappear.");
    public readonly ConfigEntry<bool> LogStats = config.Bind("Debug", "LogStats", true,
        "Write the frame rate and the counts of the mirrors to the log at a fixed interval.");
    public readonly ConfigEntry<float> LogInterval = config.Bind("Debug", "LogInterval", 5f, new ConfigDescription(
        "Seconds between two log lines.", new AcceptableValueRange<float>(1f, 600f)));

    public void Apply()
    {
        FrameRate.SetUncapped(UncappedFrameRate.Value);
        MirrorViews.Recursion = MirrorRecursion.Value;
        MirrorViews.DepthLimit = MirrorDepth.Value;
        MirrorViews.HideDelay = HideDelay.Value;
        MirrorViews.LeastDistance = MirrorDistance.Value;
        MirrorViews.MinPixels = MirrorMinPixels.Value;
        StencilMirror.Reflectivity = Reflectivity.Value / 100f;
    }
}
