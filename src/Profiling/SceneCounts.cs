using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Bg.OcclusionCulling;
using CRC3D_RenderOptimize.Common;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.VFX;
using VLB;

namespace CRC3D_RenderOptimize.Profiling;

/// <summary>
/// What is in the scene and how much of it the game hides itself: characters, rooms, the aquarium, effects, lights and
/// everything that is drawn. Goes through all objects, which takes long, so the frame with it must not be measured.
///
/// "Seen" is Unity's own isVisible: by any camera, or by a light that casts shadows.
/// </summary>
internal static class SceneCounts
{
    private const int MaxNames = 12, MaxShaders = 15, MaxChanges = 1000; // changes: nobody takes them while the log is off

    private static readonly Func<OcclusionCullingMgr, int[]> roomStates = Field<OcclusionCullingMgr, int[]>("m_lastActiveStates");
    private static readonly Func<OcclusionCullingMgr, Dictionary<int, float>> roomTimers = Field<OcclusionCullingMgr, Dictionary<int, float>>("m_hideDelayTimers");
    private static readonly Func<OcclusionCullingMgr, HashSet<int>> roomsWithCamera = Field<OcclusionCullingMgr, HashSet<int>>("m_cameraInsideForceVisibleIDs");
    private static readonly Func<OcclusionCullingMgr, GPUOnlyRenderer> roomRenderer = Field<OcclusionCullingMgr, GPUOnlyRenderer>("m_grender");

    private static readonly List<string> shown = [], hidden = [];
    private static readonly List<Material> materials = [];

    // ---- Rooms that the game shows or hides, at any time ----

    public static void Install(Harmony harmony)
    {
        foreach (Type type in new[] { typeof(OccludeeGroup_Visible), typeof(OccludeeGroup_Swap) })
        {
            harmony.Patch(AccessTools.DeclaredMethod(type, "OnOcclusionVisible"), postfix: new HarmonyMethod(typeof(SceneCounts), nameof(AfterShow)));
            harmony.Patch(AccessTools.DeclaredMethod(type, "OnOcclusionHidden"), postfix: new HarmonyMethod(typeof(SceneCounts), nameof(AfterHide)));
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
    public static string TakeRoomChanges()
    {
        if (shown.Count + hidden.Count == 0)
            return null;
        string text = $"rooms: {shown.Count} shown ({Names(shown)}), {hidden.Count} hidden ({Names(hidden)})";
        shown.Clear();
        hidden.Clear();
        return text;
    }

    // ---- Everything, now ----

    public static List<string> Take()
    {
        Stopwatch time = Stopwatch.StartNew();
        MonoBehaviour[] scripts = UnityEngine.Object.FindObjectsByType<MonoBehaviour>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
        ScriptTimes.Find(scripts);
        List<string> lines =
        [
            Characters(),
            People(scripts),
            Rooms(),
            RoomCheck(),
            HiddenBackground(),
            Aquarium(scripts),
            .. Effects(scripts),
            Lights(scripts),
            .. Renderers(),
            Movement(scripts),
        ];
        lines.RemoveAll(line => line == null);
        lines.Add($"counting took {time.Elapsed.TotalMilliseconds:0} ms, not part of the times");
        return lines;
    }

    private static string Characters()
    {
        IReadOnlyList<CharacterRenderGate> all = CharacterRenderGate.Active;
        CharacterRenderGate[] drawn = [.. all.Where(gate => !gate.IsHidden)];
        return $"characters (CharacterRenderGate.Active): {all.Count}, {drawn.Length} not hidden, of these {drawn.Count(gate => gate.IsShadowStopped)} without shadow"
            + $" | hidden for {Reasons(all.Select(gate => gate.HiddenReasons))} | renderers {all.Sum(gate => gate.RendererCount)}, not hidden {drawn.Sum(gate => gate.RendererCount)}"
            + $" | with a full body (TBody) {all.Count(Has<TBody>)}, background people (NpcController) {all.Count(Has<NpcController>)}, not hidden {drawn.Count(Has<NpcController>)}";
    }

    // The gate is not always on the same object as the script.
    private static bool Has<T>(CharacterRenderGate gate) where T : Component => gate.GetComponentInParent<T>() != null || gate.GetComponentInChildren<T>() != null;

    private static string People(MonoBehaviour[] scripts)
    {
        int existing = UnityEngine.Object.FindObjectsByType<NpcController>(FindObjectsInactive.Include, FindObjectsSortMode.None).Length;
        NPCOcclusionTarget[] targets = [.. scripts.OfType<NPCOcclusionTarget>()];
        return $"background people (NpcController): {scripts.OfType<NpcController>().Count()} active of {existing} | walking a route (MobRouteFollower) {CountEnabled<MobRouteFollower>(scripts)}"
            + $" | checked for walls (NPCOcclusionTarget): {targets.Length}, in the check {targets.Count(target => target.IsRegistered)}, found visible {targets.Count(target => target.IsRegistered && target.IsVisible)}";
    }

    private static string Rooms()
    {
        OcclusionCullingMgr manager = OcclusionCullingMgr.Instance;
        OccludeeGroup[] rooms = UnityEngine.Object.FindObjectsByType<OccludeeGroup>(FindObjectsInactive.Include, FindObjectsSortMode.None);
        if (manager == null)
            return $"rooms (OccludeeGroup): {rooms.Length}, no OcclusionCullingMgr";
        int[] states = roomStates(manager);
        // Not whether the script is on: the game turns it off once it has read the room.
        ILookup<int, string> byState = rooms.Where(room => room.gameObject.activeInHierarchy && room.m_groupId < states.Length).ToLookup(room => states[room.m_groupId], room => room.name);
        string[] visible = [.. byState[1]];
        return $"rooms (OccludeeGroup): {rooms.Length}, in the check {manager.TotalOccludeeGroupCount} | active and shown {visible.Length}, hidden {byState[0].Count()}, never checked {byState[-1].Count()}"
            + $", about to be hidden {roomTimers(manager).Count}, with a camera inside {roomsWithCamera(manager).Count} | shown: {Names(visible)}";
    }

    // The game's own renderer for it has another Direct3D device, so its time is in none of our GPU times.
    private static string RoomCheck()
    {
        OcclusionCullingMgr manager = OcclusionCullingMgr.Instance;
        GPUOnlyRenderer renderer = manager != null ? roomRenderer(manager) : null;
        if (renderer == null)
            return null;
        // The game never switches this on. A new map has a new renderer.
        if (!renderer.GetPerformanceTimingEnabled())
        {
            renderer.SetPerformanceTimingEnabled(true);
            return "room check (OcclusionCullingNativeRenderer): its times start now";
        }
        string text = "room check (OcclusionCullingNativeRenderer):";
        if (renderer.GetFrameTiming(out float last, out float average, out float period, out _))
            text += $" {average:0.00} ms each, last {last:0.00} ms, one every {period:0} ms";
        if (renderer.GetCullingStats(out uint drawn, out uint total))
            text += $" | {drawn} of {total} meshes in view";
        return $"{text} | people in it {renderer.NPCActiveCount}, at most {renderer.NPCPeakActiveCount} so far, room for {renderer.NPCMaxCount}";
    }

    private static string HiddenBackground()
    {
        BgRenderGate[] gates = UnityEngine.Object.FindObjectsByType<BgRenderGate>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
        DistanceCullingManager distance = DistanceCullingManager.Instance;
        return $"hidden background (BgRenderGate): {gates.Count(gate => gate.IsHidden)} of {gates.Length} groups, for {Reasons(gates.Select(gate => gate.HiddenReasons))}"
            + $" | renderers {gates.Where(gate => gate.IsHidden).Sum(gate => gate.RendererCount)} of {gates.Sum(gate => gate.RendererCount)}, those in two groups twice"
            + $" | distances measured (DistanceCullingManager): {(distance != null ? distance.registeredCount : 0)}";
    }

    private static string Aquarium(MonoBehaviour[] scripts)
    {
        List<string> zones = [];
        foreach (BGGroupDistanceDriver driver in BGGroupDistanceDriver.ActiveDrivers)
            for (int i = 0; i < driver.ZoneCount; i++)
                if (driver.TryGetZoneDebugInfo(i, out BGGroupDistanceDriver.ZoneDebugInfo zone))
                    zones.Add($"{zone.zoneName} {(zone.activated ? "on" : "off")}{(zone.gateHidden ? $", hidden for {zone.gateReasons}" : "")}, {Metres(zone.cameraDistance)}{(zone.activated ? "" : $", {zone.reason}")}");
        BoidsBox[] boxes = [.. scripts.OfType<BoidsBox>().Where(box => box.isActiveAndEnabled)];
        BoidsBox[] hiddenBoxes = [.. boxes.Where(box => box.isHiddenByParentGate)];
        string off = string.Join(", ", BGGroupDistanceDriver.ActiveDrivers.Select(driver => driver.ForcedOffReason).Where(reason => !string.IsNullOrEmpty(reason)).Distinct());
        return $"aquarium: {(zones.Count > 0 ? string.Join("; ", zones) : "no zones")}{(off.Length > 0 ? $" | all off: {off}" : "")}"
            + $" | swarms (BoidsBox) {boxes.Length} with {boxes.Sum(box => box.activeBoidCount)} fish, hidden {hiddenBoxes.Length} with {hiddenBoxes.Sum(box => box.activeBoidCount)}, drawn instanced {boxes.Count(box => box.useInstancedRendering)}"
            + $" | single fish (Boid) {CountEnabled<Boid>(scripts)}, other swarms (BoidManager) {CountEnabled<BoidManager>(scripts)}";
    }

    private static string Metres(float distance) => distance < 10000 ? $"{distance:0} m" : "distance unknown";

    private static IEnumerable<string> Effects(MonoBehaviour[] scripts)
    {
        ParticleSystem[] particles = UnityEngine.Object.FindObjectsByType<ParticleSystem>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
        (ParticleSystem System, ParticleSystemRenderer Renderer)[] drawn = [.. particles.Select(system => (system, system.GetComponent<ParticleSystemRenderer>()))
            .Where(pair => pair.Item2 != null && IsSeen(pair.Item2))];
        yield return $"particles: {particles.Length} systems, playing {particles.Count(system => system.isPlaying)}, paused {particles.Count(system => system.isPaused)}, with {particles.Sum(system => system.particleCount)} particles"
            + $" | seen {drawn.Length} with {drawn.Sum(pair => pair.System.particleCount)} | most: {string.Join(", ", drawn.OrderByDescending(pair => pair.System.particleCount).Take(5).Select(pair => $"{pair.System.name} {pair.System.particleCount}"))}";

        VisualEffect[] graphs = UnityEngine.Object.FindObjectsByType<VisualEffect>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
        yield return $"other effects: effect graphs (VisualEffect) {graphs.Length}, not culled {graphs.Count(graph => !graph.culled)} with {graphs.Where(graph => !graph.culled).Sum(graph => graph.aliveParticleCount)} particles"
            + $" | light beams (VLB) {CountEnabled<VolumetricLightBeamAbstractBase>(scripts)} | decals {CountEnabled<DecalProjector>(scripts)} | post-processing volumes {CountEnabled<Volume>(scripts)}";
    }

    private static string Lights(MonoBehaviour[] scripts)
    {
        Light[] lights = [.. UnityEngine.Object.FindObjectsByType<Light>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).Where(light => light.enabled && light.intensity > 0)];
        ReflectionProbe[] probes = UnityEngine.Object.FindObjectsByType<ReflectionProbe>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
        string types = string.Join(", ", lights.GroupBy(light => light.type).Select(group => $"{group.Key} {group.Count()} ({group.Count(light => light.shadows != LightShadows.None)} with shadows)"));
        return $"lights: {lights.Length}: {types} | reflection probes {probes.Length}, not baked {probes.Count(probe => probe.mode != ReflectionProbeMode.Baked)}"
            + $" | rooms with character lighting (CharacterLightingVolume) {CharacterLightingVolumeManager.volumes.Count}, characters lit by them (CharacterLightingReceiver) {CountEnabled<CharacterLightingReceiver>(scripts)}";
    }

    private static IEnumerable<string> Renderers()
    {
        Renderer[] all = [.. UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).Where(renderer => renderer.enabled)];
        Renderer[] seen = [.. all.Where(IsSeen)];
        yield return $"renderers: {all.Length}, hidden by the game or a mod {all.Count(renderer => renderer.forceRenderingOff)}, seen {seen.Length}, of these with shadow {seen.Count(renderer => renderer.shadowCastingMode != ShadowCastingMode.Off)}, statically batched {seen.Count(renderer => renderer.isPartOfStaticBatch)}"
            + $" | seen by type: {Ranking(seen.Select(renderer => renderer.GetType().Name), 8)}";

        List<string> shaders = [];
        Dictionary<string, (int Seen, int All)> water = [];
        foreach (Renderer renderer in all)
        {
            bool isSeen = IsSeen(renderer);
            renderer.GetSharedMaterials(materials);
            foreach (Material material in materials)
            {
                if (material == null || material.shader == null)
                    continue;
                if (isSeen)
                    shaders.Add(material.shader.name);
                if (!Contains(material.shader.name, "water") && !Contains(material.name, "water"))
                    continue;
                water.TryGetValue(material.name, out (int Seen, int All) counts);
                water[material.name] = (counts.Seen + (isSeen ? 1 : 0), counts.All + 1);
            }
        }
        yield return $"materials seen by shader: {Ranking(shaders, MaxShaders)}";
        yield return $"water, by the name of the material or shader: {water.Values.Sum(counts => counts.All)}, seen {water.Values.Sum(counts => counts.Seen)}"
            + $" | {string.Join(", ", water.OrderByDescending(pair => pair.Value.Seen).Take(MaxNames).Select(pair => $"{pair.Key} {pair.Value.Seen} of {pair.Value.All}"))}";
    }

    private static string Movement(MonoBehaviour[] scripts)
    {
        Animator[] animators = [.. UnityEngine.Object.FindObjectsByType<Animator>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).Where(animator => animator.enabled)];
        Rigidbody[] bodies = UnityEngine.Object.FindObjectsByType<Rigidbody>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
        Camera[] cameras = Camera.allCameras;
        return $"movement: animators {animators.Length}, also when not seen {animators.Count(animator => animator.cullingMode == AnimatorCullingMode.AlwaysAnimate)} | rigid bodies {bodies.Length}, awake {bodies.Count(body => !body.isKinematic && !body.IsSleeping())}"
            + $" | colliders {UnityEngine.Object.FindObjectsByType<Collider>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).Length} | scripts {scripts.Length} | cameras {cameras.Length}: {Names(cameras.Select(camera => camera.name))}";
    }

    // ---- Helpers ----

    private static bool IsSeen(Renderer renderer) => renderer.enabled && !renderer.forceRenderingOff && renderer.isVisible;

    private static bool Contains(string text, string part) => text.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0;

    private static int CountEnabled<T>(MonoBehaviour[] scripts) where T : MonoBehaviour => scripts.Count(script => script is T && script.isActiveAndEnabled);

    // One object can have several.
    private static string Reasons<T>(IEnumerable<T> all) where T : struct, Enum
    {
        T[] values = [.. all];
        return string.Join(", ", ((T[])Enum.GetValues(typeof(T))).Where(reason => Convert.ToInt32(reason) != 0).Select(reason => $"{reason} {values.Count(value => value.HasFlag(reason))}"));
    }

    private static string Ranking(IEnumerable<string> names, int most) =>
        string.Join(", ", names.GroupBy(name => name).OrderByDescending(group => group.Count()).Take(most).Select(group => $"{group.Key} {group.Count()}"));

    private static string Names(IEnumerable<string> names)
    {
        string[] different = [.. names.Distinct()];
        return string.Join(", ", different.Take(MaxNames)) + (different.Length > MaxNames ? $" and {different.Length - MaxNames} more" : "");
    }

    private static Func<TOwner, TValue> Field<TOwner, TValue>(string name) where TOwner : class
    {
        AccessTools.FieldRef<TOwner, TValue> field = AccessTools.FieldRefAccess<TOwner, TValue>(name);
        return owner => field(owner);
    }
}
