using System;
using System.Diagnostics;
using System.Threading.Tasks;
using CRC3D_RenderOptimize.Common;
using HarmonyLib;
using UnityEngine;

namespace CRC3D_RenderOptimize.Dressing;

/// <summary>
/// The game changes clothes one item per frame, however small the item is. This goes on with the next one in the same frame, until
/// all characters together have used a short time. A large item still has its frame for itself.
/// </summary>
internal static class GroupedItems
{
    private static readonly long budget = Stopwatch.Frequency / 500; // 2 ms

    private static readonly AccessTools.FieldRef<Maid, Task> loadingFiles = AccessTools.FieldRefAccess<Maid, Task>("m_preLoadModelTask");
    private static readonly AccessTools.FieldRef<Maid, int> phase = AccessTools.FieldRefAccess<Maid, int>("AllProcProp2Fase");

    private static Action<Maid, bool, bool> doStep;
    private static bool goingOn; // the steps now are ours
    private static int frame = -1;
    private static long used; // in this frame, by all characters

    public static void Install(Feature owner)
    {
        System.Reflection.MethodInfo step = Require.Method(typeof(Maid), "AllProcPropSeq");
        doStep = AccessTools.MethodDelegate<Action<Maid, bool, bool>>(step);
        owner.Harmony.Patch(step, prefix: new HarmonyMethod(typeof(GroupedItems), nameof(BeforeStep)), postfix: new HarmonyMethod(typeof(GroupedItems), nameof(AfterStep)));
    }

    // ---- The patches ----

    private static void BeforeStep(out long __state) => __state = Stopwatch.GetTimestamp();

    private static void AfterStep(Maid __instance, bool synchronous, long __state)
    {
        // Synchronous: the game itself does all steps at once.
        if (goingOn || synchronous)
            return;
        if (frame != Time.frameCount)
        {
            frame = Time.frameCount;
            used = 0;
        }
        long start = __state - used;
        goingOn = true;
        try
        {
            while (Stopwatch.GetTimestamp() - start < budget && HasNext(__instance))
                doStep(__instance, true, false);
        }
        finally
        {
            goingOn = false;
            used = Stopwatch.GetTimestamp() - start;
        }
    }

    // Not while files load: a step only looks whether they are there.
    private static bool HasNext(Maid character) => character.boAllProcPropBUSY
        && loadingFiles(character) is not { IsCompleted: false }
        && !(character.IsPrefabPresetMode && phase(character) == 1);
}
