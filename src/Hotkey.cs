using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using CRC3D3_EngineTweaks.Common;
using CRC3D3_EngineTweaks.Profiling;
using UnityEngine;

namespace CRC3D3_EngineTweaks;

/// <summary>Hotkeys, the periodic log line and the on-screen message.</summary>
internal sealed class Hotkey : MonoBehaviour
{
    private static Hotkey instance;
    private static Settings settings;

    private Toast toast;
    private ConfigWindow window;
    private float lastLog;
    private int framesSinceLog;
    private float longestFrame;
    private bool wasOn = Mods.On;

    public static void Configure(Settings newSettings) => settings = newSettings;

    // Called from rendering, when the engine is fully up. Cheap once the object exists.
    public static void EnsureExists()
    {
        if (instance != null)
            return;
        GameObject owner = ModObject.Root;
        instance = owner.AddComponent<Hotkey>();
        instance.toast = owner.AddComponent<Toast>();
        instance.window = ConfigWindow.Create(owner, settings);
        instance.lastLog = Time.unscaledTime;
        Feature.Log.LogInfo($"Hotkeys: settings window: {settings.WindowKey.Value}, all modifications off / on: {settings.KillKey.Value}");
    }

    private void Update()
    {
        using DebugTools.Zone zone = new("EngineTweaks.Update");
        if (IsPressed(settings.WindowKey.Value))
            window.Toggle();
        if (IsPressed(settings.KillKey.Value))
            Mods.On = !Mods.On;
        // Also by the window.
        if (Mods.On != wasOn)
        {
            wasOn = Mods.On;
            string message = $"All modifications: {(Mods.On ? "on" : "off, stock game")}";
            Feature.Log.LogInfo(message);
            toast.Show(message);
        }
        // Here and not when a setting changes, because no frame is being rendered now.
        if (Mods.Update())
        {
            StartInterval();
            return;
        }

        framesSinceLog++;
        longestFrame = Mathf.Max(longestFrame, Time.unscaledDeltaTime);
        float elapsed = Time.unscaledTime - lastLog;
        if (elapsed < settings.LogInterval.Value)
            return;
        // Nothing to report in menus and loading screens.
        if (OcclusionCullingMgr.Instance != null)
        {
            if (settings.LogsStats)
                LogStats(elapsed);
            Profile.WriteLog(framesSinceLog);
        }
        StartInterval();
    }

    private void StartInterval()
    {
        lastLog = Time.unscaledTime;
        framesSinceLog = 0;
        longestFrame = 0;
        Mods.ResetCounts();
        Profile.Reset();
    }

    private void LogStats(float elapsed) =>
        Feature.Log.LogInfo($"{framesSinceLog / elapsed:0.0} fps (longest frame {longestFrame * 1000:0} ms){(Mods.On ? $" | {Mods.Describe(framesSinceLog)}" : ", all modifications off")}");

    // Not KeyboardShortcut.IsDown: it ignores the shortcut while any other key, such as WASD, is held.
    private static bool IsPressed(KeyboardShortcut key) =>
        key.MainKey != KeyCode.None && UnityInput.Current.GetKeyDown(key.MainKey) && key.Modifiers.All(UnityInput.Current.GetKey);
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
