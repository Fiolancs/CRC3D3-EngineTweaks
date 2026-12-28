using System.IO;
using BepInEx;
using CRC3D3_EngineTweaks.Common;
using UnityEngine.Rendering;

namespace CRC3D3_EngineTweaks;

[BepInPlugin("fiolancs.crc3d3.enginetweaks", "CRC3D3-EngineTweaks", MyPluginInfo.PLUGIN_VERSION)]
[BepInDependency(DebugTools.TracyPlugin, BepInDependency.DependencyFlags.SoftDependency)]
[BepInDependency(DebugTools.RenderDocPlugin, BepInDependency.DependencyFlags.SoftDependency)]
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
}
