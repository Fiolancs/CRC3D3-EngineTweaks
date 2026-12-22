using System.IO;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace CRC3D_RenderOptimize;

[BepInPlugin("github.fiolancs.plugins.crc3d3renderoptimize", "CRC3D3-RenderOptimize", "0.0.14")]
public class Plugin : BaseUnityPlugin
{
    // Nothing here may depend on this component staying alive: unless BepInEx's HideManagerGameObject
    // is on, its manager object can be destroyed during startup, and Update never runs.
    private void Awake()
    {
        Settings settings = new(Config);
        settings.Apply();
        Config.SettingChanged += (_, _) => settings.Apply();

        Hotkey.Configure(settings, Logger);
        Mods.Configure(Info.Metadata.GUID, Path.GetDirectoryName(Info.Location), Logger);
        Mods.Set(true);
    }

    private void OnDestroy() => Logger.LogInfo("BepInEx manager object destroyed; the plugin keeps running");
}

/// <summary>
/// The kill switch. Off means that no method of the game is patched, nothing of ours renders, and everything we
/// changed is put back. Only the hotkeys, the window and the log line stay.
/// </summary>
internal static class Mods
{
    private static string id, folder;
    private static ManualLogSource log;

    /// <summary>Not saved: the game always starts with everything on.</summary>
    public static bool On { get; private set; }

    public static void Configure(string harmonyId, string pluginFolder, ManualLogSource logger) => (id, folder, log) = (harmonyId, pluginFolder, logger);

    /// <summary>Not while a frame is being rendered.</summary>
    public static void Set(bool on)
    {
        if (on == On)
            return;
        On = on;
        if (on)
        {
            DecalPrepass.Install(new Harmony(id), log);
            GpuCulling.Install(new Harmony(id + ".culling"), folder, log);
            return;
        }
        // One must not keep the other from being removed.
        Try(GpuCulling.Uninstall);
        Try(DecalPrepass.Uninstall);
        string[] left = Harmony.GetAllPatchedMethods().Where(method => Harmony.GetPatchInfo(method)?.Owners.Any(owner => owner.StartsWith(id, System.StringComparison.Ordinal)) == true)
            .Select(method => $"{method.DeclaringType?.Name}.{method.Name}").ToArray();
        log.LogInfo(left.Length == 0 ? "All modifications are off, no patches left" : $"Patches that could not be removed: {string.Join(", ", left)}");
    }

    private static void Try(System.Action action)
    {
        try
        {
            action();
        }
        catch (System.Exception exception)
        {
            log.LogError(exception);
        }
    }
}

public enum CullingMode { Ours, Game }

internal sealed class Settings(ConfigFile config)
{
    public readonly ConfigEntry<DecalMode> Mode = config.Bind("DecalPrepass", "Mode", DecalMode.Auto,
        "Auto: skip the depth-normals prepass and decal passes while no decal is in use.\n" +
        "Stock: always render them, like the unmodded game.\n" +
        "Skip: never render them. Decals disappear; for testing only.");

    public readonly ConfigEntry<CullingMode> Culling = config.Bind("Culling", "Mode", CullingMode.Ours,
        "Ours: our GPU culling hides single objects and the game's own culling is stopped.\n" +
        "Game: only the game's own culling, like the unmodded game.");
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
        "Write the culling counts to the log at a fixed interval.");
    public readonly ConfigEntry<float> LogInterval = config.Bind("Debug", "LogInterval", 5f, new ConfigDescription(
        "Seconds between two log lines.", new AcceptableValueRange<float>(1f, 600f)));

    public void Apply()
    {
        DecalPrepass.Mode = Mode.Value;
        GpuCulling.Enabled = Culling.Value == CullingMode.Ours;
        GpuCulling.HideAfter = HideAfter.Value;
        GpuCulling.MinPixels = MinPixels.Value;
        GpuCulling.CullShadows = CullShadows.Value;
        GpuCulling.CharacterRadius = CharacterRadius.Value;
        GpuCulling.ShadowDrop = ShadowDrop.Value;
        Mirrors.MaxDepth = MirrorDepth.Value;
        Mirrors.MinPixels = MirrorMinPixels.Value;
        StencilMirrors.Enabled = StencilMirror.Value;
        StencilMirrors.MaskOnly = MirrorMaskOnly.Value;
        StencilMirrors.ShowEarly = MirrorShowEarly.Value;
    }
}

/// <summary>Hotkeys, the periodic log line and the on-screen message, on an object of their own.</summary>
internal sealed class Hotkey : MonoBehaviour
{
    private static Hotkey instance;
    private static Settings settings;
    private static ManualLogSource log;

    private Toast toast;
    private ConfigWindow window;
    private float lastLog;
    private int framesSinceLog;
    private float longestFrame;

    public static void Configure(Settings newSettings, ManualLogSource logger)
    {
        settings = newSettings;
        log = logger;
    }

    // Called from rendering, when the engine is fully up. Cheap once the object exists.
    public static void EnsureExists()
    {
        if (instance != null)
            return;
        GameObject owner = new("CRC3D_RenderOptimize") { hideFlags = HideFlags.HideAndDontSave };
        DontDestroyOnLoad(owner);
        instance = owner.AddComponent<Hotkey>();
        instance.toast = owner.AddComponent<Toast>();
        instance.window = ConfigWindow.Create(owner, settings);
        instance.lastLog = Time.unscaledTime;
        log.LogInfo($"Hotkeys ready: {settings.WindowKey.Value} settings window, {settings.KillKey.Value} all modifications on / off");
    }

    private void Update()
    {
        if (IsPressed(settings.WindowKey.Value))
            window.Toggle();
        if (IsPressed(settings.KillKey.Value))
        {
            string message = $"All modifications: {(Mods.On ? "off, stock game" : "on")}";
            log.LogInfo(message);
            Mods.Set(!Mods.On);
            toast.Show(message);
        }

        framesSinceLog++;
        longestFrame = Mathf.Max(longestFrame, Time.unscaledDeltaTime);
        float elapsed = Time.unscaledTime - lastLog;
        if (elapsed < settings.LogInterval.Value)
            return;
        if (settings.LogStats.Value)
            LogStats(elapsed);
        lastLog = Time.unscaledTime;
        framesSinceLog = 0;
        longestFrame = 0;
    }

    private void LogStats(float elapsed)
    {
        // Nothing to report in menus and loading screens.
        if (OcclusionCullingMgr.Instance == null)
            return;
        string speed = $"{framesSinceLog / elapsed:0.0} fps (longest frame {longestFrame * 1000:0} ms)";
        if (!Mods.On)
        {
            log.LogInfo($"{speed}, all modifications off");
            return;
        }
        log.LogInfo($"{speed}, prepass {(DecalPrepass.Skipping ? "skipped" : "on")} | " +
            $"culling: {(GpuCulling.Running ? $"ours, {GpuCulling.DescribeAndReset()}" : "the game's")}");
    }

    // Not KeyboardShortcut.IsDown: it ignores the shortcut while any other key, such as WASD, is held.
    private static bool IsPressed(KeyboardShortcut key) =>
        UnityInput.Current.GetKeyDown(key.MainKey) && key.Modifiers.All(UnityInput.Current.GetKey);
}

// Separate component so that OnGUI only runs while a message is showing.
internal sealed class Toast : MonoBehaviour
{
    private string text;
    private float hideAt;

    private void Awake()
    {
        useGUILayout = false;
        enabled = false;
    }

    public void Show(string message)
    {
        text = message;
        hideAt = Time.unscaledTime + 2.5f;
        enabled = true;
    }

    private void OnGUI()
    {
        GUI.Box(new Rect(20, 20, 420, 26), text);
        if (Time.unscaledTime > hideAt)
            enabled = false;
    }
}
