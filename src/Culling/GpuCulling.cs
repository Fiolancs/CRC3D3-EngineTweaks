using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using CRC3D_RenderOptimize.Common;
using CrcMove;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace CRC3D_RenderOptimize.Culling;

internal struct CullingStats
{
    public int Objects, Moving, InView, InViewDraws, Hidden, HiddenDraws, ShadowsOff, SmallShadowsOff, Npcs, NpcsHidden, NpcsForShadow, MirrorPlanes, MirrorPlanesHidden;
}

/// <summary>
/// Replaces the game's occlusion culling. Every frame, the bounding box of every background object is compared with
/// what the main camera just rendered (see DepthTests). Two frames later an object is in one of three states:
///
///  - Visible: untouched. Unity still does its own frustum culling.
///  - ShadowOnly: the object is hidden, but what its shadow can fall on is not.
///  - Off: neither can be seen.
///
/// The test only speaks for the main camera. Before any other camera renders, whatever is in its view is shown again.
/// Mirrors in the image have tests of their own, see ViewCulling.cs.
/// </summary>
internal static unsafe partial class GpuCulling
{
    private const int StillPerFrame = 400, HiddenPerFrame = 200, MovingPerFrame = 600; // bounds read per frame, about 1 us each
    private const int StillAfter = 60; // reads without movement
    private const int MaxHidesPerFrame = 2000;
    // Since the last result. The zone around the screen that the shader watches is about 8 degrees wide.
    private const float TurnDistance = 0.3f, TurnAngle = 4f;
    private const int MaxResultAge = 8; // frames
    private const int LightTimeout = 10; // frames
    private const float MinParticleSize = 0.5f;
    private const float StillDistance = 0.01f, StillTurn = 0.1f; // a camera that moved less since the test stands still
    private const int MinFlickers = 3, MaxFlickerLines = 8;

    private const float UpstairsHeight = 2.5f; // metres above the camera, as in the game's FloorShadowCamera
    private const byte Visible = 0, ShadowOnly = 1, Off = 2;
    private const byte Casts = 1, Alive = 2;
    private const int OnScreen = DepthTests.OnScreen, Occluded = DepthTests.Occluded, NearScreen = DepthTests.NearScreen;

    private sealed class Candidate
    {
        public Renderer Renderer;
        public GameObject Object;
        public ShadowCastingMode ShadowMode;
        public Vector3 Center, Extents;
        public int Index, Layer, Draws, Scan, HiddenIndex = -1, StillFor = StillAfter;
        public byte State;
        public bool NoShadow; // too small and too far for one, see SmallShadows.cs
        public ParticleSystem Particles;
        public bool Gated, Moving, Shown;
        public bool IsMirror; // never hidden: a single quad, and it would come back too late
        public byte ShownAs; // instead of State, while Shown
        public int Flickers; // since the last log line
        public byte HiddenBy; // the result that hid it
        public DepthTests.Box HiddenBox; // and what was tested
        public MeshFilter Filter; // from here on for ViewCulling.cs
        public DepthTests.Content Content;
        public int ContentFrame = -1;
        public bool Mover; // a door, an elevator or something animated: read every frame even while it stands still
        public bool CastsShadow => ShadowMode != ShadowCastingMode.Off && !NoShadow;
    }

    /// <summary>All objects of the loaded world. Results refer to it by index, so it is replaced as a whole.</summary>
    private sealed class World
    {
        public Candidate[] Items = [];
        public DepthTests.Box[] Boxes = []; // with room for those of others
        public byte[] Flags = [], Votes = [], Results = [];
        public byte[] Hidden = []; // 0: visible, 1: hidden, 2: hidden with its shadow
        public int Layers;
    }

    private sealed class Request
    {
        public World World;
        public readonly List<(int Slot, Bounds Bounds, bool IsPlane)> Npcs = []; // a plane is a mirror, otherwise a character
    }

    // Pointers, because Mono copies whole arrays element by element.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int FindInsideFunction(DepthTests.Box* boxes, byte* modes, int count, Vector4* planes, int planeCount,
        DepthTests.Lights* lights, int* found);

    private static readonly Dictionary<Renderer, Candidate> known = [];
    private static readonly List<Renderer> found = [];
    private static readonly Dictionary<Transform, bool> movers = []; // only during a scan
    private static readonly List<Material> materials = [];
    private static readonly List<Candidate> hidden = [], moving = [];
    private static readonly Stack<Request> spare = [];
    private static readonly HashSet<int> hiddenNpcs = [];
    private static readonly Dictionary<Light, int> shadowLights = []; // and the frame they were last in a view
    private static readonly List<Light> oldLights = [];
    private static readonly List<Vector3> sunDirections = [];
    private static readonly List<Candidate> shown = [];
    private static readonly List<Candidate> flickering = [];
    private static readonly Stopwatch watch = new();
    private static readonly DepthTestUser tester = new(AddBoxes, Receive, Jumped, Fail);

    private static Feature self;
    private static LightPass lightPass;
    private static FindInsideFunction findInside;
    private static int[] inside;

    private static World world = new();
    private static OcclusionCullingMgr manager;
    private static bool wasLoading;
    private static int scans, stillCursor, hiddenCursor, movingCursor;
    private static int mainFrame = -1, validFrom, resultFrame;
    private static DepthTests.Lights lights;
    private static Vector3 resultPosition;
    private static Quaternion resultRotation;
    // Of the last result. "For shadow": unseen, but their shadow or another view may need them.
    private static int npcCount, npcsHidden, npcsForShadow, planeCount, planesHidden;

    // Since the last log line.
    private static long revealedObjects;
    private static long hides, shows, late, turned, unanswered;
    private static double cpuMs;

    public static bool CullShadows;
    public static int HideAfter;
    public static float MinPixels, CharacterRadius, ShadowDrop;
    public static bool Running => GameCulling.Active;

    public static void Install(Feature owner)
    {
        self = owner;
        DepthTests.Require();
        findInside = Native.Load<FindInsideFunction>("CullFindInside");
        inside ??= new int[DepthTests.Capacity];
        lightPass ??= new LightPass { renderPassEvent = RenderPassEvent.AfterRendering };
        GameCulling.Install(owner.Harmony);
        DepthTests.Add(tester);
        InstallViews();
        HiddenRenderers.Revealing = Reveal;
        Cameras.BeforeCulling = BeforeCamera;
        RenderPipelineManager.beginContextRendering += BeforeRender;
    }

    /// <summary>Gives everything back to the game. Install starts it again.</summary>
    public static void Uninstall()
    {
        RenderPipelineManager.beginContextRendering -= BeforeRender;
        Cameras.BeforeCulling = null;
        HiddenRenderers.Revealing = null;
        DepthTests.Remove(tester);
        UninstallViews();
        Stop();
    }

    private static void Fail(string reason)
    {
        self.Fail(reason);
        try
        {
            Stop();
        }
        catch (Exception exception)
        {
            Feature.Log.LogError(exception);
        }
    }

    // ---- Cameras ----

    // The game's culling handles all cameras, so let it when the main one is not there.
    private static void BeforeRender(ScriptableRenderContext context, List<Camera> cameras)
    {
        if (!Running || Cameras.IsMainActive)
            return;
        try
        {
            Stop();
        }
        catch (Exception exception)
        {
            Fail(exception.ToString());
        }
    }

    private static void Stop()
    {
        HideAgain();
        ShowAll();
        RestoreSmallShadows();
        viewStates.Clear();
        shadowLights.Clear();
        validFrom = Time.frameCount + 1;
        manager = null; // The world may be another one by the time it starts again.
        GameCulling.Release();
    }

    // Right before Unity culls for this camera.
    private static void BeforeCamera(ref CameraData cameraData, Vector4[] planes)
    {
        if (!self.Works)
            return;
        watch.Restart();
        try
        {
            if (planes == null)
            {
                HideAgain();
                BeforeMain(ref cameraData);
            }
            else if (Running && (cameraData.camera.cullingMask & world.Layers) != 0)
            {
                Reveal(cameraData.camera.cullingMask, planes, onlyShadows: false);
                cameraData.renderer.EnqueuePass(lightPass);
            }
        }
        catch (Exception exception)
        {
            Fail(exception.ToString());
        }
        CountTime();
    }

    // What was shown for other cameras stays until the main one: the next view is often another mirror that needs the same.
    private static void HideAgain()
    {
        foreach (Candidate candidate in shown)
        {
            candidate.Shown = false;
            if (candidate.Renderer != null)
                Write(candidate, candidate.State);
        }
        shown.Clear();
    }

    // Everything that reaches into a view, now and not two frames ago. Or only the shadows that do.
    private static void Reveal(int mask, Vector4[] planes, bool onlyShadows)
    {
        if (!Running)
            return;
        int count = FindInside(planes);
        for (int i = 0; i < count; i++)
        {
            Candidate candidate = world.Items[inside[i]];
            if (!onlyShadows)
                Reveal(candidate, mask, Visible);
            else if (candidate.CastsShadow)
                Reveal(candidate, mask, ShadowOnly);
        }
    }

    // The hidden objects that reach into the planes, themselves or with a shadow, as indices in `inside`.
    private static int FindInside(Vector4[] planes)
    {
        fixed (DepthTests.Box* boxes = world.Boxes)
        fixed (byte* modes = world.Hidden)
        fixed (Vector4* first = planes)
        fixed (DepthTests.Lights* all = &lights)
        fixed (int* found = inside)
            return findInside(boxes, modes, world.Items.Length, first, planes.Length, all, found);
    }

    private static void Reveal(Candidate candidate, int mask, byte state)
    {
        if ((candidate.Shown ? candidate.ShownAs : candidate.State) <= state || (mask & (1 << candidate.Layer)) == 0 || candidate.Renderer == null)
            return;
        Write(candidate, state);
        candidate.ShownAs = state;
        if (candidate.Shown)
            return;
        candidate.Shown = true;
        shown.Add(candidate);
        revealedObjects++;
    }

    private static void CountTime() => cpuMs += watch.Elapsed.TotalMilliseconds;

    private static void BeforeMain(ref CameraData cameraData)
    {
        // Screenshots render the main camera again within the frame.
        if (mainFrame == Time.frameCount)
            return;
        mainFrame = Time.frameCount;
        if (DepthTests.Problem != null)
        {
            Fail(DepthTests.Problem);
            return;
        }
        UpdateWorld();
        // No manager: it was stopped, and the next world is still loading.
        if (world.Items.Length == 0 || manager is null)
            return;
        GameCulling.Replace(manager);
        RefreshBounds();
        UpdateSmallShadows();
        if (hidden.Count > 0 && Time.frameCount - resultFrame > MaxResultAge)
        {
            // Without results nothing would ever come back into view.
            unanswered++;
            ShowAll();
        }
        RevealTurned(ref cameraData);
    }

    // The results are from an earlier frame. What was off screen then may be in view after a fast turn.
    private static void RevealTurned(ref CameraData cameraData)
    {
        if (hidden.Count == 0 || (Quaternion.Angle(DepthTests.Rotation, resultRotation) < TurnAngle
            && (DepthTests.Position - resultPosition).sqrMagnitude < TurnDistance * TurnDistance))
            return;
        int count = FindInside(ViewMath.FrustumPlanes(cameraData.GetProjectionMatrix() * cameraData.GetViewMatrix()));
        for (int i = 0; i < count; i++)
        {
            int index = inside[i];
            Candidate candidate = world.Items[index];
            if (candidate.State != Off)
                continue;
            int self = world.Results[index] & 3, shadow = world.Results[index] >> 2 & 3;
            if (self == Occluded && (shadow == Occluded || candidate.NoShadow))
                continue; // It was on screen, behind something.
            turned++;
            SetState(candidate, self == Occluded ? ShadowOnly : Visible);
            world.Votes[index] = candidate.State;
        }
    }

    private static void Jumped()
    {
        if (!Running)
            return;
        resultFrame = Time.frameCount;
        resultPosition = DepthTests.Position;
        resultRotation = DepthTests.Rotation;
        HideAgain();
        ShowAll();
        checkAllShadows = true;
    }

    // ---- Finding the background objects ----

    // Only when a world was loaded and after pauses. What the game adds in between is always drawn.
    private static void UpdateWorld()
    {
        if (MoveManager.Instance != null && MoveManager.Instance.IsLoading)
        {
            // The world loads in pieces, and one scan at the end finds them all.
            wasLoading = true;
            return;
        }
        OcclusionCullingMgr current = OcclusionCullingMgr.Instance;
        if (!wasLoading && current != null && ReferenceEquals(current, manager))
            return;
        wasLoading = false;
        GameObject root = GameCulling.WorldRoot(current);
        if (root != null)
        {
            manager = current;
            Scan(root);
            return;
        }
        manager = null;
        if (world.Items.Length == 0)
            return;
        Stop();
        world = new World();
        known.Clear();
        moving.Clear();
    }

    private static void Scan(GameObject root)
    {
        Stopwatch timer = Stopwatch.StartNew();
        root.GetComponentsInChildren(true, found);
        scans++;
        List<Candidate> list = new(found.Count);
        int added = 0, changed = 0;
        foreach (Renderer renderer in found)
        {
            // Characters are handled through the game's NPC slots.
            if (renderer is not (MeshRenderer or ParticleSystemRenderer))
                continue;
            if (!known.TryGetValue(renderer, out Candidate candidate))
            {
                known[renderer] = candidate = new Candidate { Renderer = renderer, Object = renderer.gameObject, Mover = IsMover(renderer.transform) };
                if (renderer is ParticleSystemRenderer)
                    renderer.TryGetComponent(out candidate.Particles);
                else
                    candidate.IsMirror = renderer.TryGetComponent<Mirror_2DandOculus>(out _);
                Inspect(candidate);
                added++;
            }
            // Materials can arrive after the object, and the game moves objects to other layers.
            else if (Inspect(candidate))
                changed++;
            candidate.Scan = scans;
            if (candidate.Draws > 0 && !candidate.IsMirror && list.Count < DepthTests.Capacity - 2048)
                list.Add(candidate);
            else
            {
                // Nobody would show it again.
                SetState(candidate, Visible);
                SetNoShadow(candidate, false);
            }
        }
        found.Clear();
        movers.Clear();
        KeyValuePair<Renderer, Candidate>[] gone = known.Where(pair => pair.Value.Scan != scans).ToArray();
        foreach (KeyValuePair<Renderer, Candidate> pair in gone)
        {
            SetState(pair.Value, Visible);
            SetNoShadow(pair.Value, false);
            moving.Remove(pair.Value);
            known.Remove(pair.Key);
        }
        if (added == 0 && changed == 0 && gone.Length == 0)
            return;

        Candidate[] items = list.ToArray();
        World next = new()
        {
            Items = items,
            Boxes = new DepthTests.Box[DepthTests.Capacity],
            Flags = new byte[items.Length],
            Votes = new byte[items.Length],
            Results = new byte[items.Length],
            Hidden = new byte[items.Length],
        };
        world = next;
        moving.Clear();
        for (int i = 0; i < items.Length; i++)
        {
            next.Layers |= 1 << items[i].Layer;
            items[i].Index = i;
            items[i].Moving = false;
            items[i].StillFor = StillAfter;
            next.Results[i] = OnScreen;
            // Hidden objects stay hidden over a rescan, and a vote of 0 would mean "visible, nothing to do".
            next.Votes[i] = items[i].State;
            next.Hidden[i] = HiddenMode(items[i]);
            Refresh(i, first: true);
            if (!items[i].Mover)
                continue;
            items[i].Moving = true;
            moving.Add(items[i]);
        }
        stillCursor = hiddenCursor = movingCursor = 0;
        Feature.Log.LogInfo($"GPU culling: {items.Length} background objects (+{added}, -{gone.Length}, {changed} changed, {items.Count(item => item.Mover)} that can move), scan took {timer.Elapsed.TotalMilliseconds:0} ms");
    }

    /// <summary>Reads what can change later on. Returns whether it did.</summary>
    private static bool Inspect(Candidate candidate)
    {
        candidate.Renderer.GetSharedMaterials(materials);
        int draws = 0;
        foreach (Material material in materials)
            if (material != null)
                draws++;
        materials.Clear();
        int layer = candidate.Object.layer;
        bool changed = layer != candidate.Layer || draws != candidate.Draws;
        candidate.Layer = layer;
        candidate.Draws = draws;
        return changed;
    }

    private static bool IsMover(Transform transform)
    {
        if (transform == null)
            return false;
        if (movers.TryGetValue(transform, out bool result))
            return result;
        GameObject owner = transform.gameObject;
        return movers[transform] = OcclusionMovingObject.IsMovingRoot(owner) || owner.TryGetComponent<Animator>(out _)
            || owner.TryGetComponent<Animation>(out _) || owner.TryGetComponent<Rigidbody>(out _) || IsMover(transform.parent);
    }

    // Reading all bounds takes tens of milliseconds, so only what moves is read often.
    private static void RefreshBounds()
    {
        for (int i = Math.Min(StillPerFrame, world.Items.Length); i > 0; i--)
        {
            if (stillCursor >= world.Items.Length)
                stillCursor = 0;
            Refresh(stillCursor++, first: false);
        }
        // Hidden ones a second time: when they start to move they have to appear soon.
        for (int i = Math.Min(HiddenPerFrame, hidden.Count); i > 0 && hidden.Count > 0; i--)
        {
            if (hiddenCursor >= hidden.Count)
                hiddenCursor = 0;
            Refresh(hidden[hiddenCursor++].Index, first: false);
        }
        for (int i = Math.Min(MovingPerFrame, moving.Count); i > 0 && moving.Count > 0; i--)
        {
            if (movingCursor >= moving.Count)
                movingCursor = 0;
            Candidate candidate = moving[movingCursor];
            Refresh(candidate.Index, first: false);
            if (candidate.Mover || candidate.StillFor < StillAfter)
            {
                movingCursor++;
                continue;
            }
            candidate.Moving = false;
            moving[movingCursor] = moving[^1];
            moving.RemoveAt(moving.Count - 1);
        }
    }

    private static void Refresh(int index, bool first)
    {
        Candidate candidate = world.Items[index];
        Renderer renderer = candidate.Renderer;
        if (renderer == null)
        {
            world.Flags[index] = 0;
            return;
        }
        // An effect without particles draws nothing, and hiding it could keep it from ever starting.
        bool active = renderer.enabled && candidate.Object.activeInHierarchy
            && (candidate.Particles is null || candidate.Particles.particleCount > 0);
        if (candidate.State == Visible)
        {
            if (!candidate.NoShadow)
                candidate.ShadowMode = renderer.shadowCastingMode;
            candidate.Gated = renderer.forceRenderingOff;
        }
        world.Flags[index] = (byte)((active ? Alive : 0) | (candidate.CastsShadow ? Casts : 0));
        // An inactive object is never hidden, so that it is there at once when the game switches it on.
        if (!active)
        {
            SetState(candidate, Visible);
            candidate.StillFor = StillAfter;
            if (!first)
                return;
        }

        Bounds bounds = renderer.bounds;
        ref DepthTests.Box box = ref world.Boxes[index];
        Vector3 travelled = Vector3.Max(Abs(bounds.center - candidate.Center), Abs(bounds.extents - candidate.Extents));
        candidate.Center = box.Center = bounds.center;
        candidate.Extents = bounds.extents;
        box.Extents = candidate.Particles is null ? bounds.extents : Vector3.Max(bounds.extents * 1.5f, Vector3.one * MinParticleSize);
        if (first)
            return;
        if (travelled.x + travelled.y + travelled.z < 0.005f)
        {
            candidate.StillFor++;
            return;
        }
        // Room for as much movement again until the next read.
        box.Extents += Vector3.Min(travelled, Vector3.one * 5f);
        candidate.StillFor = 0;
        if (candidate.Moving)
            return;
        candidate.Moving = true;
        moving.Add(candidate);
    }

    private static Vector3 Abs(Vector3 v) => new(Math.Abs(v.x), Math.Abs(v.y), Math.Abs(v.z));

    // ---- Testing ----

    /// <summary>The lamps of other views: what casts their shadows is needed there.</summary>
    private sealed class LightPass : ScriptableRenderPass
    {
        public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
        {
            if (self.Works && Running)
                CollectLights(ref renderingData);
        }
    }

    private static object AddBoxes(DepthTests.BoxList boxes, ref RenderingData renderingData)
    {
        if (!self.Works || !Running)
            return null;
        watch.Restart();
        CollectLights(ref renderingData);
        UpdateLights();
        ReadCascades(ref renderingData.cameraData);
        Request request = spare.Count > 0 ? spare.Pop() : new Request();
        request.World = world;
        boxes.Lights = lights;
        boxes.MinPixels = MinPixels;
        boxes.Add(world.Boxes, world.Items.Length);
        GameCulling.AddNpcs(request.Npcs, CharacterRadius);
        // A negative size makes it a sphere.
        foreach ((int _, Bounds bounds, bool isPlane) in request.Npcs)
            boxes.Add(bounds.center, isPlane ? bounds.extents : -bounds.extents);
        CountTime();
        return request;
    }

    // Every light that casts shadows in this view: the sun, the game's own indoor light, which is a second
    // directional one, and lamps.
    private static void CollectLights(ref RenderingData renderingData)
    {
        if (renderingData.cameraData.maxShadowDistance <= 0)
            return;
        NativeArray<VisibleLight> visible = renderingData.lightData.visibleLights;
        for (int i = 0; i < visible.Length; i++)
        {
            Light light = visible[i].light;
            if (light == null || light.shadows == LightShadows.None || light.shadowStrength <= 0)
                continue;
            bool casts = i == renderingData.lightData.mainLightIndex ? renderingData.shadowData.supportsMainLightShadows
                : light.type == LightType.Directional ? (light.renderingLayerMask & 2) != 0 // see DirectionalLightCustomShadowRendererFeature
                : renderingData.shadowData.supportsAdditionalLightShadows;
            if (casts)
                shadowLights[light] = Time.frameCount;
        }
    }

    private static void UpdateLights()
    {
        DepthTests.Lights next = default;
        next.Drop = ShadowDrop;
        oldLights.Clear();
        sunDirections.Clear();
        bool tooMany = false;
        foreach (KeyValuePair<Light, int> pair in shadowLights)
        {
            Light light = pair.Key;
            if (light == null || Time.frameCount - pair.Value > LightTimeout)
            {
                oldLights.Add(light);
                continue;
            }
            bool isSun = light.type == LightType.Directional;
            Vector3 value = isSun ? light.transform.forward : light.transform.position;
            if (isSun)
                sunDirections.Add(value);
            if (isSun && next.DirectionCount < DepthTests.MaxDirections)
            {
                int at = 4 * next.DirectionCount++;
                (next.Directions[at], next.Directions[at + 1], next.Directions[at + 2]) = (value.x, value.y, value.z);
            }
            else if (!isSun && next.SphereCount < DepthTests.MaxSpheres)
            {
                int at = 4 * next.SphereCount++;
                (next.Spheres[at], next.Spheres[at + 1], next.Spheres[at + 2], next.Spheres[at + 3]) = (value.x, value.y, value.z, light.range);
            }
            else
                tooMany = true;
        }
        if (tooMany)
        {
            // One lamp that reaches everything, so that no shadow is lost.
            next.SphereCount = Math.Max(next.SphereCount, 1);
            next.Spheres[3] = 1e6f;
        }
        foreach (Light light in oldLights)
            shadowLights.Remove(light);
        lights = next;
    }

    // ---- Applying ----

    private static void Receive(object given, DepthTests.Test test, uint[] results, int start)
    {
        Request request = (Request)given;
        // Results from before a mode change or a rescan mean nothing now.
        if (test != null && self.Works && Running && test.Frame >= validFrom && ReferenceEquals(request.World, world))
        {
            watch.Restart();
            HideAgain();
            resultFrame = Time.frameCount;
            resultPosition = test.Position;
            resultRotation = test.Rotation;
            Evaluate(request, results, start);
            CountTime();
        }
        request.World = null;
        request.Npcs.Clear();
        spare.Push(request);
    }

    private static void Evaluate(Request request, uint[] results, int start)
    {
        Candidate[] items = world.Items;
        byte[] flags = world.Flags;
        byte[] votes = world.Votes;
        byte[] latest = world.Results;
        int budget = MaxHidesPerFrame;
        bool still = (DepthTests.Position - resultPosition).sqrMagnitude < StillDistance * StillDistance
            && Quaternion.Angle(DepthTests.Rotation, resultRotation) < StillTurn;
        for (int i = 0; i < items.Length; i++)
        {
            byte result = (byte)results[start + i];
            latest[i] = result;
            if ((flags[i] & Alive) == 0)
                continue;
            byte wanted = StateFor(result & 3, result >> 2 & 3, (flags[i] & Casts) != 0);
            // Without looking at the object itself, which is slow for this many.
            if (wanted == Visible && votes[i] == 0)
                continue;
            Candidate candidate = items[i];
            // The bounds of an effect say little about its size a moment later.
            if ((result & DepthTests.Tiny) != 0 && candidate.Particles is not null)
                wanted = Visible;
            if (wanted <= candidate.State)
            {
                votes[i] = wanted;
                if (wanted < candidate.State)
                {
                    // It was already on screen when this was tested, so it was missing from the picture until now.
                    if ((result & 3) == OnScreen)
                    {
                        late++;
                        if (still && candidate.Flickers++ == 0)
                            flickering.Add(candidate);
                    }
                    SetState(candidate, wanted);
                }
                continue;
            }
            // Votes up to 2 are the current state, so counting starts above.
            votes[i] = (byte)(Math.Max(votes[i], (byte)2) + 1);
            if (votes[i] - 2 < HideAfter || budget == 0)
            {
                votes[i] = Math.Min(votes[i], (byte)200);
                continue;
            }
            budget--;
            candidate.HiddenBy = result;
            candidate.HiddenBox = world.Boxes[i];
            SetState(candidate, wanted);
            votes[i] = wanted;
        }

        int next = start + items.Length;
        hiddenNpcs.Clear();
        npcCount = npcsHidden = npcsForShadow = planeCount = planesHidden = 0;
        foreach ((int slot, Bounds bounds, bool isPlane) in request.Npcs)
        {
            int result = (int)results[next++];
            int self = result & 3, shadow = result >> 2 & 3;
            bool hide = self is not (OnScreen or NearScreen);
            if (isPlane)
            {
                planeCount++;
                if (hide)
                    planesHidden++;
            }
            else
            {
                npcCount++;
                // The game can only hide a character together with its shadow, so this does not depend on CullShadows.
                // Floors do not stop the indoor light: without the second rule, those upstairs throw shadows on our walls.
                bool upstairs = bounds.center.y - resultPosition.y > UpstairsHeight;
                if (hide && ((!upstairs && shadow is OnScreen or NearScreen) || IsInOtherView(bounds.center, bounds.extents.x, withShadow: !upstairs)))
                {
                    hide = false;
                    npcsForShadow++;
                }
                if (hide)
                    npcsHidden++;
            }
            if (hide)
                hiddenNpcs.Add(slot);
        }
        GameCulling.SetHiddenNpcs(hiddenNpcs);
    }

    // A character, or one of its shadows.
    private static bool IsInOtherView(Vector3 center, float radius, bool withShadow)
    {
        if (Cameras.OthersSee(center, radius, world.Layers))
            return true;
        if (!withShadow)
            return false;
        foreach (Vector3 light in sunDirections)
            // As long as in culling.hlsl.
            if (Cameras.OthersSee(center, radius, world.Layers, light * Math.Min((2 * radius + ShadowDrop) / Math.Max(Math.Abs(light.y), .05f), 300)))
                return true;
        return false;
    }

    private static byte StateFor(int self, int shadow, bool casts)
    {
        if (self is OnScreen or NearScreen)
            return Visible;
        if (casts && (!CullShadows || shadow is OnScreen or NearScreen))
            return self == Occluded ? ShadowOnly : Visible;
        // Off screen without a shadow to worry about: Unity skips it by itself.
        return self == Occluded || casts ? Off : Visible;
    }

    private static void SetState(Candidate candidate, byte state)
    {
        if (state == candidate.State)
            return;
        if (state > candidate.State)
            hides++;
        else
            shows++;
        if (candidate.Renderer != null)
        {
            // Fresh, because the game may have changed it since the last read.
            if (candidate.State == Visible && !candidate.NoShadow)
                candidate.ShadowMode = candidate.Renderer.shadowCastingMode;
            Write(candidate, state, from: candidate.State);
        }
        else if (candidate.State == Off)
            HiddenRenderers.Show(candidate.Renderer);
        candidate.State = state;
        if (candidate.Index < world.Hidden.Length)
            world.Hidden[candidate.Index] = HiddenMode(candidate);
        if (state != Visible && candidate.HiddenIndex < 0)
        {
            candidate.HiddenIndex = hidden.Count;
            hidden.Add(candidate);
        }
        else if (state == Visible)
        {
            Candidate last = hidden[^1];
            hidden[candidate.HiddenIndex] = last;
            last.HiddenIndex = candidate.HiddenIndex;
            hidden.RemoveAt(hidden.Count - 1);
            candidate.HiddenIndex = -1;
        }
    }

    private static byte HiddenMode(Candidate candidate) =>
        (byte)(candidate.State == Visible ? 0 : candidate.State == Off && candidate.CastsShadow ? 2 : 1);

    private static void Write(Candidate candidate, byte state, byte from = 255)
    {
        Renderer renderer = candidate.Renderer;
        if (state == Off)
        {
            HiddenRenderers.Hide(renderer);
            return;
        }
        if (from != Visible && from != ShadowOnly)
            HiddenRenderers.Show(renderer);
        if (candidate.ShadowMode != ShadowCastingMode.Off)
            renderer.shadowCastingMode = candidate.NoShadow ? ShadowCastingMode.Off : state == ShadowOnly ? ShadowCastingMode.ShadowsOnly : candidate.ShadowMode;
    }

    private static void ShowAll()
    {
        while (hidden.Count > 0)
            SetState(hidden[^1], Visible);
        Array.Clear(world.Votes, 0, world.Votes.Length);
        // Characters stay hidden until the game's culling has its first result. It would show each for 5 seconds otherwise.
        npcsHidden = npcsForShadow = planesHidden = 0;
    }

    // ---- For the rest of the plugin ----

    // Walks every object, so not for every frame.
    public static CullingStats GetStats()
    {
        CullingStats stats = new()
        {
            Objects = world.Items.Length,
            Moving = moving.Count,
            Npcs = npcCount,
            NpcsHidden = npcsHidden,
            NpcsForShadow = npcsForShadow,
            MirrorPlanes = planeCount,
            MirrorPlanesHidden = planesHidden,
        };
        for (int i = 0; i < world.Items.Length; i++)
        {
            Candidate item = world.Items[i];
            if ((world.Flags[i] & Alive) == 0 || item.Gated)
                continue;
            if (item.NoShadow)
                stats.SmallShadowsOff++;
            else if (item.State == Off && item.CastsShadow)
                stats.ShadowsOff++;
            if ((world.Results[i] & 3) is not (OnScreen or Occluded))
                continue;
            stats.InView++;
            stats.InViewDraws += item.Draws;
            if (item.State == Visible)
                continue;
            stats.Hidden++;
            stats.HiddenDraws += item.Draws;
        }
        return stats;
    }

    public static string DescribeAndReset(int perFrame)
    {
        CullingStats stats = GetStats();
        string text = $"hidden {stats.HiddenDraws} of {stats.InViewDraws} background draws in view ({stats.Hidden}/{stats.InView} objects), " +
            $"{stats.ShadowsOff} shadow casters off, {DescribeSmallShadows(stats.SmallShadowsOff)}, characters hidden {stats.NpcsHidden}/{stats.Npcs} ({stats.NpcsForShadow} unseen kept for their shadow or another view), " +
            $"mirrors hidden {stats.MirrorPlanesHidden}/{stats.MirrorPlanes}, {stats.Objects} objects, {stats.Moving} moving, " +
            $"hidden +{hides}, shown +{shows} ({late} late on screen, {turned} in time after a turn), {unanswered} times without results, " +
            $"{(float)revealedObjects / perFrame:0} objects/frame back for other views, CPU {cpuMs / perFrame:0.00} ms/frame{DescribeViewsAndReset(perFrame)}";
        ResetCounts();
        return text;
    }

    public static void ResetCounts()
    {
        ResetViewCounts();
        revealedObjects = 0;
        hides = shows = late = turned = unanswered = 0;
        cpuMs = 0;
        foreach (Candidate candidate in flickering)
            candidate.Flickers = 0;
        flickering.Clear();
    }

    /// <summary>What was hidden and came back too late again and again while the camera stood still, or null.</summary>
    public static string DescribeFlicker()
    {
        List<Candidate> worst = flickering.FindAll(candidate => candidate.Flickers >= MinFlickers && candidate.Renderer != null
            && candidate.Index < world.Items.Length && ReferenceEquals(world.Items[candidate.Index], candidate)); // still in the world
        if (worst.Count == 0)
            return null;
        worst.Sort((a, b) => b.Flickers.CompareTo(a.Flickers));
        StringBuilder text = new($"{worst.Count} objects flicker while the camera stands still:");
        foreach (Candidate candidate in worst.GetRange(0, Math.Min(worst.Count, MaxFlickerLines)))
        {
            ref DepthTests.Box box = ref world.Boxes[candidate.Index];
            string reason = (candidate.HiddenBy & DepthTests.Tiny) != 0 ? "too small"
                : (candidate.HiddenBy & 3) == Occluded ? "behind something" : "off screen";
            string kind = candidate.Particles is null ? candidate.Renderer.GetType().Name : "particles";
            text.Append($"\n  {candidate.Flickers}x, hidden as {reason}, {kind}{(candidate.Mover ? ", mover" : "")}, box {box.Extents * 2:0.00}, " +
                $"since hidden: center {(box.Center - candidate.HiddenBox.Center).magnitude:0.000} m, size {((box.Extents - candidate.HiddenBox.Extents) * 2).magnitude:0.000} m, " +
                $"{(box.Center - DepthTests.Position).magnitude:0.0} m away: {ObjectPath.Of(candidate.Renderer.transform)}");
        }
        return text.ToString();
    }
}
