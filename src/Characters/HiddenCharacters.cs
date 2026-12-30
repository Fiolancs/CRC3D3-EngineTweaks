using System;
using System.Collections.Generic;
using CRC3D3_EngineTweaks.Common;
using HarmonyLib;
using kk.ik;
using UnityEngine;
using UnityEngine.Rendering;

namespace CRC3D3_EngineTweaks.Characters;

/// <summary>
/// The game does not draw the characters that it hides, but still poses all of them. This skips looking at a target, breast physics,
/// IK and twist bones. The animation goes on, and one that comes back is posed in the same frame. Linked characters are not checked: only the player and
/// cutscenes link two of them, and then they are so close that the game shows or hides both.
/// </summary>
internal static class HiddenCharacters
{
    private static readonly AccessTools.FieldRef<FullBodyIKMgr, List<AIKCtrl>> controllers = AccessTools.FieldRefAccess<FullBodyIKMgr, List<AIKCtrl>>("m_cachedIKCtrlList");
    private static readonly AccessTools.FieldRef<FullBodyIKMgr, List<AIKCtrl>> reservedDetaches = AccessTools.FieldRefAccess<FullBodyIKMgr, List<AIKCtrl>>("ReservedDetachList");
    private static readonly AccessTools.FieldRef<NPCOcclusionTargetRunner> visibilityCheck = AccessTools.StaticFieldRefAccess<NPCOcclusionTargetRunner>(AccessTools.DeclaredField(typeof(NPCOcclusionTargetRunner), "s_instance"));

    private static readonly AccessTools.FieldRef<DynamicMuneBone, Maid> characterOf = AccessTools.FieldRefAccess<DynamicMuneBone, Maid>("Maid");
    private static readonly AccessTools.FieldRef<DynamicMuneBone, MuneYureFade> fadeOf = AccessTools.FieldRefAccess<DynamicMuneBone, MuneYureFade>("yureFade");

    private static readonly AccessTools.FieldRef<TBody, Vector3> lookHeadAngle = AccessTools.FieldRefAccess<TBody, Vector3>("HeadEulerAngle");
    private static readonly AccessTools.FieldRef<TBody, Vector3> lookHeadSpeed = AccessTools.FieldRefAccess<TBody, Vector3>("HeadEulerAngleG");
    private static readonly AccessTools.FieldRef<TBody, Vector3> lookEyeAngle = AccessTools.FieldRefAccess<TBody, Vector3>("EyeEulerAngle");

    private static readonly HashSet<TBody> paused = []; // skipped the last time, so their blends stand still
    private static readonly List<TBody> skipped = []; // in this frame

    private static Feature self;
    private static int checkedFrame = -1; // the last one in which the game decided who is visible
    private static TBody skipping; // the body that the game updates now, if it is skipped

    // Sums since the last Reset.
    private static int frames, all, hidden, skips, unposed;

    public static void Install(Feature owner)
    {
        self = owner;
        owner.Harmony.Patch(AccessTools.DeclaredMethod(typeof(NPCOcclusionTargetRunner), "LateUpdate"), postfix: new HarmonyMethod(typeof(HiddenCharacters), nameof(AfterVisibilityCheck)));
        owner.Harmony.Patch(AccessTools.DeclaredMethod(typeof(TBody), nameof(TBody.MoveHeadAndEye)), prefix: new HarmonyMethod(typeof(HiddenCharacters), nameof(BeforeLook)));
        owner.Harmony.Patch(AccessTools.DeclaredMethod(typeof(FullBodyIKMgr), nameof(FullBodyIKMgr.IKUpdate)), prefix: new HarmonyMethod(typeof(HiddenCharacters), nameof(BeforeIK)));
        owner.Harmony.Patch(AccessTools.DeclaredMethod(typeof(TBody), nameof(TBody.DoAutoTwist)), prefix: new HarmonyMethod(typeof(HiddenCharacters), nameof(BeforeTwist)));
        owner.Harmony.Patch(AccessTools.DeclaredMethod(typeof(DynamicMuneBone), nameof(DynamicMuneBone.EditApply)), prefix: new HarmonyMethod(typeof(HiddenCharacters), nameof(BeforeBreastReset)));
        owner.Harmony.Patch(AccessTools.DeclaredMethod(typeof(DynamicMuneBone), nameof(DynamicMuneBone.DynamicUpdate)), prefix: new HarmonyMethod(typeof(HiddenCharacters), nameof(BeforeBreastPhysics)));
        RenderPipelineManager.beginContextRendering += CountUnposed;
    }

    public static void Uninstall()
    {
        RenderPipelineManager.beginContextRendering -= CountUnposed;
        paused.Clear();
        skipped.Clear();
        skipping = null;
        checkedFrame = -1;
    }

    // ---- The patches ----

    private static void AfterVisibilityCheck(NPCOcclusionTargetRunner __instance)
    {
        // The game can replace it. The old one does nothing then.
        if (!self.Works || __instance != visibilityCheck())
            return;
        paused.RemoveWhere(body => body == null);
        skipped.Clear();
        checkedFrame = Time.frameCount;
        frames++;
    }

    // Runs in Update, before this frame's visibility is known, so this goes by the last frame. Resume makes up for it.
    private static bool BeforeBreastReset(DynamicMuneBone __instance) => !self.Works || !paused.Contains(characterOf(__instance).body0);

    // The first of the skipped steps in TBody.LateUpdate, so it decides for all of them.
    private static bool BeforeLook(TBody __instance)
    {
        skipping = null;
        if (!self.Works)
            return true;
        try
        {
            bool isHidden = IsHidden(__instance);
            all++;
            if (isHidden)
                hidden++;
            if (!isHidden || !IsChecked)
            {
                if (paused.Remove(__instance))
                    Resume(__instance);
                return true;
            }
        }
        catch (Exception exception)
        {
            self.Fail(exception.ToString());
            return true;
        }
        skipping = __instance;
        skipped.Add(__instance);
        paused.Add(__instance);
        skips++;
        return false;
    }

    private static bool BeforeBreastPhysics(DynamicMuneBone __instance) => !IsSkipping(characterOf(__instance).body0);

    // A body that waited for another one gets here a second time, while the game updates the other one.
    private static bool BeforeIK(FullBodyIKMgr __instance)
    {
        if (!IsSkipping(__instance.body))
            return true;
        // The IK clears this first. Left from an earlier frame, the game would also leave out what comes after the IK.
        __instance.isUpdateLate = false;
        return false;
    }

    // Twist bones only follow from the pose, they remember nothing.
    private static bool BeforeTwist(TBody __instance) => !IsSkipping(__instance);

    // Should never happen: shown after it was skipped, so drawn without IK for one frame.
    private static void CountUnposed(ScriptableRenderContext context, List<Camera> cameras) =>
        unposed += skipped.RemoveAll(body => body != null && !IsHidden(body));

    // ---- What they need ----

    // Unity does not say whether the check or a body comes first. A body before it may still be shown in this frame.
    private static bool IsChecked => checkedFrame == Time.frameCount;

    private static bool IsSkipping(TBody body) => self.Works && ReferenceEquals(body, skipping);

    // Not Maid.RenderGate, which adds one if there is none.
    private static bool IsHidden(TBody body) => body.TryGetComponent(out CharacterRenderGate gate) && gate.IsHiddenApplied;

    private static void Resume(TBody body)
    {
        if (body.fullBodyIK != null)
            FinishBlends(body.fullBodyIK);
        if (body.dbMuneL != null)
            ResumeBreast(body.dbMuneL);
        if (body.dbMuneR != null)
            ResumeBreast(body.dbMuneR);
        // Out of date by now. The game goes on from straight ahead, if it follows anything at all.
        lookHeadAngle(body) = lookHeadSpeed(body) = lookEyeAngle(body) = Vector3.zero;
        body.boHeadToCamInMode = false;
    }

    private static void ResumeBreast(DynamicMuneBone breast)
    {
        // Would have ended while it was hidden. Without a time it is there at once.
        MuneYureFade fade = fadeOf(breast);
        if (fade.IsBlending)
            breast.RequestYure(fade.TargetOn);
        // The physics add to this pose. It depends on what may have changed since: how the body lies, and its clothes.
        breast.EditApply();
    }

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

    public static string Describe()
    {
        float perFrame = 1f / Math.Max(1, frames);
        return $"{hidden * perFrame:0.0} of {all * perFrame:0.0} hidden, skipped {skips * perFrame:0.0}, shown without a pose {unposed}";
    }

    public static void Reset() => frames = all = hidden = skips = unposed = 0;
}
