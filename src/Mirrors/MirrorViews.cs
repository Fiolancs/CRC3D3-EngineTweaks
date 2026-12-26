using System;
using System.Collections.Generic;
using System.Reflection;
using CRC3D_RenderOptimize.Common;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace CRC3D_RenderOptimize.Mirrors;

/// <summary>
/// Decides which mirrors are on, and knows how to look through one. StencilMirror draws them into the main camera's image.
///
/// The game has only the nearest one or two on, even if they are behind a wall. Here all that the main camera sees are on. One is off
/// only after no pixel of it was visible for a while, as counted on the GPU. Every other camera gets the game's own reflections.
/// </summary>
internal static class MirrorViews
{
    private const float JumpDistance = 2f, JumpAngle = 25f; // from one frame to the next
    public static readonly int MainTex = Shader.PropertyToID("_MainTex");

    /// <summary>A mirror that is in a view, and the part of the view it covers.</summary>
    public struct Sighting
    {
        public Mirror_2DandOculus Mirror;
        public Renderer Renderer;
        public Vector4 Window;
        public Vector4[] Outline;
        public Vector3[] Corners; // in order around it
        public float Share; // of the screen
    }

    private static readonly HashSet<Mirror_2DandOculus> chosen = [];
    private static readonly List<Mirror_2DandOculus> switchedOff = [];
    private static readonly List<(Renderer Renderer, bool WasOff)> hiddenSurfaces = [];
    private static readonly MirrorMemory memory = new();
    private static readonly Dictionary<long, string> named = []; // only for the log
    private static readonly Vector3[] corners = new Vector3[4];
    private static readonly List<Renderer> renderers = [];
    private static readonly Dictionary<int, Camera> cameras = [];
    private static readonly float[] cullDistances = new float[32];

    private static Feature self;
    private static FieldInfo occlusionSource, enabledMirrors, mirrorRenderer, onMaterial, offMaterial, offReplacement, planeOffset;
    private static FieldInfo configOff, cullDistance, layerMask, updateDistance, isShowing;
    private static HashSet<Mirror_2DandOculus> budgetWinners;
    private static Vector3 lastPosition;
    private static Quaternion lastRotation;
    private static float lastFieldOfView;
    private static Action<Mirror_2DandOculus, bool> showMirror;
    private static Action<Mirror_2DandOculus> forgetDestroyedCameras;
    private static int lookedAt, foundHidden;

    /// <summary>Mirrors in the main camera's view, and how many of them are hidden behind something.</summary>
    public static (int All, int Hidden) InView { get; private set; }
    /// <summary>How deep mirrors in mirrors go in this frame. 1: there are none.</summary>
    public static int MaxDepth { get; private set; } = 1;
    /// <summary>How many mirrors deep they may go inside one that you see directly. 0: there are none.</summary>
    public static int DepthLimit;
    public static Recursion Recursion;
    public static float MinPixels;
    /// <summary>How far mirrors reflect, in metres from the mirror on. 0: as far as the game wants.</summary>
    public static float MaxDistance;
    /// <summary>Seconds that a mirror stays on after it was last seen.</summary>
    public static float HideDelay;
    /// <summary>Logs every mirror that goes on or off, and every one that is seen in another.</summary>
    public static bool LogChanges;
    private static bool Active => self.Works && Cameras.IsMainActive;

    public static void Install(Feature owner)
    {
        self = owner;
        Type type = typeof(Mirror_2DandOculus);
        FieldInfo Field(string name) => AccessTools.Field(type, name) ?? throw new MissingFieldException(type.Name, name);
        enabledMirrors = Field("s_EnabledMirrors");
        mirrorRenderer = Field("m_My_Render");
        onMaterial = Field("m_OnMaterial");
        offMaterial = Field("m_OffMaterial");
        offReplacement = Field("m_OffReplacement");
        planeOffset = Field("m_ClipPlaneOffset");
        configOff = Field("m_IsConfigOff");
        cullDistance = Field("m_ReflectCullDistance");
        layerMask = Field("m_ReflectLayerMask");
        updateDistance = Field("m_EffectiveMaxDistance");
        isShowing = Field("m_IsShowingMirror");
        occlusionSource = Field("m_OcclusionSourceCamera");
        budgetWinners = (HashSet<Mirror_2DandOculus>)Field("s_BudgetWinners").GetValue(null);
        MethodInfo Method(string name) => AccessTools.DeclaredMethod(type, name) ?? throw new MissingMethodException(type.Name, name);
        showMirror = AccessTools.MethodDelegate<Action<Mirror_2DandOculus, bool>>(Method("ApplyMirrorAppearance"));
        forgetDestroyedCameras = AccessTools.MethodDelegate<Action<Mirror_2DandOculus>>(Method("PruneDestroyedCameraTextures"));
        owner.Harmony.Patch(Method("EnsureBudgetWinnersThisFrame"), prefix: new HarmonyMethod(typeof(MirrorViews), nameof(PickingMirrors)));
        owner.Harmony.Patch(Method("UpdateMirrorAppearance"), prefix: new HarmonyMethod(typeof(MirrorViews), nameof(UpdatingAppearance)));
        owner.Harmony.Patch(Method("IsOccludedByOcclusion"), prefix: new HarmonyMethod(typeof(MirrorViews), nameof(CheckingOcclusion)));
        owner.Harmony.Patch(Method("Reflection"), prefix: new HarmonyMethod(typeof(MirrorViews), nameof(BeforeReflection)));
        StencilMirror.Install(owner);
        memory.WentOff = (key, unseen) => LogChange(key, $"off, not seen for {unseen:0.00} s");
        memory.CameBack = (key, unseen) => LogChange(key, $"on, was not seen for {unseen:0.00} s");
        Cameras.BeforeFrame = Choose;
        Cameras.BeforeMain = BeforeMain;
        RenderPipelineManager.endCameraRendering += AfterCamera;
    }

    public static void Uninstall()
    {
        Cameras.BeforeFrame = null;
        Cameras.BeforeMain = null;
        RenderPipelineManager.endCameraRendering -= AfterCamera;
        SwitchOn();
        StencilMirror.Uninstall();
        NestedViews.Clear();
        chosen.Clear();
        memory.Forget();
        MirrorTree.Forget();
        memory.WentOff = memory.CameBack = null;
    }

    // ---- Which mirrors are on ----

    // The game decides after each frame from what was visible in it, so a mirror that comes into view shows its
    // plain material first. We decide right before rendering, with the camera where it is.

    // The game picks mirrors behind doors and walls too: its own test only knows some materials as solid, and lets
    // every mirror pass that is seen from the side.
    private static bool PickingMirrors() => !Active;

    private static bool UpdatingAppearance(Mirror_2DandOculus __instance, ref bool __result)
    {
        if (!Active || (bool)configOff.GetValue(__instance))
            return true;
        forgetDestroyedCameras(__instance);
        // The result makes the game's culling look into the mirror. That takes textures and time, so only for those that are
        // really visible, not for all that might be. The game has them for a second longer.
        __result = (bool)isShowing.GetValue(__instance) && memory.IsSeen(__instance.GetInstanceID(), Time.unscaledTime);
        return false;
    }

    // The game also asks right before it renders a reflection, but by then we have decided.
    private static bool CheckingOcclusion(ref bool __result) => !Active || (__result = false);

    /// <summary>How many pixels of a mirror were visible a few frames ago. Also called for mirrors in mirrors, which do not matter here.</summary>
    public static void SetCount(long key, int pixels) => memory.SetCount(key, pixels > 0, Time.unscaledTime);

    private static void LogChange(long key, string change)
    {
        if (LogChanges)
            Feature.Log.LogInfo($"Mirror '{(named.TryGetValue(key, out string name) ? name : key.ToString())}' {change}");
    }

    private static bool CannotBeSeen(Mirror_2DandOculus mirror)
    {
        long key = mirror.GetInstanceID();
        if (LogChanges && !named.ContainsKey(key))
            named[key] = mirror.name;
        // Also those that are off, to notice when they can be seen again.
        StencilMirror.InView.Add(mirror);
        return memory.IsHidden(key, Time.unscaledTime);
    }

    // After a jump of the camera nothing is known about what it sees.
    private static void CheckJump(Camera camera)
    {
        camera.transform.GetPositionAndRotation(out Vector3 position, out Quaternion rotation);
        if ((position - lastPosition).sqrMagnitude > JumpDistance * JumpDistance || Quaternion.Angle(rotation, lastRotation) > JumpAngle
            || Mathf.Abs(camera.fieldOfView - lastFieldOfView) > 10f)
        {
            memory.Forget();
            MirrorTree.Forget();
            StencilMirror.ForgetCounts();
        }
        lastPosition = position;
        lastRotation = rotation;
        lastFieldOfView = camera.fieldOfView;
    }

    /// <summary>Before any camera renders. Switches on the mirrors that this picture of the main camera needs.</summary>
    private static void Choose(Camera camera)
    {
        if (!Active)
            return;
        try
        {
            using DebugTools.Zone zone = new("RenderOptimize.Mirrors.Choose");
            if (camera.orthographic)
                throw new NotSupportedException("the main camera has no perspective");
            NestedViews.Update();
            memory.Delay = MirrorTree.Memory.Delay = HideDelay;
            StencilMirror.TakeCounts();
            MirrorTree.Trim();
            memory.Trim(Time.unscaledTime);
            CheckJump(camera);
            MaxDepth = Recursion == Recursion.On || (Recursion == Recursion.Auto && IsHighQuality()) ? 1 + DepthLimit : 1;
            Look(camera);
            budgetWinners.Clear();
            budgetWinners.UnionWith(chosen);
            foreach (Mirror_2DandOculus mirror in (List<Mirror_2DandOculus>)enabledMirrors.GetValue(null))
                if (mirror != null && !(bool)configOff.GetValue(mirror))
                    showMirror(mirror, chosen.Contains(mirror));
            // The game's culling looks into the mirrors from there.
            foreach (Mirror_2DandOculus mirror in chosen)
                occlusionSource.SetValue(mirror, camera);
            StencilMirror.Choose(chosen);
        }
        catch (Exception exception)
        {
            self.Fail(exception.ToString());
        }
    }

    // Only read. The setting is the game's, and stays as the player left it.
    private static bool IsHighQuality() =>
        GameMain.ConfigManager is { } config && config.system is { } system && system.mirrorQuality == ApplicationConfigData.System.MirrorQuality.High;

    private static void Look(Camera camera)
    {
        chosen.Clear();
        StencilMirror.InView.Clear();
        InView = default;
        int hidden = 0;
        MirrorView viewer = ViewOf(camera);
        foreach (Mirror_2DandOculus mirror in (List<Mirror_2DandOculus>)enabledMirrors.GetValue(null))
        {
            if (mirror == null || (bool)configOff.GetValue(mirror) || (Material)onMaterial.GetValue(mirror) == null)
                continue;
            Renderer renderer = (Renderer)mirrorRenderer.GetValue(mirror);
            if (See(viewer, mirror, renderer, out _, out _) <= 0)
                continue;
            if (MirrorMeshes.Of(mirror) < 0)
                continue;
            Bounds bounds = new(corners[0], Vector3.zero);
            foreach (Vector3 corner in corners)
                bounds.Encapsulate(corner);
            float distance = (float)Math.Sqrt(bounds.SqrDistance(viewer.Eye));
            float limit = (float)updateDistance.GetValue(mirror);
            if (limit > 0 && distance > limit)
                continue;
            if (CannotBeSeen(mirror))
            {
                hidden++;
                continue;
            }
            chosen.Add(mirror);
        }
        InView = (chosen.Count + hidden, hidden);
        lookedAt += InView.All;
        foundHidden += hidden;
    }

    /// <summary>
    /// While the main camera renders, the surface of every mirror is what the game shows for one that
    /// is off. So that is how one without a reflection looks, also inside others.
    /// </summary>
    public static void SwitchOff()
    {
        foreach (Mirror_2DandOculus mirror in chosen)
        {
            if (mirror == null)
                continue;
            showMirror(mirror, false);
            switchedOff.Add(mirror);
        }
    }

    /// <summary>
    /// Before the culling for a view: leaves out the surface of every mirror that gets a reflection there, and that of
    /// the mirror the view is seen through. Until the next view, or ShowSurfaces.
    /// </summary>
    public static void HideSurfaces(List<MirrorNode> mirrors, Mirror_2DandOculus self = null)
    {
        ShowSurfaces();
        if (self != null)
            HideSurface(self);
        foreach (MirrorNode node in mirrors)
            if (node.Drawn)
                HideSurface(node.Mirror);
    }

    private static void HideSurface(Mirror_2DandOculus mirror)
    {
        Hide((Renderer)mirrorRenderer.GetValue(mirror));
        if (!HasReplacement(mirror))
            return;
        ((GameObject)offReplacement.GetValue(mirror)).GetComponentsInChildren(renderers);
        foreach (Renderer renderer in renderers)
            Hide(renderer);
        renderers.Clear();
    }

    private static void Hide(Renderer renderer)
    {
        if (HiddenRenderers.Cover(renderer, out bool wasOff))
            hiddenSurfaces.Add((renderer, wasOff));
    }

    public static void ShowSurfaces()
    {
        foreach ((Renderer renderer, bool wasOff) in hiddenSurfaces)
            HiddenRenderers.Uncover(renderer, wasOff);
        hiddenSurfaces.Clear();
    }

    // The game and other cameras do not notice.
    private static void SwitchOn()
    {
        ShowSurfaces();
        foreach (Mirror_2DandOculus mirror in switchedOff)
            if (mirror != null)
                showMirror(mirror, true);
        switchedOff.Clear();
    }

    private static void AfterCamera(ScriptableRenderContext context, Camera camera)
    {
        if (switchedOff.Count > 0 && Cameras.IsMain(camera))
            SwitchOn();
    }

    // ---- The game's own mirror pass ----

    // Right before the game renders the texture of a mirror. The main camera needs none.
    private static bool BeforeReflection(Mirror_2DandOculus __instance, ScriptableRenderContext context, Camera current_cam) =>
        !Active || !Cameras.IsMain(current_cam) || !StencilMirror.Take(context, __instance, current_cam);

    // Right before Unity culls for the main camera.
    private static void BeforeMain(ref CameraData cameraData)
    {
        if (!self.Works)
            return;
        try
        {
            StencilMirror.BeforeMain(ref cameraData);
        }
        catch (Exception exception)
        {
            self.Fail(exception.ToString());
        }
    }

    /// <summary>A camera for what is seen through a mirror. It never renders, only culls and names the view. One for each ID.</summary>
    public static Camera SetUpCamera(int id, Mirror_2DandOculus mirror, in MirrorView view, Camera screen)
    {
        Camera camera = CameraFor(id);
        camera.clearFlags = screen.clearFlags;
        camera.backgroundColor = screen.backgroundColor;
        camera.nearClipPlane = screen.nearClipPlane;
        camera.farClipPlane = screen.farClipPlane;
        camera.fieldOfView = screen.fieldOfView;
        camera.aspect = screen.aspect;
        camera.cullingMask = OverdrawFaceCameraUtility.AddFaceLayerIfNeeded((int)layerMask.GetValue(mirror));
        for (int i = 0; i < cullDistances.Length; i++)
            cullDistances[i] = view.MaxDistance;
        camera.layerCullDistances = cullDistances;

        Vector3 up = view.View.GetRow(1), forward = -(Vector3)view.View.GetRow(2);
        camera.transform.SetPositionAndRotation(view.Eye, Quaternion.LookRotation(forward, up));
        camera.worldToCameraMatrix = view.View;
        camera.projectionMatrix = view.Projection;
        // Everything between the virtual eye and the mirror has to go.
        camera.projectionMatrix = camera.CalculateObliqueMatrix(view.View.inverse.transpose * view.Plane);
        return camera;
    }

    private static Camera CameraFor(int id)
    {
        if (cameras.TryGetValue(id, out Camera known) && known != null)
            return known;
        GameObject owner = new($"Mirror camera {id}") { hideFlags = HideFlags.HideAndDontSave };
        UnityEngine.Object.DontDestroyOnLoad(owner);
        Camera camera = owner.AddComponent<Camera>();
        camera.enabled = false;
        return cameras[id] = camera;
    }

    // ---- What the game shows in place of a mirror that is off ----

    /// <summary>Whether the game shows another object in place of this mirror when it is off, not just another material.</summary>
    public static bool HasReplacement(Mirror_2DandOculus mirror)
    {
        GameObject replacement = (GameObject)offReplacement.GetValue(mirror);
        return (Material)offMaterial.GetValue(mirror) == null && replacement != null && replacement != mirror.gameObject;
    }

    /// <summary>How far a mirror that is off has to move to be seen: in front of what the game shows in its place, if anything.</summary>
    public static Vector3 InFrontOfReplacement(Mirror_2DandOculus mirror)
    {
        const float lift = 0.02f; // metres
        return HasReplacement(mirror) ? NormalOf(mirror) * lift : Vector3.zero;
    }

    // ---- Geometry ----

    public static MirrorView ViewOf(Camera camera) => new()
    {
        View = camera.worldToCameraMatrix,
        Projection = camera.projectionMatrix,
        Eye = camera.transform.position,
        Window = MirrorView.FullWindow,
    };

    public static Vector3 NormalOf(Mirror_2DandOculus mirror) => mirror.transform.TransformDirection(Vector3.back);

    // The game reflects slightly in front of the surface.
    private static Vector4 PlaneOf(Mirror_2DandOculus mirror, Vector3 eye)
    {
        Vector3 normal = NormalOf(mirror);
        return MirrorMath.PlaneAt(normal, mirror.transform.position + normal * OffsetOf(mirror, eye));
    }

    private static float OffsetOf(Mirror_2DandOculus mirror, Vector3 eye) =>
        MirrorMath.LimitOffset((float)planeOffset.GetValue(mirror), NormalOf(mirror), mirror.transform.position, eye);

    // 0: no limit.
    private static float DistanceOf(Mirror_2DandOculus mirror) => MaxDistance > 0 ? MaxDistance : Math.Max(0, (float)cullDistance.GetValue(mirror));

    private static float See(in MirrorView viewer, Mirror_2DandOculus mirror, Renderer renderer, out Vector4 window, out Vector4[] outline)
    {
        window = default;
        outline = null;
        if (renderer == null || Vector3.Dot(viewer.Eye - mirror.transform.position, NormalOf(mirror)) <= 0)
            return 0;
        Bounds bounds = renderer.localBounds;
        Vector3 min = bounds.min, max = bounds.max;
        float z = bounds.center.z;
        corners[0] = renderer.transform.TransformPoint(new Vector3(min.x, min.y, z));
        corners[1] = renderer.transform.TransformPoint(new Vector3(max.x, min.y, z));
        corners[2] = renderer.transform.TransformPoint(new Vector3(max.x, max.y, z));
        corners[3] = renderer.transform.TransformPoint(new Vector3(min.x, max.y, z));
        return MirrorMath.Project(viewer, corners, out window, out outline);
    }

    /// <summary>What a mirror is drawn with. Its material has the reflection as _MainTex, and maybe a tint.</summary>
    public static (Renderer Renderer, Material Material) SurfaceOf(Mirror_2DandOculus mirror) =>
        ((Renderer)mirrorRenderer.GetValue(mirror), (Material)onMaterial.GetValue(mirror));

    /// <summary>
    /// The view through a mirror that is seen from another view. It ends at the game's distance from the eye, and inside
    /// another mirror from this mirror on: the way through several is long, and the last ones would show empty rooms.
    /// </summary>
    public static MirrorView Through(in MirrorView viewer, Mirror_2DandOculus mirror, Vector4 window, Vector4[] outline, Vector3[] at)
    {
        float distance = DistanceOf(mirror);
        // Ours counts from the mirror on. From the eye, a mirror farther away than that would be empty.
        if (distance > 0 && (MaxDistance > 0 || viewer.Plane != Vector4.zero))
            distance += Vector3.Distance(viewer.Eye, (at[0] + at[2]) / 2);
        return MirrorMath.Through(viewer, PlaneOf(mirror, viewer.Eye), window, outline, distance);
    }

    public static bool Find(in MirrorView viewer, Mirror_2DandOculus mirror, out Sighting sighting)
    {
        sighting = default;
        if (mirror == null)
            return false;
        Renderer renderer = (Renderer)mirrorRenderer.GetValue(mirror);
        float share = See(viewer, mirror, renderer, out Vector4 window, out Vector4[] outline);
        if (share <= 0)
            return false;
        sighting = new Sighting { Mirror = mirror, Renderer = renderer, Window = window, Outline = outline, Corners = (Vector3[])corners.Clone(), Share = share };
        return true;
    }

    /// <summary>The other mirrors that are seen through a mirror.</summary>
    public static List<Sighting> FindInside(Mirror_2DandOculus self, in MirrorView view)
    {
        List<Sighting> found = [];
        int mask = MaskOf(self);
        foreach (Mirror_2DandOculus mirror in (List<Mirror_2DandOculus>)enabledMirrors.GetValue(null))
        {
            if (mirror == null || mirror == self || (bool)configOff.GetValue(mirror) || (Material)onMaterial.GetValue(mirror) == null)
                continue;
            Renderer renderer = (Renderer)mirrorRenderer.GetValue(mirror);
            if (renderer != null && (mask & (1 << renderer.gameObject.layer)) != 0
                && (view.MaxDistance <= 0 || NearestDepth(view, renderer.bounds) <= view.MaxDistance)
                && Find(view, mirror, out Sighting sighting) && MirrorMeshes.Of(mirror) >= 0)
                found.Add(sighting);
        }
        return found;
    }

    // Not more than it really is, so that no mirror is missed that Unity draws.
    private static float NearestDepth(in MirrorView view, in Bounds bounds) =>
        -Vector4.Dot(view.View.GetRow(2), new Vector4(bounds.center.x, bounds.center.y, bounds.center.z, 1)) - bounds.extents.magnitude;

    /// <summary>The layers that a mirror shows.</summary>
    public static int MaskOf(Mirror_2DandOculus mirror) => (int)layerMask.GetValue(mirror);

    public static string Describe(int frames) =>
        $"{(float)lookedAt / frames:0.0} in view, {(float)foundHidden / frames:0.0} of them hidden, {memory.Describe()}, {StencilMirror.Describe(frames)}";

    public static void ResetCounts()
    {
        lookedAt = foundHidden = 0;
        memory.ResetCounts();
        MirrorTree.Memory.ResetCounts();
        StencilMirror.ResetCounts();
    }
}
