using System;
using System.Collections.Generic;
using CRC3D_RenderOptimize.Common;
using HarmonyLib;
using kk.ik;
using UnityEngine;
using UnityEngine.Rendering;

namespace CRC3D_RenderOptimize.Bodies;

/// <summary>
/// The game does not draw the bodies that it hides, but still poses all of them. This skips their IK and twist bones. The
/// animation goes on, and one that comes back is posed in the same frame. Linked bodies are not checked: only the player and
/// cutscenes link two of them, and then they are so close that the game shows or hides both.
/// </summary>
internal static class HiddenBodies
{
    private static readonly AccessTools.FieldRef<FullBodyIKMgr, List<AIKCtrl>> controllers = AccessTools.FieldRefAccess<FullBodyIKMgr, List<AIKCtrl>>("m_cachedIKCtrlList");
    private static readonly AccessTools.FieldRef<FullBodyIKMgr, List<AIKCtrl>> reservedDetaches = AccessTools.FieldRefAccess<FullBodyIKMgr, List<AIKCtrl>>("ReservedDetachList");
    private static readonly AccessTools.FieldRef<NPCOcclusionTargetRunner> visibilityCheck = AccessTools.StaticFieldRefAccess<NPCOcclusionTargetRunner>(AccessTools.DeclaredField(typeof(NPCOcclusionTargetRunner), "s_instance"));

    private static readonly HashSet<FullBodyIKMgr> paused = []; // skipped the last time, so their blends stand still
    private static readonly List<TBody> skipped = []; // in this frame

    private static Feature self;
    private static int checkedFrame = -1; // the last one in which the game decided who is visible
    private static TBody untwisted; // its IK was just skipped, its twist bones come next

    // Sums since the last Reset.
    private static int frames, all, hidden, skips, unposed;

    public static void Install(Feature owner)
    {
        self = owner;
        owner.Harmony.Patch(AccessTools.DeclaredMethod(typeof(NPCOcclusionTargetRunner), "LateUpdate"), postfix: new HarmonyMethod(typeof(HiddenBodies), nameof(AfterVisibilityCheck)));
        owner.Harmony.Patch(AccessTools.DeclaredMethod(typeof(FullBodyIKMgr), nameof(FullBodyIKMgr.IKUpdate)), prefix: new HarmonyMethod(typeof(HiddenBodies), nameof(BeforeIK)));
        owner.Harmony.Patch(AccessTools.DeclaredMethod(typeof(TBody), nameof(TBody.DoAutoTwist)), prefix: new HarmonyMethod(typeof(HiddenBodies), nameof(BeforeTwist)));
        RenderPipelineManager.beginContextRendering += CountUnposed;
    }

    public static void Uninstall()
    {
        RenderPipelineManager.beginContextRendering -= CountUnposed;
        paused.Clear();
        skipped.Clear();
        untwisted = null;
        checkedFrame = -1;
    }

    // ---- The patches ----

    private static void AfterVisibilityCheck(NPCOcclusionTargetRunner __instance)
    {
        // The game can replace it. The old one does nothing then.
        if (!self.Works || __instance != visibilityCheck())
            return;
        paused.RemoveWhere(ik => ik == null);
        skipped.Clear();
        checkedFrame = Time.frameCount;
        frames++;
    }

    private static bool BeforeIK(FullBodyIKMgr __instance)
    {
        untwisted = null;
        // A body that waited for another one gets here a second time in the same frame. It was not skipped the first time.
        if (!self.Works || __instance.body.isLateUpdateEnd)
            return true;
        try
        {
            if (!CanSkip(__instance.body))
            {
                if (paused.Remove(__instance))
                    FinishBlends(__instance);
                return true;
            }
        }
        catch (Exception exception)
        {
            self.Fail(exception.ToString());
            return true;
        }
        // The IK clears this first. Left from an earlier frame, the game would also leave out what comes after the IK.
        __instance.isUpdateLate = false;
        untwisted = __instance.body;
        skipped.Add(untwisted);
        paused.Add(__instance);
        skips++;
        return false;
    }

    // The game calls this right after the IK. Twist bones only follow from the pose, they remember nothing.
    private static bool BeforeTwist(TBody __instance)
    {
        bool skip = untwisted is not null && untwisted == __instance;
        untwisted = null;
        return !skip;
    }

    // Should never happen: shown after it was skipped, so drawn without IK for one frame.
    private static void CountUnposed(ScriptableRenderContext context, List<Camera> cameras) =>
        unposed += skipped.RemoveAll(body => body != null && !IsHidden(body));

    // ---- What they need ----

    private static bool CanSkip(TBody body)
    {
        all++;
        if (!IsHidden(body))
            return false;
        hidden++;
        // Unity does not say whether the check or a body comes first. A body before it may still be shown in this frame.
        return checkedFrame == Time.frameCount;
    }

    // Not Maid.RenderGate, which adds one if there is none.
    private static bool IsHidden(TBody body) => body.TryGetComponent(out CharacterRenderGate gate) && gate.IsHiddenApplied;

    // They would have ended while it was hidden. Otherwise its hands would move into place in front of the player.
    private static void FinishBlends(FullBodyIKMgr ik)
    {
        List<AIKCtrl> reserved = reservedDetaches(ik); // these would only start to blend away now
        // Not FullBodyIKMgr.ForceBlendTime, which also changes the time of blends that start later.
        foreach (AIKCtrl controller in controllers(ik))
            if (controller.IsDetachBlending || reserved.Contains(controller))
                controller.Detach();
            else
                controller.ForceBlendTime(0f);
        reserved.Clear();
    }

    // ---- The log ----

    public static string DescribeAndReset()
    {
        float perFrame = 1f / Math.Max(1, frames);
        string text = $"{hidden * perFrame:0.0} of {all * perFrame:0.0} hidden, skipped {skips * perFrame:0.0}, shown without a pose {unposed}";
        Reset();
        return text;
    }

    public static void Reset() => frames = all = hidden = skips = unposed = 0;
}
