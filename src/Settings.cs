using BepInEx.Configuration;
using CRC3D3_EngineTweaks.Mirrors;

namespace CRC3D3_EngineTweaks;

/// <summary>Whether mirrors show other mirrors. Auto: only at the game's highest mirror quality.</summary>
internal enum Recursion { Auto, On, Off }

internal sealed class Settings(ConfigFile config)
{
    public readonly ConfigEntry<KeyboardShortcut> KillKey = config.Bind("General", "KillSwitchKey", KeyboardShortcut.Empty,
        "Global on/off switch");
    public readonly ConfigEntry<KeyboardShortcut> WindowKey = config.Bind("General", "SettingsWindowKey", KeyboardShortcut.Empty,
        "Opens and closes the settings window.");
    public readonly ConfigEntry<bool> UncappedFrameRate = config.Bind("General", "UncappedFrameRate", true,
        "Lifts the game's limit of 60 frames per second. No effect with v-sync on.");

    public readonly ConfigEntry<bool> SkipHiddenCharacters = config.Bind("Optimization", "SkipIKForHiddenCharacters", true,
        "Do not calculate the IK, twist bones, breast physics and looking at a target of hidden characters.");
    public readonly ConfigEntry<bool> FasterMapLoading = config.Bind("Optimization", "FasterMapLoading", true,
        "Tries to decrease time taken for initial load. Experimental.");
    public readonly ConfigEntry<bool> PreloadMap = config.Bind("Optimization", "PreloadMap", true,
        "Loads the map in the background when the game starts and keeps it in memory. Restart required. Experimental.");
    public readonly ConfigEntry<bool> FasterOutfitChanges = config.Bind("Optimization", "FasterOutfitChanges", true,
        "Batch load small outfit items instead of one by one. Experimental.");
    public readonly ConfigEntry<bool> FasterBoneSearch = config.Bind("Optimization", "FasterBoneSearch", true,
        "Finds the bones for hair and clothes physics faster when characters are loaded. Experimental.");
    public readonly ConfigEntry<bool> FasterTimeSkip = config.Bind("Optimization", "FasterTimeSkip", true,
        "Tries to decrease time taken for skipping forward in time. Experimental.");

    public readonly ConfigEntry<bool> Mirrors = config.Bind("Mirrors", "Enabled", true,
        "Replace game's mirror rendering.");
    public readonly ConfigEntry<Recursion> MirrorRecursion = config.Bind("Mirrors", "Recursion", Recursion.Auto,
        "Mirrors in mirrors. Auto: only if the game's mirror quality is High.");
    public readonly ConfigEntry<int> MirrorDepth = config.Bind("Mirrors", "MaxRecursionDepth", 5, new ConfigDescription(
        "How many mirrors deep mirrors in mirrors go. 0 achieves the same result as turning recursion off.", new AcceptableValueRange<int>(0, 31)));
    public readonly ConfigEntry<float> MirrorMinPixels = config.Bind("Mirrors", "RecursionMinArea", 100f, new ConfigDescription(
        "If a mirror in a mirror is smaller than this number of pixels, skip reflection", new AcceptableValueRange<float>(0f, 2000f)));
    public readonly ConfigEntry<int> MirrorDistance = config.Bind("Mirrors", "MaxDistance", 0, new ConfigDescription(
        "Max distance in metres for object to be inside a reflection. 0 uses the game's setting (30m/15m as of time of writing).",
        new AcceptableValueRange<int>(0, 1000)));
    public readonly ConfigEntry<float> HideDelay = config.Bind("Mirrors", "HideDelay", 0.3f, new ConfigDescription(
        "Seconds that a mirror stays on after it was last seen.", new AcceptableValueRange<float>(0f, 2f)));
    public readonly ConfigEntry<float> Reflectivity = config.Bind("Mirrors", "Reflectivity", 0.9f, new ConfigDescription(
        "Percent light reflected between 0 and 1, inclusive", new AcceptableValueRange<float>(0f, 1f)));

    public readonly ConfigEntry<bool> Debug = config.Bind("Debug", "Enabled", false,
        "Enables debugging tools");
    public readonly ConfigEntry<bool> Profiling = config.Bind("Debug", "Profiling", false,
        "Logs CPU and GPU times. If tracy plugin is installed, also inserts tracy zones. Restart required.");
    public readonly ConfigEntry<bool> LogStats = config.Bind("Debug", "LogStats", true,
        "Log statistics to help track what the mod is doing.");
    public readonly ConfigEntry<float> LogInterval = config.Bind("Debug", "LogInterval", 5f, new ConfigDescription(
        "Interval in seconds between statistics reports", new AcceptableValueRange<float>(1f, 600f)));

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
