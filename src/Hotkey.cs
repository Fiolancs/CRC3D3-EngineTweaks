using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using CRC3D_RenderOptimize.Common;
using CRC3D_RenderOptimize.Profiling;
using UnityEngine;

namespace CRC3D_RenderOptimize;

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
    private bool wasOn = Mods.On;
    private bool restart; // the last frame was not a normal one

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
        log.LogInfo($"Hotkeys ready: {settings.WindowKey.Value} settings window, {settings.KillKey.Value} all modifications off / on");
    }

    private void Update()
    {
        using DebugTools.Zone zone = new("RenderOptimize.Update");
        if (IsPressed(settings.WindowKey.Value))
            window.Toggle();
        if (IsPressed(settings.KillKey.Value))
            Mods.On = !Mods.On;
        // Also by the window.
        if (Mods.On != wasOn)
        {
            wasOn = Mods.On;
            string message = $"All modifications: {(Mods.On ? "on" : "off, stock game")}";
            log.LogInfo(message);
            toast.Show(message);
        }
        // Here and not when a setting changes, because no frame is being rendered now.
        if (Mods.Update() | restart)
        {
            restart = false;
            StartInterval();
            return;
        }
        Profile.Update();

        framesSinceLog++;
        longestFrame = Mathf.Max(longestFrame, Time.unscaledDeltaTime);
        float elapsed = Time.unscaledTime - lastLog;
        if (elapsed < settings.LogInterval.Value)
            return;
        if (settings.LogStats.Value)
            LogStats(elapsed);
        StartInterval();
    }

    private void StartInterval()
    {
        lastLog = Time.unscaledTime;
        framesSinceLog = 0;
        longestFrame = 0;
        Profile.Reset();
    }

    private void LogStats(float elapsed)
    {
        // Nothing to report in menus and loading screens.
        if (OcclusionCullingMgr.Instance == null)
            return;
        string speed = $"{framesSinceLog / elapsed:0.0} fps (longest frame {longestFrame * 1000:0} ms)";
        if (!Mods.On)
            log.LogInfo($"{speed}, all modifications off{DebugTools.DescribeAndReset(framesSinceLog)}");
        else
            log.LogInfo($"{speed} | {Mods.DescribeAndReset()}{DebugTools.DescribeAndReset(framesSinceLog)}");
        restart = Profile.WriteLog(framesSinceLog, settings.SceneInterval.Value);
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
