using System;
using System.Collections.Generic;
using CRC.UI;
using CRC3D_RenderOptimize.Common;
using HarmonyLib;
using UnityEngine;

namespace CRC3D_RenderOptimize.Frames;

/// <summary>
/// The game draws at most 60 frames per second and has no setting for that. This lifts the limit, and adds a row for it to the
/// graphics page of the game's settings. The limit in the game's own config file is never changed, so without this plugin
/// it is back. With vertical sync on, the screen sets the pace anyway.
/// </summary>
internal static class FrameRate
{
    private const int Unlimited = -1;

    private static readonly List<ConfigToggleView> rows = []; // one for each settings menu of the game
    private static Feature self;
    private static bool uncapped;
    private static Action<bool> save;

    public static void Configure(Action<bool> saveUncapped) => save = saveUncapped;

    public static void SetUncapped(bool value)
    {
        uncapped = value;
        if (self != null && self.Works)
            Apply();
    }

    public static void Install(Feature owner)
    {
        self = owner;
        owner.Harmony.Patch(AccessTools.PropertySetter(typeof(ApplicationConfigManager.System), nameof(ApplicationConfigManager.System.targetFrameRate)),
            postfix: new HarmonyMethod(typeof(FrameRate), nameof(AfterGameSetsLimit)));
        owner.Harmony.Patch(AccessTools.DeclaredMethod(typeof(ConfigManager), nameof(ConfigManager.TryOpen)),
            prefix: new HarmonyMethod(typeof(FrameRate), nameof(BeforeMenuOpens)));
        Apply();
    }

    public static void Uninstall()
    {
        foreach (ConfigToggleView row in rows)
            if (row != null)
                UnityEngine.Object.Destroy(row.gameObject);
        rows.Clear();
        SetGameLimit();
    }

    private static void Apply()
    {
        if (uncapped)
            Application.targetFrameRate = Unlimited;
        else
            SetGameLimit();
    }

    // While the game starts it has no config yet. It sets its limit itself when it has.
    private static void SetGameLimit()
    {
        if (GameMain.ConfigManager is { } config)
            Application.targetFrameRate = config.system.targetFrameRate;
    }

    private static void AfterGameSetsLimit()
    {
        if (uncapped)
            Application.targetFrameRate = Unlimited;
    }

    // Each time, because the setting can also be changed in our own window. The parameters are the menu's private fields.
    private static void BeforeMenuOpens(ConfigManager __instance, bool ____isUiInitialized, Transform[] ___m_content)
    {
        if (!self.Works || !____isUiInitialized)
            return;
        try
        {
            RowIn(__instance, ___m_content[(int)ConfigManager.Type.graphic]).Initialize("FPS無制限", "ON", "OFF", uncapped, save);
        }
        catch (Exception exception)
        {
            self.Fail(exception.ToString());
        }
    }

    private static ConfigToggleView RowIn(ConfigManager menu, Transform page)
    {
        ConfigToggleView row = rows.Find(row => row != null && row.transform.parent == page);
        if (row != null)
            return row;
        menu.AddToggle(ConfigManager.Type.graphic, "", "", "", uncapped, save);
        row = page.GetChild(page.childCount - 1).GetComponent<ConfigToggleView>();
        rows.Add(row);
        return row;
    }
}
