using BepInEx.Configuration;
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
        "Render mirrors our way: only what can be seen in them, mirrors in mirrors, and the largest one without a texture.");

    public readonly ConfigEntry<bool> DecalsAlways = config.Bind("DecalPrepass", "AlwaysSkip", false,
        "For testing: skip them even if there are decals, which disappear.");
    public readonly ConfigEntry<KeyboardShortcut> KillKey = config.Bind("General", "KillSwitchKey", new KeyboardShortcut(KeyCode.F10),
        "Turns all modifications off, as if this plugin was not installed, and on again.");
    public readonly ConfigEntry<int> HideAfter = config.Bind("Culling", "HideAfter", 2, new ConfigDescription(
        "Tests in a row, one per frame, that must not see an object before it is hidden.", new AcceptableValueRange<int>(1, 60)));
    public readonly ConfigEntry<float> MinPixels = config.Bind("Culling", "MinPixels", 3f, new ConfigDescription(
        "Objects smaller than this on screen are hidden too. 0 turns this off.", new AcceptableValueRange<float>(0f, 20f)));
    public readonly ConfigEntry<bool> CullShadows = config.Bind("Culling", "Shadows", true,
        "Also skip the shadow of a hidden object when nothing it could fall on is visible.");

    public readonly ConfigEntry<float> ShadowDrop = config.Bind("Culling", "ShadowDrop", 30f, new ConfigDescription(
        "Metres below an object that its shadow is followed. Lower hides more shadow casters, but high objects lose shadows on the ground.",
        new AcceptableValueRange<float>(5f, 100f)));

    public readonly ConfigEntry<float> CharacterRadius = config.Bind("Culling", "CharacterRadius", 2f, new ConfigDescription(
        "Metres around a character's middle that must be out of sight before it is hidden. Covers what animations can reach.",
        new AcceptableValueRange<float>(1f, 10f)));

    public readonly ConfigEntry<int> MirrorDepth = config.Bind("Mirrors", "MaxDepth", 6, new ConfigDescription(
        "How many mirrors deep a reflection goes, and the most views rendered for one mirror. Beyond it a mirror is black. " +
        "1: no mirrors in mirrors, the cheapest.", new AcceptableValueRange<int>(1, 12)));
    public readonly ConfigEntry<float> MirrorMinPixels = config.Bind("Mirrors", "MinArea", 100f, new ConfigDescription(
        "Mirrors that cover fewer pixels of the screen than this are black.", new AcceptableValueRange<float>(0f, 10000f)));

    public readonly ConfigEntry<bool> StencilMirror = config.Bind("Mirrors", "Stencil", true,
        "Prototype: draw the largest mirror straight into the image instead of a texture. Mirrors inside it are black.");
    public readonly ConfigEntry<bool> MirrorMaskOnly = config.Bind("Mirrors", "MaskOnly", false,
        "For testing: fill the visible part of the largest mirror with one colour.");
    public readonly ConfigEntry<bool> MirrorShowEarly = config.Bind("Mirrors", "ShowEarly", false,
        "For testing, if objects are missing in the largest mirror: switch them on before the main camera's culling, not after it.");

    public readonly ConfigEntry<KeyboardShortcut> WindowKey = config.Bind("Window", "Key", new KeyboardShortcut(KeyCode.F9),
        "Opens and closes the settings window.");
    public readonly ConfigEntry<bool> LogStats = config.Bind("Debug", "LogStats", true,
        "Write the counts of all modifications to the log at a fixed interval.");
    public readonly ConfigEntry<float> LogInterval = config.Bind("Debug", "LogInterval", 5f, new ConfigDescription(
        "Seconds between two log lines.", new AcceptableValueRange<float>(1f, 600f)));

    public void Apply()
    {
        DecalPrepass.Always = DecalsAlways.Value;
        GpuCulling.HideAfter = HideAfter.Value;
        GpuCulling.MinPixels = MinPixels.Value;
        GpuCulling.CullShadows = CullShadows.Value;
        GpuCulling.CharacterRadius = CharacterRadius.Value;
        GpuCulling.ShadowDrop = ShadowDrop.Value;
        MirrorViews.MaxDepth = MirrorDepth.Value;
        MirrorViews.MinPixels = MirrorMinPixels.Value;
        StencilMirrors.Enabled = StencilMirror.Value;
        StencilMirrors.MaskOnly = MirrorMaskOnly.Value;
        StencilMirrors.ShowEarly = MirrorShowEarly.Value;
    }
}
