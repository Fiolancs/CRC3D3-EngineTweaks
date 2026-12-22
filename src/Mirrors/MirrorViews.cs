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
/// The game renders each of the one or two nearest mirrors with the whole reflected view, even if the
/// mirror covers a corner of the screen, and shows a plain material on mirrors inside mirrors.
///
/// Here a mirror's camera only gets the part of its view that falls into the mirror as projected on the screen.
/// Mirrors seen in it are rendered first, the same way and limited to their part of that part. Beyond the depth
/// limit, or below the minimum size on screen, a mirror looks switched off. Which mirrors are hidden behind something comes
/// from our own depth tests, whoever does the culling.
///
/// That is for textures. The main camera's mirrors need none, see StencilMirror. This class also decides which
/// mirrors are on, and knows how to look through one.
/// </summary>
internal static class MirrorViews
{
    private const float VisibleHold = 0.3f; // seconds
    private const float RevealMargin = 1f; // metres around a hidden mirror that may be visible before it counts as nearly in view
    private const int MaxDirect = 4;
    public static readonly int MainTex = Shader.PropertyToID("_MainTex");

    /// <summary>A mirror inside the view of another.</summary>
    private sealed class Child
    {
        public Mirror_2DandOculus Mirror;
        public Renderer Renderer;
        public Vector4 Window;
        public Vector4[] Outline;
        public Vector3[] Corners;
        public float Share;
        public long Key;
        public RenderTexture Texture; // null: switched off
        // What the renderer looked like before.
        public Material Material;
        public bool WasEnabled, Applied;
        public readonly MaterialPropertyBlock Block = new();
        public readonly List<(Renderer Renderer, bool WasOff)> Replacement = [];
    }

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

    private sealed class Request
    {
        public readonly List<long> Keys = [];
        public bool Nested; // in the view of a mirror, otherwise in the main camera's
    }

    // From the main camera: tested and visible, not tested yet, hidden but nearly in view, hidden.
    private enum Sight { Seen, Unknown, Near, Hidden }

    private static readonly Stack<Child> spare = [];
    private static readonly Stack<Request> spareRequests = [];
    private static readonly DepthTestUser tester = new(AddBoxes, Receive, Jumped, reason => self.Fail(reason));
    private static readonly List<(Mirror_2DandOculus Mirror, float Distance, Sight Sight)> inView = [];
    private static readonly HashSet<Mirror_2DandOculus> chosen = [];
    private static readonly List<Mirror_2DandOculus> switchedOff = [];
    private static readonly List<(Renderer Renderer, bool WasOff)> hiddenSurfaces = [];
    private static readonly List<(long Key, Bounds Bounds)> mainBoxes = [];
    private static readonly Vector3[] corners = new Vector3[4];
    private static readonly List<Renderer> renderers = [];
    private static readonly Dictionary<int, Camera> cameras = [];
    private static readonly Dictionary<long, (float Seen, float Tested)> lastSeen = [];
    private static readonly List<Bounds> nestedBounds = [];
    private static readonly float[] cullDistances = new float[32];

    private static Feature self;
    private static NestedTestPass nestedPass;
    private static FieldInfo occlusionSource, enabledMirrors, reflectCamera, mirrorRenderer, onMaterial, offMaterial, offReplacement, planeOffset;
    private static FieldInfo configOff, cullDistance, layerMask, noShadows, updateDistance, isShowing;
    private static HashSet<Mirror_2DandOculus> budgetWinners;
    private static Func<int> getBudget;
    private static Action<Mirror_2DandOculus, bool> showMirror;
    private static Action<Mirror_2DandOculus> forgetDestroyedCameras;
    private static bool timing;
    private static MaterialPropertyBlock block;
    private static Texture2D black;
    private static int budget;
    private static float? gameOffset; // to be put back

    // The mirror that is being rendered.
    private static Mirror_2DandOculus current;
    private static Camera currentCamera;
    private static MirrorView currentView;
    private static Vector4[] currentPlanes;
    private static List<Child> currentChildren;
    private static int screenPixels;

    private static int direct, nested, blackened, deepest;
    private static float shares;

    public static int MaxDepth;
    public static float MinPixels;
    /// <summary>How many mirrors can be on at once. 0: what the game's quality setting allows.</summary>
    public static int LimitOverride;
    /// <summary>How far mirrors reflect at least, in metres. 0: as far as the game wants.</summary>
    public static float LeastDistance;
    public static int GameLimit => getBudget == null ? 0 : getBudget();
    private static bool Active => self.Works && DepthTests.Problem == null && Cameras.IsMainActive;

    public static void Install(Feature owner)
    {
        self = owner;
        DepthTests.Require();
        Type type = typeof(Mirror_2DandOculus);
        FieldInfo Field(string name) => AccessTools.Field(type, name) ?? throw new MissingFieldException(type.Name, name);
        enabledMirrors = Field("s_EnabledMirrors");
        reflectCamera = Field("m_Reflect_Camera");
        mirrorRenderer = Field("m_My_Render");
        onMaterial = Field("m_OnMaterial");
        offMaterial = Field("m_OffMaterial");
        offReplacement = Field("m_OffReplacement");
        planeOffset = Field("m_ClipPlaneOffset");
        configOff = Field("m_IsConfigOff");
        cullDistance = Field("m_ReflectCullDistance");
        layerMask = Field("m_ReflectLayerMask");
        noShadows = Field("m_DisableReflectShadows");
        updateDistance = Field("m_EffectiveMaxDistance");
        isShowing = Field("m_IsShowingMirror");
        occlusionSource = Field("m_OcclusionSourceCamera");
        budgetWinners = (HashSet<Mirror_2DandOculus>)Field("s_BudgetWinners").GetValue(null);
        MethodInfo Method(string name) => AccessTools.DeclaredMethod(type, name) ?? throw new MissingMethodException(type.Name, name);
        getBudget = AccessTools.MethodDelegate<Func<int>>(Method("GetBudgetMaxCount"));
        showMirror = AccessTools.MethodDelegate<Action<Mirror_2DandOculus, bool>>(Method("ApplyMirrorAppearance"));
        forgetDestroyedCameras = AccessTools.MethodDelegate<Action<Mirror_2DandOculus>>(Method("PruneDestroyedCameraTextures"));
        owner.Harmony.Patch(Method("UpdateMirrorAppearance"), prefix: new HarmonyMethod(typeof(MirrorViews), nameof(UpdatingAppearance)));
        owner.Harmony.Patch(Method("IsOccludedByOcclusion"), prefix: new HarmonyMethod(typeof(MirrorViews), nameof(CheckingOcclusion)));
        owner.Harmony.Patch(Method("Reflection"), prefix: new HarmonyMethod(typeof(MirrorViews), nameof(BeforeReflection)),
            finalizer: new HarmonyMethod(typeof(MirrorViews), nameof(AfterReflection)));
        owner.Harmony.Patch(Method("SetOtherMirrorsStandIn"), prefix: new HarmonyMethod(typeof(MirrorViews), nameof(OtherMirrors)));
        // Unity may forget that triangles are flipped when it runs a plugin event, and mirrors depend on that.
        // So only when the mirror is finished.
        nestedPass ??= new NestedTestPass { renderPassEvent = RenderPassEvent.AfterRendering + 10 };
        StencilMirror.Install();
        DepthTests.Add(tester);
        Cameras.BeforeFrame = Choose;
        Cameras.Limit = Limit;
        Cameras.Ready = BeforeMain;
        RenderPipelineManager.endCameraRendering += AfterCamera;
    }

    public static void Uninstall()
    {
        Cameras.BeforeFrame = null;
        Cameras.Limit = null;
        Cameras.Ready = null;
        RenderPipelineManager.endCameraRendering -= AfterCamera;
        SwitchOn();
        DepthTests.Remove(tester);
        StencilMirror.Uninstall();
        NestedViews.Clear();
        chosen.Clear();
        mainBoxes.Clear();
        lastSeen.Clear();
    }

    // ---- Which mirrors are on ----

    // The game decides after each frame from what was visible in it, so a mirror that comes into view shows its
    // plain material first. We decide right before rendering, with the camera where it is.

    private static bool UpdatingAppearance(Mirror_2DandOculus __instance, ref bool __result)
    {
        if (!Active || (bool)configOff.GetValue(__instance))
            return true;
        forgetDestroyedCameras(__instance);
        __result = (bool)isShowing.GetValue(__instance);
        return false;
    }

    // Asked once more when the reflection is about to be rendered.
    private static bool CheckingOcclusion(ref bool __result) => !Active || (__result = false);

    private static void Jumped()
    {
        lastSeen.Clear();
        MirrorTree.Forget();
    }

    /// <summary>Before any camera renders. Switches on the mirrors that this picture of the main camera needs.</summary>
    private static void Choose(Camera camera)
    {
        mainBoxes.Clear();
        if (!Active)
            return;
        try
        {
            NestedViews.Update();
            Look(camera);
            // As many as the quality setting or ours allows of those that are visible. The first result takes a few
            // frames, and until then a mirror counts as an extra one: which one is really visible is not known yet.
            int limit = GameLimit;
            if (limit > 0 && LimitOverride > 0)
                limit = LimitOverride;
            chosen.Clear();
            Take(Sight.Seen, limit);
            Take(Sight.Unknown, limit > 0 ? Math.Max(limit, MaxDirect) : 0);
            Take(Sight.Near, limit);

            budgetWinners.Clear();
            budgetWinners.UnionWith(chosen);
            foreach (Mirror_2DandOculus mirror in (List<Mirror_2DandOculus>)enabledMirrors.GetValue(null))
                if (mirror != null && !(bool)configOff.GetValue(mirror))
                    showMirror(mirror, chosen.Contains(mirror));
            // The game's culling, if it runs, looks into the mirrors from there.
            foreach (Mirror_2DandOculus mirror in chosen)
                occlusionSource.SetValue(mirror, camera);
            StencilMirror.Choose(chosen);
        }
        catch (Exception exception)
        {
            self.Fail(exception.ToString());
        }
    }

    private static void Look(Camera camera)
    {
        inView.Clear();
        MirrorView viewer = ViewOf(camera);
        foreach (Mirror_2DandOculus mirror in (List<Mirror_2DandOculus>)enabledMirrors.GetValue(null))
        {
            if (mirror == null || (bool)configOff.GetValue(mirror) || (Material)onMaterial.GetValue(mirror) == null)
                continue;
            Renderer renderer = (Renderer)mirrorRenderer.GetValue(mirror);
            if (See(viewer, mirror, renderer, out _, out _) <= 0)
                continue;
            Bounds bounds = new(corners[0], Vector3.zero);
            foreach (Vector3 corner in corners)
                bounds.Encapsulate(corner);
            float distance = (float)Math.Sqrt(bounds.SqrDistance(viewer.Eye));
            float limit = (float)updateDistance.GetValue(mirror);
            if (limit > 0 && distance > limit)
                continue;
            long key = mirror.GetInstanceID(), nearKey = long.MaxValue - key;
            mainBoxes.Add((key, bounds));
            bounds.Expand(2 * RevealMargin);
            mainBoxes.Add((nearKey, bounds));
            // The game's own margin, so that two mirrors at the same distance do not take turns.
            if (chosen.Contains(mirror))
                distance -= Mathf.Clamp(distance * 0.2f, 0.6f, 1f);
            bool known = lastSeen.TryGetValue(key, out (float Seen, float Tested) last) && Time.unscaledTime - last.Tested <= VisibleHold;
            inView.Add((mirror, distance, !known ? Sight.Unknown : Time.unscaledTime - last.Seen < VisibleHold ? Sight.Seen
                : MayBeVisible(nearKey) ? Sight.Near : Sight.Hidden));
        }
        inView.Sort((a, b) => a.Distance.CompareTo(b.Distance));
    }

    private static void Take(Sight sight, int limit)
    {
        foreach ((Mirror_2DandOculus Mirror, float Distance, Sight Sight) mirror in inView)
            if (mirror.Sight == sight && chosen.Count < limit)
                chosen.Add(mirror.Mirror);
    }

    /// <summary>
    /// While the main camera renders without textures, the surface of every mirror is what the game shows for one that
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

    private static bool BeforeReflection(Mirror_2DandOculus __instance, ScriptableRenderContext context, Camera current_cam, RenderTexture reflect_Tex)
    {
        current = null;
        if (!Active)
            return true;
        try
        {
            if (StencilMirror.Take(context, __instance, current_cam))
                return false;
            MirrorView viewer = ViewOf(current_cam);
            screenPixels = current_cam.pixelWidth * current_cam.pixelHeight;
            Renderer renderer = (Renderer)mirrorRenderer.GetValue(__instance);
            float share = See(viewer, __instance, renderer, out Vector4 window, out Vector4[] outline);
            if (share * screenPixels < Math.Max(MinPixels, float.Epsilon))
            {
                blackened++;
                FillBlack(context, reflect_Tex);
                return false;
            }
            MirrorView view = Through(viewer, __instance, window, outline, corners);
            StencilMirror.MarkTime(context, true);
            timing = true;
            shares += share;
            budget = MaxDepth - 1;
            long key = (long)__instance.GetInstanceID();
            List<Child> children = RenderChildren(context, __instance, view, key, 1, current_cam, reflect_Tex);
            // The game calculates its own view from this. Only now, because the mirror may also be in its own reflection.
            gameOffset = (float)planeOffset.GetValue(__instance);
            planeOffset.SetValue(__instance, OffsetOf(__instance, viewer.Eye));
            SetCurrent(__instance, (Camera)reflectCamera.GetValue(__instance), view, children);
            direct++;
        }
        catch (Exception exception)
        {
            current = null;
            self.Fail(exception.ToString());
        }
        return true;
    }

    // Also runs when the game's code throws.
    private static void AfterReflection(Mirror_2DandOculus __instance, ScriptableRenderContext context)
    {
        if (timing)
            StencilMirror.MarkTime(context, false);
        timing = false;
        if (gameOffset is { } offset)
            planeOffset.SetValue(__instance, offset);
        gameOffset = null;
        if (currentChildren != null)
        {
            Restore(currentChildren);
            Release(currentChildren);
        }
        current = null;
        currentCamera = null;
        currentChildren = null;
    }

    // Instead of the game's plain stand-in material.
    private static bool OtherMirrors(Mirror_2DandOculus rendering, bool standIn)
    {
        if (current == null || current != rendering)
            return true;
        if (standIn)
            Apply(currentChildren);
        else
            Restore(currentChildren);
        return false;
    }

    private static void SetCurrent(Mirror_2DandOculus mirror, Camera camera, in MirrorView view, List<Child> children)
    {
        current = mirror;
        currentCamera = camera;
        currentView = view;
        currentChildren = children;
        currentPlanes = MirrorMath.Planes(view);
    }

    // Right before Unity culls for a camera.
    private static void BeforeMain(ref CameraData cameraData, Vector4[] planes)
    {
        if (planes != null || !self.Works)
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

    private static bool Limit(ref CameraData cameraData, out Vector4[] planes)
    {
        Camera camera = cameraData.camera;
        planes = currentPlanes;
        if (current == null || camera != currentCamera)
            return false;
        try
        {
            // Not the projection matrix: its near plane is tilted onto the mirror, which ruins the far plane.
            camera.cullingMatrix = MirrorMath.Cropped(currentView);
            // Nothing further away is drawn, so no shadows are needed there. Every view renders its own. The limit is
            // a depth, but shadows end at a distance from the eye, and fade out before that.
            if (currentView.MaxDistance > 0)
                cameraData.maxShadowDistance = Math.Min(cameraData.maxShadowDistance,
                    MirrorMath.Reach(currentView) / Math.Max(0.1f, 1 - UniversalRenderPipeline.asset.cascadeBorder));
            if (currentChildren.Count > 0)
                cameraData.renderer.EnqueuePass(nestedPass);
        }
        catch (Exception exception)
        {
            self.Fail(exception.ToString());
        }
        return true;
    }

    // ---- Mirrors in mirrors ----

    private static List<Child> RenderChildren(ScriptableRenderContext context, Mirror_2DandOculus self, in MirrorView view, long key, int depth,
        Camera screen, RenderTexture template)
    {
        deepest = Math.Max(deepest, depth);
        List<Child> children = new();
        foreach (Sighting sighting in FindInside(self, view))
        {
            Child child = spare.Count > 0 ? spare.Pop() : new Child();
            child.Mirror = sighting.Mirror;
            child.Renderer = sighting.Renderer;
            child.Window = sighting.Window;
            child.Outline = sighting.Outline;
            child.Corners = sighting.Corners;
            child.Share = sighting.Share;
            child.Key = key * 1000003 + sighting.Mirror.GetInstanceID();
            children.Add(child);
        }
        // The budget is for all branches together, so spend it on the largest first.
        children.Sort((a, b) => b.Share.CompareTo(a.Share));
        foreach (Child child in children)
        {
            if (!MayBeVisible(child.Key))
                continue; // Behind something, whatever is drawn on it.
            if (depth >= MaxDepth || budget <= 0 || child.Share * screenPixels < MinPixels)
            {
                blackened++;
                continue;
            }
            budget--;
            child.Texture = RenderTexture.GetTemporary(template.descriptor);
            MirrorView next = Through(view, child.Mirror, child.Window, child.Outline, child.Corners);
            shares += child.Share;
            List<Child> grandchildren = RenderChildren(context, child.Mirror, next, child.Key, depth + 1, screen, template);
            Render(context, child, next, grandchildren, depth + 1, screen);
        }
        return children;
    }

    private static void Render(ScriptableRenderContext context, Child child, in MirrorView view, List<Child> children, int depth, Camera screen)
    {
        nested++;
        Mirror_2DandOculus mirror = child.Mirror;
        Camera camera = SetUpCamera(depth, mirror, view, screen);
        camera.targetTexture = child.Texture;
        NestedViews.Seen(child.Key, camera);

        SetCurrent(mirror, camera, view, children);
        try
        {
            Apply(children);
            using (CameraOcclusionCut.Suspend())
            using (OverdrawFaceCameraUtility.BeginMirrorCapture(context, camera, screen, false))
            {
                // Two reflections turn the triangles back the right way.
                GL.invertCulling = depth % 2 == 1;
#pragma warning disable CS0618 // The game uses it too, and it raises no camera events.
                UniversalRenderPipeline.RenderSingleCamera(context, camera);
#pragma warning restore CS0618
            }
        }
        finally
        {
            GL.invertCulling = false;
            camera.targetTexture = null;
            Restore(children);
            Release(children);
            current = null;
            currentCamera = null;
            currentChildren = null;
        }
    }

    /// <summary>A camera for what is seen through a mirror. One for each depth, from 2, and below 0 for StencilMirror.</summary>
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
        camera.GetUniversalAdditionalCameraData().renderShadows = !(bool)noShadows.GetValue(mirror);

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
        // Like the game's mirror cameras.
        UniversalAdditionalCameraData data = camera.GetUniversalAdditionalCameraData();
        data.renderPostProcessing = false;
        data.requiresDepthOption = CameraOverrideOption.Off;
        data.requiresColorOption = CameraOverrideOption.Off;
        data.antialiasing = AntialiasingMode.None;
        data.stopNaN = false;
        data.dithering = false;
        return cameras[id] = camera;
    }

    // ---- What the mirrors in a view look like ----

    private static void Apply(List<Child> children)
    {
        block ??= new MaterialPropertyBlock();
        foreach (Child child in children)
        {
            Renderer renderer = child.Renderer;
            // One without a reflection can stay as it is if the game shows it as off already.
            if (child.Applied || renderer == null || (child.Texture == null && IsReplaced(child.Mirror)))
                continue;
            child.Applied = true;
            child.WasEnabled = renderer.enabled;
            child.Material = renderer.sharedMaterial;
            renderer.GetPropertyBlock(child.Block);
            // The game shows another object in place of a mirror that is off.
            child.Replacement.Clear();
            if (IsReplaced(child.Mirror))
            {
                ((GameObject)offReplacement.GetValue(child.Mirror)).GetComponentsInChildren(renderers);
                foreach (Renderer other in renderers)
                    if (HiddenRenderers.Cover(other, out bool wasOff))
                        child.Replacement.Add((other, wasOff));
                renderers.Clear();
            }
            if (child.Texture == null && (Material)offMaterial.GetValue(child.Mirror) is Material off && off != null)
            {
                renderer.SetPropertyBlock(null);
                renderer.sharedMaterial = off;
                continue;
            }
            block.Clear();
            block.SetTexture(MainTex, child.Texture != null ? child.Texture : Black());
            renderer.SetPropertyBlock(block);
            renderer.sharedMaterial = (Material)onMaterial.GetValue(child.Mirror);
            renderer.enabled = true;
        }
    }

    /// <summary>Whether the game shows another object in place of this mirror when it is off, not just another material.</summary>
    public static bool HasReplacement(Mirror_2DandOculus mirror)
    {
        GameObject replacement = (GameObject)offReplacement.GetValue(mirror);
        return (Material)offMaterial.GetValue(mirror) == null && replacement != null && replacement != mirror.gameObject;
    }

    /// <summary>Where a mirror that is off can be seen: in front of what the game shows in its place, if anything.</summary>
    public static Vector3[] InFrontOfReplacement(Mirror_2DandOculus mirror, Vector3[] at)
    {
        const float lift = 0.02f; // metres
        return HasReplacement(mirror) ? Array.ConvertAll(at, corner => corner + (NormalOf(mirror) * lift)) : at;
    }

    /// <summary>Whether the game shows another object where this mirror is.</summary>
    public static bool IsReplaced(Mirror_2DandOculus mirror)
    {
        GameObject replacement = (GameObject)offReplacement.GetValue(mirror);
        return !((Renderer)mirrorRenderer.GetValue(mirror)).enabled && replacement != null && replacement != mirror.gameObject && replacement.activeInHierarchy;
    }

    private static void Restore(List<Child> children)
    {
        foreach (Child child in children)
        {
            if (!child.Applied)
                continue;
            child.Applied = false;
            foreach ((Renderer other, bool wasOff) in child.Replacement)
                HiddenRenderers.Uncover(other, wasOff);
            child.Replacement.Clear();
            if (child.Renderer == null)
                continue;
            child.Renderer.sharedMaterial = child.Material;
            child.Renderer.SetPropertyBlock(child.Block);
            child.Renderer.enabled = child.WasEnabled;
        }
    }

    private static void Release(List<Child> children)
    {
        foreach (Child child in children)
        {
            if (child.Texture != null)
                RenderTexture.ReleaseTemporary(child.Texture);
            child.Texture = null;
            child.Mirror = null;
            child.Renderer = null;
            child.Material = null;
            spare.Push(child);
        }
        children.Clear();
    }

    private static Texture2D Black()
    {
        if (black != null)
            return black;
        black = new Texture2D(1, 1, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
        black.SetPixel(0, 0, Color.black);
        black.Apply();
        return black;
    }

    private static void FillBlack(ScriptableRenderContext context, RenderTexture target)
    {
        CommandBuffer commands = CommandBufferPool.Get("Black mirror");
        commands.SetRenderTarget(target);
        commands.ClearRenderTarget(true, true, Color.black);
        context.ExecuteCommandBuffer(commands);
        CommandBufferPool.Release(commands);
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
    private static float DistanceOf(Mirror_2DandOculus mirror)
    {
        float distance = (float)cullDistance.GetValue(mirror);
        return distance > 0 ? Math.Max(distance, LeastDistance) : 0;
    }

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
        if (distance > 0 && viewer.Plane != Vector4.zero)
            distance += Vector3.Distance(viewer.Eye, (at[0] + at[2]) / 2);
        return MirrorMath.Through(viewer, PlaneOf(mirror, viewer.Eye), window, outline, MirrorMath.Cone(viewer.Eye, at), distance);
    }

    public static bool Find(in MirrorView viewer, Mirror_2DandOculus mirror, out Sighting sighting)
    {
        sighting = default;
        if (mirror == null)
            return false;
        Renderer renderer = (Renderer)mirrorRenderer.GetValue(mirror);
        float share = See(viewer, mirror, renderer, out Vector4 window, out Vector4[] outline);
        sighting = new Sighting { Mirror = mirror, Renderer = renderer, Window = window, Outline = outline, Corners = (Vector3[])corners.Clone(), Share = share };
        return share > 0;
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
                && Find(view, mirror, out Sighting sighting))
                found.Add(sighting);
        }
        return found;
    }

    // Not more than it really is, so that no mirror is missed that Unity draws.
    private static float NearestDepth(in MirrorView view, in Bounds bounds) =>
        -Vector4.Dot(view.View.GetRow(2), new Vector4(bounds.center.x, bounds.center.y, bounds.center.z, 1)) - bounds.extents.magnitude;

    /// <summary>The layers that a mirror shows.</summary>
    public static int MaskOf(Mirror_2DandOculus mirror) => (int)layerMask.GetValue(mirror);

    // ---- Which mirrors are hidden behind something ----

    private static Request NewRequest(bool nested)
    {
        Request request = spareRequests.Count > 0 ? spareRequests.Pop() : new Request();
        request.Nested = nested;
        return request;
    }

    private static object AddBoxes(DepthTests.BoxList boxes, ref RenderingData renderingData)
    {
        if (!Active || mainBoxes.Count == 0)
            return null;
        Request request = NewRequest(nested: false);
        foreach ((long key, Bounds bounds) in mainBoxes)
            if (boxes.Add(bounds.center, bounds.extents))
                request.Keys.Add(key);
        return request;
    }

    /// <summary>The mirrors inside the one being rendered, against the depth buffer of that view.</summary>
    private sealed class NestedTestPass : ScriptableRenderPass
    {
        public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
        {
            if (!Active || current == null || renderingData.cameraData.camera != currentCamera)
                return;
            Request request = NewRequest(nested: true);
            nestedBounds.Clear();
            foreach (Child child in currentChildren)
            {
                if (child.Renderer == null)
                    continue;
                request.Keys.Add(child.Key);
                nestedBounds.Add(child.Renderer.bounds);
            }
            DepthTests.TestOther(context, ref renderingData.cameraData, tester, request, nestedBounds);
        }
    }

    private static void Receive(object given, DepthTests.Test test, uint[] results, int start)
    {
        Request request = (Request)given;
        if (test != null)
            foreach (long key in request.Keys)
            {
                uint result = results[start++];
                uint state = result & 3;
                // Off screen says nothing about what is in front of it.
                if (request.Nested)
                    SetTested(key, state != DepthTests.Occluded);
                else if (state is DepthTests.OnScreen or DepthTests.Occluded)
                    SetTested(key, state == DepthTests.OnScreen || (result & DepthTests.Tiny) != 0);
            }
        request.Keys.Clear();
        spareRequests.Push(request);
    }

    private static void SetTested(long key, bool visible)
    {
        float now = Time.unscaledTime;
        float seen = visible ? now : lastSeen.TryGetValue(key, out (float Seen, float Tested) last) ? last.Seen : float.MinValue;
        lastSeen[key] = (seen, now);
    }

    // Not tested, or not for a while because it was out of view, counts as visible.
    private static bool MayBeVisible(long key) => !lastSeen.TryGetValue(key, out (float Seen, float Tested) last)
        || Time.unscaledTime - last.Tested > VisibleHold || Time.unscaledTime - last.Seen < VisibleHold;

    public static string DescribeAndReset(int frames)
    {
        string text = direct + nested + blackened == 0 ? "no textures" : $"{(float)direct / frames:0.0} + {(float)nested / frames:0.0} nested views/frame, up to {deepest} deep, {(float)blackened / frames:0.0} black/frame, {100 * shares / Math.Max(1, direct + nested):0.0}% of the screen each";
        text = $"{text}, {StencilMirror.DescribeAndReset(frames)}";
        ResetCounts();
        return text;
    }

    public static void ResetCounts()
    {
        direct = nested = blackened = deepest = 0;
        shares = 0;
        StencilMirror.ResetCounts();
    }
}
