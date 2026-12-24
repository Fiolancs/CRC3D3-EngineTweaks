using BepInEx.Configuration;
using CRC3D_RenderOptimize.Culling;
using CRC3D_RenderOptimize.Mirrors;
using UnityEngine;

namespace CRC3D_RenderOptimize;

internal sealed class Settings(ConfigFile config)
{
    // Each works on its own, whether the others are on or off.
    public readonly ConfigEntry<bool> Decals = config.Bind("DecalPrepass", "Enabled", true,
        "Skip the depth-normals prepass and the decal passes while no decal can be seen.");
    public readonly ConfigEntry<bool> Culling = config.Bind("Culling", "Enabled", true,
        "Our GPU culling hides single objects, and the game's own occlusion culling is stopped.");
    public readonly ConfigEntry<bool> Mirrors = config.Bind("Mirrors", "Enabled", true,
        "Render mirrors our way: only what can be seen in them, mirrors in mirrors, and without textures.");

    public readonly ConfigEntry<KeyboardShortcut> KillKey = config.Bind("General", "KillSwitchKey", new KeyboardShortcut(KeyCode.F10),
        "Turns all modifications off, as if this plugin was not installed, and on again.");
    public readonly ConfigEntry<bool> FixDirect3D12 = config.Bind("General", "FixDirect3D12Crash", false,
        "Keeps the game from crashing with -force-d3d12 when a save is loaded. Only read when the game starts. Our culling and mirrors still need Direct3D 11.");
    public readonly ConfigEntry<int> HideAfter = config.Bind("Culling", "HideAfter", 2, new ConfigDescription(
        "Tests in a row, one per frame, that must not see an object before it is hidden.", new AcceptableValueRange<int>(1, 60)));
    public readonly ConfigEntry<float> MinPixels = config.Bind("Culling", "MinPixels", 3f, new ConfigDescription(
        "Objects smaller than this on screen are hidden too. 0 turns this off.", new AcceptableValueRange<float>(0f, 20f)));
    public readonly ConfigEntry<bool> CullMirrors = config.Bind("Culling", "Mirrors", true,
        "Also hide in each mirror what cannot be seen there. Off: mirrors draw everything in their view.");
    public readonly ConfigEntry<bool> CullShadows = config.Bind("Culling", "Shadows", true,
        "Also skip the shadow of a hidden object when nothing it could fall on is visible. Characters always work this way.");

    public readonly ConfigEntry<bool> SmallShadows = config.Bind("Culling", "SmallShadows", true,
        "Skip the shadows of small objects in the two farthest of the sun's four shadow cascades.");
    public readonly ConfigEntry<float> SmallInThird = config.Bind("Culling", "SmallShadowPixelsCascade3", 8f, new ConfigDescription(
        "Objects whose longest side is shorter than this, in pixels of the shadow map, have no shadow beyond cascade 2. 8 are about 0.6 m " +
        "on high shadow quality with a field of view of 35.", new AcceptableValueRange<float>(0f, 40f)));
    public readonly ConfigEntry<float> SmallInFourth = config.Bind("Culling", "SmallShadowPixelsCascade4", 4f, new ConfigDescription(
        "The same beyond cascade 3, where pixels are larger. 4 are about 1.4 m.", new AcceptableValueRange<float>(0f, 40f)));
    public readonly ConfigEntry<float> SmallAtMost = config.Bind("Culling", "SmallShadowsMaxSize", 3f, new ConfigDescription(
        "Objects longer than this, in metres, always keep their shadow, however large the pixels are.", new AcceptableValueRange<float>(0f, 10f)));

    public readonly ConfigEntry<float> ShadowDrop = config.Bind("Culling", "ShadowDrop", 30f, new ConfigDescription(
        "Metres below an object that its shadow is followed. Lower hides more shadow casters, but high objects lose shadows on the ground.",
        new AcceptableValueRange<float>(5f, 100f)));

    public readonly ConfigEntry<float> CharacterRadius = config.Bind("Culling", "CharacterRadius", 2f, new ConfigDescription(
        "Metres around a character's middle that must be out of sight before it is hidden. Covers what animations can reach.",
        new AcceptableValueRange<float>(1f, 10f)));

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
        "Write the counts of all modifications to the log at a fixed interval.");
    public readonly ConfigEntry<float> LogInterval = config.Bind("Debug", "LogInterval", 5f, new ConfigDescription(
        "Seconds between two log lines.", new AcceptableValueRange<float>(1f, 600f)));

    public void Apply()
    {
        GpuCulling.HideAfter = HideAfter.Value;
        GpuCulling.MinPixels = MinPixels.Value;
        GpuCulling.CullMirrors = CullMirrors.Value;
        GpuCulling.CullShadows = CullShadows.Value;
        GpuCulling.DropSmallShadows = SmallShadows.Value;
        GpuCulling.SmallInThird = SmallInThird.Value;
        GpuCulling.SmallInFourth = SmallInFourth.Value;
        GpuCulling.SmallAtMost = SmallAtMost.Value;
        GpuCulling.CharacterRadius = CharacterRadius.Value;
        GpuCulling.ShadowDrop = ShadowDrop.Value;
        MirrorViews.MaxDepth = MirrorDepth.Value;
        MirrorViews.LimitOverride = MirrorLimit.Value;
        MirrorViews.LeastDistance = MirrorDistance.Value;
        MirrorViews.MinPixels = MirrorMinPixels.Value;
        StencilMirror.Reflectivity = Reflectivity.Value / 100f;
    }
}
