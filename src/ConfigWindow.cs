using BepInEx.Configuration;
using CRC3D_RenderOptimize.Common;
using CRC3D_RenderOptimize.Culling;
using CRC3D_RenderOptimize.Decals;
using CRC3D_RenderOptimize.Mirrors;
using UnityEngine;

namespace CRC3D_RenderOptimize;

/// <summary>Settings and live counts. Disabled while closed, so OnGUI costs nothing then.</summary>
internal sealed class ConfigWindow : MonoBehaviour
{
    private const float RefreshInterval = 0.5f;

    private Settings settings;
    private Rect area = new(20, 20, 400, 0);
    private CullingStats stats;
    private float nextRefresh, hideAfter, minPixels, shadowDrop, characterRadius, mirrorDepth, mirrorMinPixels, mirrorLimit, mirrorDistance, reflectivity, smallInThird, smallInFourth, smallAtMost;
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
        nextRefresh = 0;
        if (settings == null)
            return;
        hideAfter = settings.HideAfter.Value;
        minPixels = settings.MinPixels.Value;
        shadowDrop = settings.ShadowDrop.Value;
        characterRadius = settings.CharacterRadius.Value;
        smallInThird = settings.SmallInThird.Value;
        smallInFourth = settings.SmallInFourth.Value;
        smallAtMost = settings.SmallAtMost.Value;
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
        if (Time.unscaledTime < nextRefresh)
            return;
        nextRefresh = Time.unscaledTime + RefreshInterval;
        if (GpuCulling.Running)
            stats = GpuCulling.GetStats();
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
        Toggle(settings.LogStats, $"Log the counts every {settings.LogInterval.Value:0.#} s");
        GUI.DragWindow();
    }

    private void DrawSettings(bool tune)
    {
        GUILayout.Space(8);
        if (Section(settings.Decals, Mods.Decals, "Skip the decal prepass"))
            Row(DecalPrepass.Skipping ? "Skipped" : "Needed", $"{DecalPrepass.LiveCount} decals");

        if (Section(settings.Culling, Mods.Culling, "Replace the occlusion culling"))
        {
            if (GpuCulling.Running)
                Row("Objects hidden", $"{stats.Hidden} of {stats.InView} in view");
            else if (Mods.Culling.Works)
                GUILayout.Label("Now: the game's, no world or main camera");
            if (settings.Mirrors.Value)
                Toggle(settings.CullMirrors, $"Also inside mirrors: {GpuCulling.InMirrors.Hidden} of {GpuCulling.InMirrors.Objects} hidden");
            bool dropsSmall = settings.SmallShadows.Value;
            Toggle(settings.SmallShadows, $"Skip small far shadows: {stats.SmallShadowsOff} off");
            if (dropsSmall)
            {
                smallInThird = Slider($"In cascade 3: under {smallInThird:0.0} shadow pixels, now {GpuCulling.ThirdLimit:0.0} m", smallInThird, 0, 40);
                smallInFourth = Slider($"In cascade 4: under {smallInFourth:0.0} shadow pixels, now {GpuCulling.FourthLimit:0.0} m", smallInFourth, 0, 40);
                smallAtMost = Slider($"But never objects over {smallAtMost:0.0} m", smallAtMost, 0, 10);
            }
            if (tune)
                DrawCullingTuning();
        }

        if (Section(settings.Mirrors, Mods.Mirrors, "Change how mirrors are rendered"))
        {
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

    private void DrawCullingTuning()
    {
        if (GpuCulling.Running)
        {
            Row("Draws skipped", $"{stats.HiddenDraws} of {stats.InViewDraws}");
            Row("Shadow casters switched off", stats.ShadowsOff.ToString());
            Row("Characters hidden", $"{stats.NpcsHidden} of {stats.Npcs}");
            Row("Unseen characters kept for shadows", stats.NpcsForShadow.ToString());
        }
        hideAfter = Slider($"Hide after {hideAfter:0} unseen frames", hideAfter, 1, 60);
        minPixels = Slider($"Hide objects smaller than {minPixels:0.0} pixels", minPixels, 0, 20);
        characterRadius = Slider($"Room for character animations: {characterRadius:0.0} m", characterRadius, 1, 10);
        Toggle(settings.CullShadows, "Skip shadows of objects that cannot be seen");
        shadowDrop = Slider($"Follow shadows {shadowDrop:0} m below an object", shadowDrop, 5, 100);
    }

    private void SaveSliders()
    {
        // Every change is written to the config file, so wait until the slider is released.
        if (GUIUtility.hotControl == 0)
        {
            if (Mathf.RoundToInt(hideAfter) != settings.HideAfter.Value)
                settings.HideAfter.Value = Mathf.RoundToInt(hideAfter);
            if (!Mathf.Approximately(minPixels, settings.MinPixels.Value))
                settings.MinPixels.Value = minPixels;
            if (!Mathf.Approximately(shadowDrop, settings.ShadowDrop.Value))
                settings.ShadowDrop.Value = shadowDrop;
            if (!Mathf.Approximately(characterRadius, settings.CharacterRadius.Value))
                settings.CharacterRadius.Value = characterRadius;
            if (!Mathf.Approximately(smallInThird, settings.SmallInThird.Value))
                settings.SmallInThird.Value = smallInThird;
            if (!Mathf.Approximately(smallInFourth, settings.SmallInFourth.Value))
                settings.SmallInFourth.Value = smallInFourth;
            if (!Mathf.Approximately(smallAtMost, settings.SmallAtMost.Value))
                settings.SmallAtMost.Value = smallAtMost;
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

    /// <summary>A modification's own switch. Returns whether to show the rest of its settings.</summary>
    private bool Section(ConfigEntry<bool> entry, Feature feature, string title)
    {
        // As it was: what is laid out must not change within an event.
        bool open = entry.Value;
        Toggle(entry, $"<b>{title}</b>");
        if (feature.Problem != null)
            GUILayout.Label($"Could not run and is off, see the BepInEx log. {settings.KillKey.Value} twice tries again.");
        return open;
    }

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
