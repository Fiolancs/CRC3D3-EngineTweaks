using BepInEx.Configuration;
using CRC3D_RenderOptimize.Mirrors;
using UnityEngine;

namespace CRC3D_RenderOptimize;

internal sealed class Settings(ConfigFile config)
{
    public readonly ConfigEntry<bool> Mirrors = config.Bind("Mirrors", "Enabled", true,
        "Render mirrors our way: only what can be seen in them, mirrors in mirrors, and without textures.");

    public readonly ConfigEntry<KeyboardShortcut> KillKey = config.Bind("General", "KillSwitchKey", new KeyboardShortcut(KeyCode.F10),
        "Turns the mirrors off, as if this plugin was not installed, and on again.");

    public readonly ConfigEntry<int> MirrorDepth = config.Bind("Mirrors", "MaxDepth", 6, new ConfigDescription(
        "How many mirrors deep a reflection goes, and how many views are drawn on average for each mirror you look at. Beyond it a mirror looks switched off. " +
        "1: no mirrors in mirrors, the cheapest.", new AcceptableValueRange<int>(1, 32)));
    public readonly ConfigEntry<int> MirrorLimit = config.Bind("Mirrors", "MaxMirrors", 0, new ConfigDescription(
        "How many mirrors in view can be on at once, the nearest first. 0: what the game's mirror quality allows, High 2 and the " +
        "others 1. Mirrors stay off if the quality is Off.", new AcceptableValueRange<int>(0, 8)));
    public readonly ConfigEntry<int> MirrorDistance = config.Bind("Mirrors", "Distance", 0, new ConfigDescription(
        "Metres that mirrors reflect at least. Farther objects are left out, so more costs time in every mirror. 0: the game's distance, usually 30.",
        new AcceptableValueRange<int>(0, 1000)));
    public readonly ConfigEntry<float> MirrorMinPixels = config.Bind("Mirrors", "MinArea", 100f, new ConfigDescription(
        "Mirrors of which fewer pixels than this can be seen look switched off, also those in mirrors.", new AcceptableValueRange<float>(0f, 2000f)));

    public readonly ConfigEntry<int> Reflectivity = config.Bind("Mirrors", "Reflectivity", 90, new ConfigDescription(
        "Percent of the light that a mirror reflects when you look straight at it. The shallower the angle, the closer to 100. " +
        "Mirrors in mirrors get darker with each one. 100: as in the game.", new AcceptableValueRange<int>(50, 100)));

    public readonly ConfigEntry<KeyboardShortcut> WindowKey = config.Bind("Window", "Key", new KeyboardShortcut(KeyCode.F9),
        "Opens and closes the settings window.");
    public readonly ConfigEntry<bool> LogStats = config.Bind("Debug", "LogStats", true,
        "Write the frame rate and the counts of the mirrors to the log at a fixed interval.");
    public readonly ConfigEntry<float> LogInterval = config.Bind("Debug", "LogInterval", 5f, new ConfigDescription(
        "Seconds between two log lines.", new AcceptableValueRange<float>(1f, 600f)));

    public void Apply()
    {
        MirrorViews.MaxDepth = MirrorDepth.Value;
        MirrorViews.LimitOverride = MirrorLimit.Value;
        MirrorViews.LeastDistance = MirrorDistance.Value;
        MirrorViews.MinPixels = MirrorMinPixels.Value;
        StencilMirror.Reflectivity = Reflectivity.Value / 100f;
    }
}
