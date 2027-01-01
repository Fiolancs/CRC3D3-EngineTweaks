using System;
using System.Collections.Generic;
using System.Reflection;
using CRC3D3_EngineTweaks.Common;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace CRC3D3_EngineTweaks.Mirrors;

/// <summary>
/// Decides which mirrors a camera needs, and knows how to look through one. StencilMirror draws them into the camera's image.
///
/// The game has only the nearest one or two on, even if they are behind a wall, and none for a picture that it takes with
/// Camera.Render. Here the game's own reflections are off, and each camera gets all the mirrors that it sees. One is left
/// out only after no pixel of it was visible for a while, as counted on the GPU.
/// </summary>
internal static class MirrorViews
{
    public static readonly int MainTex = Shader.PropertyToID("_MainTex");

    private static readonly List<(Renderer Renderer, bool WasOff)> hiddenSurfaces = [];
    private static readonly Vector3[] corners = new Vector3[4]; // what See found, in order around the mirror
    private static readonly Dictionary<int, Camera> cameras = [];
    private static readonly float[] cullDistances = new float[32];

    private static Feature self;
    private static FieldInfo enabledMirrors, mirrorRenderer, onMaterial, planeOffset;
    private static FieldInfo configOff, cullDistance, layerMask, updateDistance;
    private static Action<Mirror_2DandOculus, bool> showMirror;
    private static int lookedAt, foundHidden;

    /// <summary>Mirrors in the views of all cameras in this frame, and how many of them are hidden behind something.</summary>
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

    public static void Install(Feature owner)
    {
        self = owner;
        Type type = typeof(Mirror_2DandOculus);
        FieldInfo Field(string name) => AccessTools.Field(type, name) ?? throw new MissingFieldException(type.Name, name);
        enabledMirrors = Field("s_EnabledMirrors");
        mirrorRenderer = Field("m_My_Render");
        onMaterial = Field("m_OnMaterial");
        planeOffset = Field("m_ClipPlaneOffset");
        configOff = Field("m_IsConfigOff");
        cullDistance = Field("m_ReflectCullDistance");
        layerMask = Field("m_ReflectLayerMask");
        updateDistance = Field("m_EffectiveMaxDistance");
        showMirror = AccessTools.MethodDelegate<Action<Mirror_2DandOculus, bool>>(Require.Method(type, "ApplyMirrorAppearance"));
        owner.Harmony.Patch(Require.Method(type, "UpdateMirrorAppearance"), prefix: new HarmonyMethod(typeof(MirrorViews), nameof(UpdatingAppearance)));
        StencilMirror.Install(owner);
        Cameras.BeforeFrame = BeforeFrame;
        Cameras.BeforeCamera = BeforeCamera;
        RenderPipelineManager.endCameraRendering += AfterCamera;
    }

    public static void Uninstall()
    {
        Cameras.BeforeFrame = null;
        Cameras.BeforeCamera = null;
        RenderPipelineManager.endCameraRendering -= AfterCamera;
        ShowSurfaces();
        CullingViews.Clear();
        MirrorTree.Forget();
    }

    // ---- The game's mirrors ----

    // While a mirror is off the game renders no texture for it, for any camera. Its surface is then what one without a
    // reflection looks like, also inside others. The result false: the game's culling gets our views instead.
    private static bool UpdatingAppearance(Mirror_2DandOculus __instance, ref bool __result)
    {
        if (!self.Works)
            return true;
        showMirror(__instance, false);
        return __result = false;
    }

    // ---- Which mirrors a camera needs ----

    private static void BeforeFrame()
    {
        if (!self.Works)
            return;
        try
        {
            GpuTimer.Mirrors.Collect();
            CullingViews.Register();
            MirrorTree.Memory.Delay = HideDelay;
            StencilMirror.TakeCounts();
            MirrorTree.Trim();
            MaxDepth = Recursion == Recursion.On || (Recursion == Recursion.Auto && IsHighQuality()) ? 1 + DepthLimit : 1;
            InView = default;
        }
        catch (Exception exception)
        {
            self.Fail(exception.ToString());
        }
    }

    // Right before Unity culls for a camera.
    private static void BeforeCamera(ref CameraData cameraData)
    {
        if (!self.Works || !CanShowMirrors(cameraData))
            return;
        try
        {
            StencilMirror.BeforeCamera(ref cameraData);
            int all = MirrorTree.Roots.Count, hidden = MirrorTree.Hidden;
            InView = (InView.All + all, InView.Hidden + hidden);
            lookedAt += all;
            foundHidden += hidden;
        }
        catch (Exception exception)
        {
            self.Fail(exception.ToString());
        }
    }

    // Light beams have cameras that only draw depth. The geometry needs a perspective.
    private static bool CanShowMirrors(in CameraData cameraData) =>
        cameraData.cameraType == CameraType.Game && !cameraData.camera.orthographic && !UniversalRenderer.IsOffscreenDepthTexture(cameraData);

    // Only read. The setting is the game's, and stays as the player left it.
    private static bool IsHighQuality() =>
        GameMain.ConfigManager is { } config && config.system is { } system && system.mirrorQuality == ApplicationConfigData.System.MirrorQuality.High;

    /// <summary>The game's limit for reflections.</summary>
    public static bool IsTooFar(MirrorNode node, Vector3 eye)
    {
        float limit = (float)updateDistance.GetValue(node.Mirror);
        if (limit <= 0)
            return false;
        Bounds bounds = new(node.Corners[0], Vector3.zero);
        foreach (Vector3 corner in node.Corners)
            bounds.Encapsulate(corner);
        return bounds.SqrDistance(eye) > limit * limit;
    }

    // ---- Their surfaces ----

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
        Renderer renderer = (Renderer)mirrorRenderer.GetValue(mirror);
        if (HiddenRenderers.Cover(renderer, out bool wasOff))
            hiddenSurfaces.Add((renderer, wasOff));
    }

    public static void ShowSurfaces()
    {
        foreach ((Renderer renderer, bool wasOff) in hiddenSurfaces)
            HiddenRenderers.Uncover(renderer, wasOff);
        hiddenSurfaces.Clear();
    }

    // Also if Unity did not get to our pass.
    private static void AfterCamera(ScriptableRenderContext context, Camera camera)
    {
        ShowSurfaces();
        MirrorTree.Clear();
        // The game can release it now.
        foreach (Camera mirror in cameras.Values)
            if (mirror != null)
                mirror.targetTexture = null;
    }

    // ---- The view through a mirror ----

    /// <summary>A camera for what is seen through a mirror. It never renders, only culls and names the view. One for each ID.</summary>
    public static Camera SetUpCamera(int id, Mirror_2DandOculus mirror, in MirrorView view, Camera screen)
    {
        Camera camera = CameraFor(id);
        camera.targetTexture = screen.targetTexture; // for its size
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
        return cameras[id] = ModObject.NewCamera($"Mirror camera {id}");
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
        if (Vector3.Dot(viewer.Eye - mirror.transform.position, NormalOf(mirror)) <= 0)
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

    /// <summary>What a mirror is drawn with. Its material has the reflection as _MainTex.</summary>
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

    /// <summary>The mirrors that are seen in a view. Mask: the layers that it shows. Parent: the mirror that it is seen through.</summary>
    public static List<MirrorNode> FindIn(in MirrorView view, int mask, MirrorNode parent = null)
    {
        List<MirrorNode> found = [];
        foreach (Mirror_2DandOculus mirror in (List<Mirror_2DandOculus>)enabledMirrors.GetValue(null))
        {
            if (mirror == null || mirror == parent?.Mirror || (bool)configOff.GetValue(mirror) || (Material)onMaterial.GetValue(mirror) == null)
                continue;
            Renderer renderer = (Renderer)mirrorRenderer.GetValue(mirror);
            if (renderer == null || (mask & (1 << renderer.gameObject.layer)) == 0
                || (view.MaxDistance > 0 && NearestDepth(view, renderer.bounds) > view.MaxDistance))
                continue;
            float share = See(view, mirror, renderer, out Vector4 window, out Vector4[] outline);
            if (share <= 0)
                continue;
            found.Add(new MirrorNode
            {
                Mirror = mirror,
                Parent = parent,
                Depth = parent == null ? 1 : parent.Depth + 1,
                Share = share,
                Window = window,
                Outline = outline,
                Corners = (Vector3[])corners.Clone(),
            });
        }
        return found;
    }

    // Not more than it really is, so that no mirror is missed that Unity draws.
    private static float NearestDepth(in MirrorView view, in Bounds bounds) =>
        -Vector4.Dot(view.View.GetRow(2), new Vector4(bounds.center.x, bounds.center.y, bounds.center.z, 1)) - bounds.extents.magnitude;

    /// <summary>The layers that a mirror shows.</summary>
    public static int MaskOf(Mirror_2DandOculus mirror) => (int)layerMask.GetValue(mirror);

    public static string Describe(int frames) =>
        $"{(float)lookedAt / frames:0.0} in view, {(float)foundHidden / frames:0.0} of them hidden, {MirrorTree.Memory.Describe()}, {StencilMirror.Describe(frames)}";

    public static void ResetCounts()
    {
        lookedAt = foundHidden = 0;
        MirrorTree.Memory.ResetCounts();
        StencilMirror.ResetCounts();
    }
}
