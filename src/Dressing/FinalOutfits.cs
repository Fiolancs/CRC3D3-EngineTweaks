using System;
using System.Collections;
using System.Collections.Generic;
using CRC;
using CRC.SNS;
using CRC.Status;
using CRC3D_RenderOptimize.Common;
using HarmonyLib;
using Outfit = (CRC.Status.PresetItem Preset, MaidPreset.ApplyTargetType Covers);

namespace CRC3D_RenderOptimize.Dressing;

/// <summary>
/// When time is skipped, the game dresses the working characters for each time of the day in between, one after another. This only
/// remembers the last outfit of each, and puts them all on together at the end, or before the game takes a photo.
/// </summary>
internal static class FinalOutfits
{
    private static readonly Dictionary<Maid, Outfit> wanted = [];
    // Since the time began to change. What a photo needed is often also the last outfit.
    private static readonly Dictionary<Maid, Outfit> worn = [];

    private static bool timeChanges;
    private static bool remembering; // the game sets up the working characters right now

    public static void Install(Feature owner)
    {
        // First, so that Profiling measures all of it.
        Patch(typeof(WorldManager), "OnLoadTimeOfDay", postfix: nameof(AfterTimeOfDay));
        Patch(typeof(WorkManagementManager), nameof(WorkManagementManager.SetupWorkMaids), postfix: nameof(AfterWorkMaids));
        Patch(typeof(SNSAutoPostManager), "PrepareScreenshot", postfix: nameof(AfterPhoto));
        Patch(typeof(PresetItem), nameof(PresetItem.Apply), prefix: nameof(BeforeApply));

        void Patch(Type type, string name, string prefix = null, string postfix = null) =>
            owner.Harmony.Patch(Require.Method(type, name), Ours(prefix), Ours(postfix));
        static HarmonyMethod Ours(string name) => name == null ? null : new HarmonyMethod(typeof(FinalOutfits), name) { priority = Priority.First };
    }

    /// <summary>In the middle of a time change the game goes on by itself. It no longer dresses those whose work is already over.</summary>
    public static void Uninstall()
    {
        DressWanted();
        worn.Clear(); // from now on nobody notices when the game changes an outfit
    }

    // ---- The patches. The first three methods of the game only create their coroutine, which runs afterwards ----

    private static void AfterTimeOfDay(ref IEnumerator __result) => __result = ChangeTime(__result);

    // The game also sets them up when the day ends, but then nothing of ours comes after it.
    private static void AfterWorkMaids(bool skipMode, ref IEnumerator __result)
    {
        if (timeChanges)
            __result = SetUp(__result, isLast: !skipMode);
    }

    // Others can be in the background, so all need their outfit.
    private static void AfterPhoto(ref IEnumerator __result)
    {
        if (wanted.Count > 0)
            __result = DressFirst(__result);
    }

    private static bool BeforeApply(PresetItem __instance, Maid maid, MaidPreset.ApplyTargetType? applyTargetOverride, ref bool __result)
    {
        if (!remembering)
        {
            if (timeChanges && maid != null)
                worn.Remove(maid);
            return true;
        }
        MaidPreset.ApplyTargetType covers = applyTargetOverride ?? __instance.applyTargetType;
        // Work clothes don't replace a whole look, which has the body too. That goes on now, and the game waits for it.
        if (wanted.TryGetValue(maid, out Outfit before) && covers != before.Covers && covers != MaidPreset.ApplyTargetType.All)
        {
            remembering = false;
            Dress(maid, before);
            remembering = true;
        }
        wanted[maid] = (__instance, covers);
        __result = true;
        return false;
    }

    // ---- The coroutines ----

    private static IEnumerator ChangeTime(IEnumerator game)
    {
        wanted.Clear();
        worn.Clear();
        timeChanges = true;
        try
        {
            while (game.MoveNext())
                yield return game.Current;
        }
        finally
        {
            timeChanges = false;
        }
    }

    private static IEnumerator SetUp(IEnumerator game, bool isLast)
    {
        while (Remember(game))
            yield return game.Current;
        if (isLast)
            yield return DressAll();
    }

    // The outfits come from a script that runs within one step. A photo is a coroutine of its own, so its script isn't in here.
    private static bool Remember(IEnumerator game)
    {
        remembering = true;
        try
        {
            return game.MoveNext();
        }
        finally
        {
            remembering = false;
        }
    }

    private static IEnumerator DressFirst(IEnumerator photo)
    {
        yield return DressAll();
        while (photo.MoveNext())
            yield return photo.Current;
    }

    private static IEnumerator DressAll()
    {
        foreach (Maid maid in DressWanted())
        {
            while (maid.IsBusy)
                yield return null;
        }
    }

    // Returns who changes now.
    private static List<Maid> DressWanted()
    {
        List<Maid> changing = [];
        foreach ((Maid maid, Outfit outfit) in wanted)
        {
            if (worn.TryGetValue(maid, out Outfit now) && now == outfit)
                continue;
            Dress(maid, outfit);
            changing.Add(maid);
        }
        wanted.Clear();
        return changing;
    }

    private static void Dress(Maid maid, Outfit outfit)
    {
        if (outfit.Preset.Apply(maid, applyTargetOverride: outfit.Covers))
            worn[maid] = outfit;
        else
            Feature.Log.LogError($"The outfit {outfit.Preset.uniqueName} could not be put on");
    }
}
