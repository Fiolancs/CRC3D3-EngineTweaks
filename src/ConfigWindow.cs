using BepInEx.Configuration;
using CRC3D_RenderOptimize.Common;
using CRC3D_RenderOptimize.Mirrors;
using CrcMove;
using CrcMove.Controller;
using UnityEngine;

namespace CRC3D_RenderOptimize;

/// <summary>Settings and live counts. Disabled while closed, so OnGUI costs nothing then.</summary>
internal sealed class ConfigWindow : MonoBehaviour
{
    private const float LabelWidth = 130, ValueWidth = 75;

    private Settings settings;
    private Rect area = new(20, 20, 400, 0);
    private float mirrorDepth, mirrorMinPixels, mirrorDistance, reflectivity, hideDelay;
    private bool freedCursor, cursorWasVisible, wasOn, shrink;
    private (bool Walking, bool FirstPerson) lockedFor;
    private static readonly string[] recursionNames = ["Auto", "On", "Off"]; // in the order of Recursion

    public static ConfigWindow Create(GameObject owner, Settings settings)
    {
        ConfigWindow window = owner.AddComponent<ConfigWindow>();
        window.enabled = false;
        window.settings = settings;
        return window;
    }

    public void Toggle() => enabled = !enabled;

    private void OnEnable()
    {
        if (settings == null)
            return;
        mirrorDepth = settings.MirrorDepth.Value;
        hideDelay = settings.HideDelay.Value;
        mirrorDistance = settings.MirrorDistance.Value;
        reflectivity = settings.Reflectivity.Value;
        mirrorMinPixels = settings.MirrorMinPixels.Value;
    }

    // The game locks and hides the cursor while walking, and may lock it again at any time.
    private void LateUpdate()
    {
        if (Cursor.lockState == CursorLockMode.Locked)
        {
            if (!freedCursor)
                cursorWasVisible = Cursor.visible;
            freedCursor = true;
            lockedFor = LockReasons();
            Cursor.lockState = CursorLockMode.None;
            SetClickToRotate(true);
        }
        if (freedCursor)
            Cursor.visible = true;
    }

    private void OnDisable()
    {
        if (!freedCursor)
            return;
        freedCursor = false;
        // The game has moved on, for example to a menu, and has set the cursor as it wants it.
        if (LockReasons() != lockedFor)
            return;
        Cursor.lockState = CursorLockMode.Locked;
        Cursor.visible = cursorWasVisible;
        SetClickToRotate(false);
    }

    // What the game locks the cursor for.
    private static (bool Walking, bool FirstPerson) LockReasons()
    {
        PlayerMoveController player = PlayerMoveController.Instance;
        bool walking = player != null && player.Controller != null && player.Controller.currentMode == PlayerInput.Mode.Move;
        return (walking, global::FPSCamera.Instance != null || CrcMove.FPSCamera.Instance != null);
    }

    // What the game's own F1 key does together with the cursor lock. Otherwise the view follows the mouse.
    private static void SetClickToRotate(bool value)
    {
        CameraMain camera = GameMain.MainCamera;
        if (camera != null)
            camera.clickToRotate = value;
    }

    private void OnGUI()
    {
        float scale = Mathf.Max(1f, Screen.height / 1080f);
        GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1));
        shrink |= Mods.On != wasOn;
        wasOn = Mods.On;
        // A window only grows by itself.
        if (shrink && Event.current.type == EventType.Layout)
        {
            shrink = false;
            area.height = 0;
        }
        area = GUILayout.Window(0x43524333, area, Draw, $"Render Optimize ({settings.WindowKey.Value} closes)");
    }

    private void Draw(int id)
    {
        // What is laid out must not change within an event, so all switches count as they were.
        bool on = Mods.On;
        Mods.On = Toggle(on, $"<b>All modifications</b> ({settings.KillKey.Value})");
        if (on)
            DrawSettings();
        else
            GUILayout.Label("This is the stock game.");
        GUILayout.Space(8);
        if (settings.Debug.Value)
            Toggle(settings.LogStats, $"Log the frame rate and counts every {settings.LogInterval.Value:0.#} s");
        GUI.DragWindow();
    }

    private void DrawSettings()
    {
        GUILayout.Space(8);
        Toggle(settings.UncappedFrameRate, "Uncapped frame rate (with vertical sync off)");
        Toggle(settings.SkipHiddenBodies, "Skip IK and breast physics of hidden characters");
        Toggle(settings.FasterMapLoading, "Faster map loading (from the next load on)");
        Toggle(settings.FasterOutfitChanges, "Faster outfit changes");
        Toggle(settings.FasterTimeSkip, "Faster time skip (only the last outfits)");
        // As it was: what is laid out must not change within an event.
        bool open = settings.Mirrors.Value;
        Toggle(settings.Mirrors, "<b>Change how mirrors are rendered</b>");
        if (Mods.Mirrors.Problem != null)
            GUILayout.Label($"Could not run and is off, see the BepInEx log. {settings.KillKey.Value} twice tries again.");
        if (open)
        {
            Row("Mirrors in view", $"{MirrorViews.InView.All}, {MirrorViews.InView.Hidden} hidden");
            if (DebugTools.On)
                Row("GPU time", $"{GpuTimer.Mirrors.Average:0.00} ms");
            int distance = InTens(mirrorDistance);
            DrawRecursion();
            mirrorDepth = Slider("Mirrors in mirrors", $"{mirrorDepth:0} deep", mirrorDepth, 0, 31);
            mirrorMinPixels = Slider("Smallest in mirrors", $"{mirrorMinPixels:0} pixels", mirrorMinPixels, 0, 2000);
            mirrorDistance = Slider("Reflected distance", distance == 0 ? "game's" : $"{distance} m", mirrorDistance, 0, 1000);
            reflectivity = Slider("Reflectivity", $"{reflectivity:0.00}", reflectivity, 0, 1);
            hideDelay = Slider("Hide after", $"{hideDelay:0.00} s", hideDelay, 0, 2);
            if (DebugTools.On)
                Toggle(settings.DepthPriming, "Experiment: depth priming");
        }
        SaveSliders();
    }

    private void SaveSliders()
    {
        // Every change is written to the config file, so wait until the slider is released.
        if (GUIUtility.hotControl == 0)
        {
            if (InHundredths(hideDelay) != InHundredths(settings.HideDelay.Value))
                settings.HideDelay.Value = InHundredths(hideDelay) / 100f;
            if (Mathf.RoundToInt(mirrorDepth) != settings.MirrorDepth.Value)
                settings.MirrorDepth.Value = Mathf.RoundToInt(mirrorDepth);
            if (InHundredths(reflectivity) != InHundredths(settings.Reflectivity.Value))
                settings.Reflectivity.Value = InHundredths(reflectivity) / 100f;
            if (InTens(mirrorDistance) != InTens(settings.MirrorDistance.Value))
                settings.MirrorDistance.Value = InTens(mirrorDistance);
            if (Mathf.RoundToInt(mirrorMinPixels) != Mathf.RoundToInt(settings.MirrorMinPixels.Value))
                settings.MirrorMinPixels.Value = Mathf.RoundToInt(mirrorMinPixels);
        }
    }

    private static int InHundredths(float value) => Mathf.RoundToInt(value * 100);

    private static int InTens(float value) => Mathf.RoundToInt(value / 10) * 10;

    private void Toggle(ConfigEntry<bool> entry, string text)
    {
        bool value = Toggle(entry.Value, text);
        if (value != entry.Value)
            entry.Value = value;
    }

    private bool Toggle(bool value, string text)
    {
        bool now = GUILayout.Toggle(value, " " + text);
        shrink |= now != value;
        return now;
    }

    // All on one line.
    private static float Slider(string label, string text, float value, float min, float max)
    {
        GUILayout.BeginHorizontal();
        GUILayout.Label(label, GUILayout.Width(LabelWidth));
        GUILayout.BeginVertical();
        GUILayout.Space(9); // in the middle of the line
        value = GUILayout.HorizontalSlider(value, min, max);
        GUILayout.EndVertical();
        GUILayout.Label(text, GUILayout.Width(ValueWidth));
        GUILayout.EndHorizontal();
        return value;
    }

    private void DrawRecursion()
    {
        GUILayout.BeginHorizontal();
        GUILayout.Label("Recursion", GUILayout.Width(LabelWidth));
        int before = (int)settings.MirrorRecursion.Value, now = GUILayout.Toolbar(before, recursionNames);
        GUILayout.EndHorizontal();
        if (now != before)
            settings.MirrorRecursion.Value = (Recursion)now;
    }

    private static void Row(string label, string value)
    {
        GUILayout.BeginHorizontal();
        GUILayout.Label(label);
        GUILayout.FlexibleSpace();
        GUILayout.Label(value);
        GUILayout.EndHorizontal();
    }
}
