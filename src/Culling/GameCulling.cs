using System;
using System.Collections.Generic;
using System.Reflection;
using Bg.OcclusionCulling;
using CRC3D_RenderOptimize.Common;
using HarmonyLib;
using UnityEngine;

namespace CRC3D_RenderOptimize.Culling;

/// <summary>
/// Everything that touches the game's own occlusion culling. While ours runs, the game's native renderer
/// is not started any more, all rooms it had hidden are released, and the two things that depend on its
/// results are served by us: NPC (and mirror plane) visibility, and "culling is ready" callbacks.
/// The game still registers its meshes on load, so that it can take over again at any time.
/// </summary>
internal static class GameCulling
{
    // The game waits 5 seconds before it hides an NPC.
    private const float NpcHideDelay = 0.25f;

    private static FieldInfo worldRoot, groups, activeStates, hideTimers, previousIds, npcDelay;
    private static FieldInfo visibleNpcs, npcTransforms;
    private static OcclusionCullingMgr replaced;
    private static float savedNpcDelay;

    public static bool Active { get; private set; }

    public static void Install(Harmony harmony)
    {
        worldRoot = Field(typeof(OcclusionCullingMgr), "m_originalRoot");
        groups = Field(typeof(OcclusionCullingMgr), "m_groupToOccludee");
        activeStates = Field(typeof(OcclusionCullingMgr), "m_lastActiveStates");
        hideTimers = Field(typeof(OcclusionCullingMgr), "m_hideDelayTimers");
        previousIds = Field(typeof(OcclusionCullingMgr), "m_previousDetectedIDs");
        npcDelay = Field(typeof(OcclusionCullingMgr), "m_npcHideDelay");
        visibleNpcs = Field(typeof(GPUOnlyRenderer), "m_visibleNPCIDs");
        npcTransforms = Field(typeof(GPUOnlyRenderer), "m_npcTransformBuffer");

        Patch(harmony, typeof(GPUOnlyRenderer), "ShouldStartRendering", nameof(StartNative));
        Patch(harmony, typeof(OcclusionCullingMgr), "OnIDsDetected", nameof(RoomsDetected));
        Patch(harmony, typeof(OcclusionCullingMgr), "AddDetectionCallback", nameof(CallbackRequested));
    }

    private static FieldInfo Field(Type type, string name) =>
        AccessTools.Field(type, name) ?? throw new MissingFieldException(type.Name, name);

    private static void Patch(Harmony harmony, Type type, string method, string prefix) =>
        harmony.Patch(AccessTools.DeclaredMethod(type, method) ?? throw new MissingMethodException(type.Name, method),
            prefix: new HarmonyMethod(typeof(GameCulling), prefix));

    public static GameObject WorldRoot(OcclusionCullingMgr manager) =>
        manager != null ? (GameObject)worldRoot.GetValue(manager) : null;

    // ---- Handing over ----

    public static void Replace(OcclusionCullingMgr manager)
    {
        if (Active && ReferenceEquals(replaced, manager))
            return;
        Release();
        replaced = manager;
        Active = true;
        savedNpcDelay = (float)npcDelay.GetValue(manager);
        npcDelay.SetValue(manager, NpcHideDelay);
        ((Dictionary<int, float>)hideTimers.GetValue(manager)).Clear();
        int[] states = (int[])activeStates.GetValue(manager);
        int shown = 0;
        foreach (KeyValuePair<int, List<OccludeeGroup>> pair in (Dictionary<int, List<OccludeeGroup>>)groups.GetValue(manager))
        {
            foreach (OccludeeGroup group in pair.Value)
                if (group != null)
                    group.OnOcclusionVisible();
            if (pair.Key <= 0 || pair.Key >= states.Length)
                continue;
            if (states[pair.Key] == 0)
                shown++;
            states[pair.Key] = 1;
        }
        Feature.Log.LogInfo($"Game culling stopped, ours is in charge ({shown} rooms released)");
    }

    public static void Release()
    {
        if (!Active)
            return;
        Active = false;
        OcclusionCullingMgr manager = replaced;
        replaced = null;
        if (manager == null)
            return;
        npcDelay.SetValue(manager, savedNpcDelay);
        // Every room counts as seen last time, so the game starts the hide timer of those it does not see now.
        HashSet<int> previous = (HashSet<int>)previousIds.GetValue(manager);
        previous.Clear();
        foreach (int id in ((Dictionary<int, List<OccludeeGroup>>)groups.GetValue(manager)).Keys)
            previous.Add(id);
        Feature.Log.LogInfo("Game culling is in charge again");
    }

    private static bool StartNative(ref bool __result)
    {
        if (!Active)
            return true;
        __result = false;
        return false;
    }

    // A result that was still on its way when we took over.
    private static bool RoomsDetected() => !Active;

    // Used to wait for the culling before a fade in. We show everything after a camera jump, so nothing is missing.
    private static bool CallbackRequested(Action onComplete)
    {
        if (!Active)
            return true;
        onComplete();
        return false;
    }

    // ---- NPCs and mirror planes ----

    /// <summary>Adds all used NPC slots: boxes for mirror planes, spheres (extents = radius) for characters.</summary>
    public static void AddNpcs(List<(int Slot, Bounds Bounds, bool IsPlane)> npcs, float characterRadius)
    {
        GPUOnlyRenderer native = GPUOnlyRenderer.Instance;
        if (native == null || npcTransforms.GetValue(native) is not GPUOnlyRenderer.NPCTransformData[] transforms)
            return;
        for (int i = 0; i < native.NPCHighWater; i++)
        {
            if (!native.IsNPCSlotUsed(i))
                continue;
            ref GPUOnlyRenderer.NPCTransformData npc = ref transforms[i];
            bool plane = (npc.flags & 2) != 0;
            Bounds box = new(new Vector3(npc.headX, npc.headY, npc.headZ), Vector3.zero);
            box.Encapsulate(new Vector3(npc.footX, npc.footY, npc.footZ));
            if (plane)
            {
                Vector3 right = new(Math.Abs(npc.planeRightX), Math.Abs(npc.planeRightY), Math.Abs(npc.planeRightZ));
                box.Expand(right * npc.boundsWidth);
            }
            else
            {
                // Animations move arms, legs and hair far from the head and feet the game tracks.
                float radius = Math.Max(characterRadius, box.size.magnitude) + npc.boundsWidth / 2;
                box = new Bounds(box.center, Vector3.one * (2 * radius));
            }
            npcs.Add((i, box, plane));
        }
    }

    /// <summary>For the log, also while the game's culling is in charge.</summary>
    public static string DescribeNpcs()
    {
        GPUOnlyRenderer native = GPUOnlyRenderer.Instance;
        if (native == null)
            return "no characters";
        int used = 0, unseen = 0;
        for (int i = 0; i < native.NPCHighWater; i++)
        {
            if (!native.IsNPCSlotUsed(i))
                continue;
            used++;
            if (!native.IsNPCVisible(i))
                unseen++;
        }
        return $"the game sees {used - unseen} of {used} characters and mirrors";
    }

    /// <summary>Every used slot is visible, except the given ones.</summary>
    public static void SetHiddenNpcs(HashSet<int> hidden)
    {
        GPUOnlyRenderer native = GPUOnlyRenderer.Instance;
        if (native == null)
            return;
        HashSet<int> visible = (HashSet<int>)visibleNpcs.GetValue(native);
        visible.Clear();
        for (int i = 0; i < native.NPCHighWater; i++)
            if (native.IsNPCSlotUsed(i) && !hidden.Contains(i))
                visible.Add(i);
    }
}
