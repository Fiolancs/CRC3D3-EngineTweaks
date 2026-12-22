using BepInEx.Configuration;
using UnityEngine;

namespace CRC3D_RenderOptimize;

/// <summary>Settings and live counts. Disabled while closed, so OnGUI costs nothing then.</summary>
internal sealed class ConfigWindow : MonoBehaviour
{
    private const float RefreshInterval = 0.5f;

    private Settings settings;
    private Rect area = new(20, 20, 400, 0);
    private CullingStats stats;
    private float nextRefresh, hideAfter, minPixels, shadowDrop, characterRadius, mirrorDepth;
    private bool freedCursor, cursorWasVisible;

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
        mirrorDepth = settings.MirrorDepth.Value;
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
        area = GUILayout.Window(0x43524333, area, Draw, $"Render Optimize ({settings.WindowKey.Value} closes)");
    }

    private void Draw(int id)
    {
        if (!Mods.On)
        {
            GUILayout.Label($"All modifications are off, this is the stock game. {settings.KillKey.Value} turns them on.");
            Toggle(settings.LogStats, $"Log the frame rate every {settings.LogInterval.Value:0.#} s");
            GUI.DragWindow();
            return;
        }
        if (Section(settings.Decals, Mods.Decals, "Skip the decal prepass"))
        {
            GUILayout.Label($"Now: {(DecalPrepass.Skipping ? "skipped" : "needed")}, {DecalPrepass.LiveCount} decals loaded");
            Toggle(settings.DecalsAlways, "Test: skip it even if there are decals");
        }

        if (Section(settings.Culling, Mods.Culling, "Replace the occlusion culling"))
        {
            if (Mods.Culling.Works && !GpuCulling.Running)
                GUILayout.Label("Now: the game's, no world or main camera");
            Toggle(settings.CullShadows, "Skip shadows that cannot be seen");
            GUILayout.Label($"Hide after {hideAfter:0} unseen frames");
            hideAfter = GUILayout.HorizontalSlider(hideAfter, 1, 60);
            GUILayout.Label($"Hide objects smaller than {minPixels:0.0} pixels");
            minPixels = GUILayout.HorizontalSlider(minPixels, 0, 20);
            GUILayout.Label($"Follow shadows {shadowDrop:0} m below an object");
            shadowDrop = GUILayout.HorizontalSlider(shadowDrop, 5, 100);
            GUILayout.Label($"Room for character animations: {characterRadius:0.0} m");
            characterRadius = GUILayout.HorizontalSlider(characterRadius, 1, 10);
            if (GpuCulling.Running)
            {
                Row("Objects hidden", $"{stats.Hidden} of {stats.InView} in view");
                Row("Draws skipped", $"{stats.HiddenDraws} of {stats.InViewDraws}");
                Row("Shadow casters switched off", stats.ShadowsOff.ToString());
                Row("NPCs hidden", $"{stats.NpcsHidden} of {stats.Npcs}");
            }
        }

        if (Section(settings.Mirrors, Mods.Mirrors, "Change how mirrors are rendered"))
        {
            GUILayout.Label($"Mirrors in mirrors: {mirrorDepth:0} deep, then black");
            mirrorDepth = GUILayout.HorizontalSlider(mirrorDepth, 1, 12);
            bool stencil = settings.StencilMirror.Value;
            Toggle(settings.StencilMirror, "Largest mirror straight into the image (stencil)");
            if (stencil)
            {
                Toggle(settings.MirrorMaskOnly, "Test: only fill it with a colour");
                Toggle(settings.MirrorShowEarly, "Test: switch its objects on before the main culling");
                if (Mods.Mirrors.Works && !StencilMirrors.Active)
                    GUILayout.Label("The stencil mirror is not running, see the BepInEx log");
            }
            Row("GPU time", $"{StencilMirrors.GpuMs:0.00} ms");
        }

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
            if (Mathf.RoundToInt(mirrorDepth) != settings.MirrorDepth.Value)
                settings.MirrorDepth.Value = Mathf.RoundToInt(mirrorDepth);
        }

        GUILayout.Space(8);
        Toggle(settings.LogStats, $"Log these counts every {settings.LogInterval.Value:0.#} s");
        GUI.DragWindow();
    }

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

    private static void Toggle(ConfigEntry<bool> entry, string text)
    {
        bool value = GUILayout.Toggle(entry.Value, " " + text);
        if (value != entry.Value)
            entry.Value = value;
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
