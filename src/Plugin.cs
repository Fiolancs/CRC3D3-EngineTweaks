using System.IO;
using BepInEx;
using UnityEngine.Rendering;

namespace CRC3D_RenderOptimize;

[BepInPlugin("github.fiolancs.plugins.crc3d3renderoptimize", "CRC3D3-RenderOptimize", "0.0.47")]
[BepInDependency("github.fiolancs.plugins.crc3d3tracy", BepInDependency.DependencyFlags.SoftDependency)] // for DebugTools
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
        Mods.Configure(settings, Info.Metadata.GUID, Path.GetDirectoryName(Info.Location), Logger);
        Mods.Update();
        // From rendering, when the engine is fully up.
        RenderPipelineManager.beginContextRendering += (_, _) => Hotkey.EnsureExists();
    }

    private void OnDestroy() => Logger.LogInfo("BepInEx manager object destroyed; the plugin keeps running");
}
