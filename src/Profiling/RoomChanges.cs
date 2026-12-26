using System;
using System.Collections.Generic;
using System.Linq;
using Bg.OcclusionCulling;
using HarmonyLib;

namespace CRC3D_RenderOptimize.Profiling;

/// <summary>Which rooms the game shows and hides, for the log.</summary>
internal static class RoomChanges
{
    private const int MaxNames = 12, MaxChanges = 1000; // changes: nobody takes them while the log is off

    private static readonly List<string> shown = [], hidden = [];

    public static void Install(Harmony harmony)
    {
        foreach (Type type in new[] { typeof(OccludeeGroup_Visible), typeof(OccludeeGroup_Swap) })
        {
            harmony.Patch(AccessTools.DeclaredMethod(type, "OnOcclusionVisible"), postfix: new HarmonyMethod(typeof(RoomChanges), nameof(AfterShow)));
            harmony.Patch(AccessTools.DeclaredMethod(type, "OnOcclusionHidden"), postfix: new HarmonyMethod(typeof(RoomChanges), nameof(AfterHide)));
        }
    }

    private static void AfterShow(OccludeeGroup __instance) => Remember(shown, __instance);

    private static void AfterHide(OccludeeGroup __instance) => Remember(hidden, __instance);

    private static void Remember(List<string> changes, OccludeeGroup room)
    {
        if (changes.Count < MaxChanges)
            changes.Add(room.name);
    }

    /// <summary>Since the last call. Null: none.</summary>
    public static string Take()
    {
        if (shown.Count + hidden.Count == 0)
            return null;
        string text = $"{shown.Count} shown ({Names(shown)}), {hidden.Count} hidden ({Names(hidden)})";
        shown.Clear();
        hidden.Clear();
        return text;
    }

    private static string Names(List<string> names)
    {
        string[] different = [.. names.Distinct()];
        return string.Join(", ", different.Take(MaxNames)) + (different.Length > MaxNames ? $" and {different.Length - MaxNames} more" : "");
    }
}
