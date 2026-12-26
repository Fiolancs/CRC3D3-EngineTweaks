using CRC3D_RenderOptimize.Common;
using HarmonyLib;
using UnityEngine;

namespace CRC3D_RenderOptimize.Frames;

/// <summary>
/// The game draws at most 60 frames per second and has no setting for that. This lifts the limit. The one in the game's
/// config is never changed. With vertical sync on Unity ignores the limit, so that needs no check here.
/// </summary>
internal static class FrameRate
{
    private const int Unlimited = -1;

    public static void Install(Feature owner)
    {
        owner.Harmony.Patch(AccessTools.PropertySetter(typeof(ApplicationConfigManager.System), nameof(ApplicationConfigManager.System.targetFrameRate)),
            postfix: new HarmonyMethod(typeof(FrameRate), nameof(LiftLimit)));
        LiftLimit();
    }

    // While the game starts it has no config yet. It sets its limit itself when it has.
    public static void Uninstall()
    {
        if (GameMain.ConfigManager is { } config)
            Application.targetFrameRate = config.system.targetFrameRate;
    }

    private static void LiftLimit() => Application.targetFrameRate = Unlimited;
}
