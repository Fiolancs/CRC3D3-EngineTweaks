using BepInEx.Configuration;
using CRC3D_RenderOptimize.Mirrors;
using UnityEngine;

namespace CRC3D_RenderOptimize;

/// <summary>Settings and live counts. Disabled while closed, so OnGUI costs nothing then.</summary>
internal sealed class ConfigWindow : MonoBehaviour
{
    private Settings settings;
    private Rect area = new(20, 20, 400, 0);
    private float mirrorDepth, mirrorMinPixels, mirrorLimit, mirrorDistance, reflectivity;
    private bool freedCursor, cursorWasVisible, wasOn, tuning, shrink;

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
        mirrorLimit = settings.MirrorLimit.Value;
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
        Cursor.lockState = CursorLockMode.Locked;
        Cursor.visible = cursorWasVisible;
        SetClickToRotate(false);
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
        bool on = Mods.On, tune = tuning;
        Mods.On = Toggle(on, $"<b>All modifications</b> ({settings.KillKey.Value})");
        if (on)
            DrawSettings(tune);
        else
            GUILayout.Label("This is the stock game.");
        GUILayout.Space(8);
        if (on)
            tuning = Toggle(tune, "Show fine tuning");
        Toggle(settings.LogStats, $"Log the frame rate and counts every {settings.LogInterval.Value:0.#} s");
        GUI.DragWindow();
    }

    private void DrawSettings(bool tune)
    {
        GUILayout.Space(8);
        // As it was: what is laid out must not change within an event.
        bool open = settings.Mirrors.Value;
        Toggle(settings.Mirrors, "<b>Change how mirrors are rendered</b>");
        if (Mods.Mirrors.Problem != null)
            GUILayout.Label($"Could not run and is off, see the BepInEx log. {settings.KillKey.Value} twice tries again.");
        if (open)
        {
            Row("Mirrors in view", $"{MirrorViews.InView.All}, {MirrorViews.InView.Hidden} hidden");
            Row("GPU time", $"{StencilMirror.GpuMs:0.00} ms");
            if (Mods.Mirrors.Works && !StencilMirror.Active)
                GUILayout.Label("They use textures, which is slower. See the BepInEx log");
            int limit = Mathf.RoundToInt(mirrorLimit), distance = InTens(mirrorDistance);
            mirrorLimit = Slider(limit == 0 ? $"Mirrors at once: {MirrorViews.GameLimit}, as in the game" : $"Mirrors at once: {limit}", mirrorLimit, 0, 8);
            mirrorDepth = Slider($"Mirrors in mirrors: {mirrorDepth:0} deep", mirrorDepth, 1, 32);
            mirrorDistance = Slider(distance == 0 ? "Distance: as in the game" : $"Distance: at least {distance} m", mirrorDistance, 0, 1000);
            reflectivity = Slider($"Reflectivity: {reflectivity:0} % when seen straight on", reflectivity, 50, 100);
            if (tune)
                mirrorMinPixels = Slider($"Skip mirrors with fewer than {mirrorMinPixels:0} visible pixels", mirrorMinPixels, 0, 2000);
        }
        SaveSliders();
    }

    private void SaveSliders()
    {
        // Every change is written to the config file, so wait until the slider is released.
        if (GUIUtility.hotControl == 0)
        {
            if (Mathf.RoundToInt(mirrorLimit) != settings.MirrorLimit.Value)
                settings.MirrorLimit.Value = Mathf.RoundToInt(mirrorLimit);
            if (Mathf.RoundToInt(mirrorDepth) != settings.MirrorDepth.Value)
                settings.MirrorDepth.Value = Mathf.RoundToInt(mirrorDepth);
            if (Mathf.RoundToInt(reflectivity) != settings.Reflectivity.Value)
                settings.Reflectivity.Value = Mathf.RoundToInt(reflectivity);
            if (InTens(mirrorDistance) != InTens(settings.MirrorDistance.Value))
                settings.MirrorDistance.Value = InTens(mirrorDistance);
            if (Mathf.RoundToInt(mirrorMinPixels) != Mathf.RoundToInt(settings.MirrorMinPixels.Value))
                settings.MirrorMinPixels.Value = Mathf.RoundToInt(mirrorMinPixels);
        }
    }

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

    private static float Slider(string text, float value, float min, float max)
    {
        GUILayout.Label(text);
        return GUILayout.HorizontalSlider(value, min, max);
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
