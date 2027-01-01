using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using CRC3D3_EngineTweaks.Common;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace CRC3D3_EngineTweaks.Mirrors;

/// <summary>
/// Draws the mirrors straight into the main camera's image instead of textures. Once the main camera has its opaque
/// objects and its sky, the visible part of a mirror's mesh is written to the stencil, the reflection is drawn where it is, and the
/// depth of the mirror's surface is put back. So nothing hidden behind something in front of the mirror is ever shaded.
///
/// Mirrors seen in a mirror are drawn the same way, before its transparent objects. Each depth has a stencil value of
/// its own. Mirrors with the same depth share one, because each is finished before the next begins. All views are culled
/// before the first is drawn, so that they can share one list of lights.
///
/// The last step also darkens the reflection where one looks straight at the mirror, because real ones reflect less there.
/// In mirrors in mirrors that adds up.
///
/// All views use the main camera's shadow maps: they are still bound, so there is nothing to do for them here.
/// </summary>
internal static class StencilMirror
{
    // After the sky, before the image is copied for the transparent objects.
    private const RenderPassEvent When = RenderPassEvent.BeforeRenderingSkybox + 1;
    private const int RectangleMargin = 1; // pixels around a mirror
    private const float SkyStep = 65536; // how much farther each sky is than the one around it, about 0.6 % of its depth

    private const int OutlineLevels = 2; // deeper than this, outlines are thinner than a quarter of a pixel
    private const float NoNearPlane = 1e9f;

    private delegate void SetCameraFunction(ScriptableRenderer renderer, CommandBuffer commands, ref CameraData cameraData);

    private static readonly int occlusionCut = Shader.PropertyToID("_OcclusionCutEnable");
    private static readonly int faceOverdraw = Shader.PropertyToID("_FaceOverdrawSystemActive");
    private static readonly int hairMask = Shader.PropertyToID("_HairOwnerMaskEnabled");
    private static readonly int passData = Shader.PropertyToID("_DrawObjectPassData");
    private static readonly int alphaToMask = Shader.PropertyToID("_AlphaToMaskAvailable");
    private static readonly int projectionParams = Shader.PropertyToID("_ProjectionParams");
    private static readonly int[] viewDependent = [occlusionCut, faceOverdraw, hairMask];
    private static readonly float[] mainValues = new float[viewDependent.Length]; // of these, to be put back
    private static bool mainHidden;
    private static int openNames; // of the commands that have run, for after an error
    private static readonly List<ShaderTagId> litTags = [new("SRPDefaultUnlit"), new("UniversalForward"), new("UniversalForwardOnly")];

    /// <summary>Mirrors in the main camera's view, to count how much of each can be seen. Those that are drawn are counted then.</summary>
    public static readonly List<Mirror_2DandOculus> InView = [];

    private static Feature self;
    private static MirrorPass pass;
    private static PixelCounter counter;
    private static SetCameraFunction setCamera, setClipPlanes, setBillboards;
    private static AccessTools.StructFieldRef<CameraData, Matrix4x4> viewOf, projectionOf, jitterOf;

    // The mirrors that are on in this frame. What is drawn for them is in MirrorTree, from the first one on that the
    // game asks for until the main camera has drawn them.
    private static HashSet<Mirror_2DandOculus> chosen;
    private static int frame;
    private static bool planned;

    private static readonly Stopwatch cpu = new();
    private static int drawn, skipped, deepest;

    /// <summary>The share of the light that a mirror reflects straight on. 1: all of it, at every angle.</summary>
    public static float Reflectivity = 1;

    /// <summary>Throws if this is not possible.</summary>
    public static void Install(Feature owner)
    {
        self = owner;
        counter ??= new PixelCounter();
        // What URP calls for a camera that draws into the target of another.
        setCamera = CameraFunction("SetPerCameraShaderVariables");
        setClipPlanes = CameraFunction("SetPerCameraClippingPlaneProperties");
        setBillboards = CameraFunction("SetPerCameraBillboardProperties");
        viewOf = AccessTools.StructFieldRefAccess<CameraData, Matrix4x4>("m_ViewMatrix");
        projectionOf = AccessTools.StructFieldRefAccess<CameraData, Matrix4x4>("m_ProjectionMatrix");
        jitterOf = AccessTools.StructFieldRefAccess<CameraData, Matrix4x4>("m_JitterMatrix");
        RendererParts.Prepare();
        MirrorLights.Prepare();
        pass = new MirrorPass { renderPassEvent = When };
    }

    private static SetCameraFunction CameraFunction(string name)
    {
        MethodInfo method = Require.Method(typeof(ScriptableRenderer), name, typeof(CommandBuffer), typeof(CameraData).MakeByRefType());
        return (SetCameraFunction)Delegate.CreateDelegate(typeof(SetCameraFunction), method);
    }

    private static void Fail(string reason)
    {
        MirrorTree.Clear();
        self.Fail(reason);
    }

    // ---- Which mirrors ----

    /// <summary>Before any camera renders: the mirrors that are on.</summary>
    public static void Choose(HashSet<Mirror_2DandOculus> mirrors)
    {
        chosen = mirrors;
        frame = Time.frameCount;
        planned = false;
        MirrorTree.Clear();
    }

    public static void Uninstall()
    {
        InView.Clear();
        Choose(null);
    }

    /// <summary>What was visible of each mirror a few frames ago. Before the mirrors of this frame are chosen.</summary>
    public static void TakeCounts()
    {
        while (counter.Take(out long key, out int pixels))
        {
            MirrorTree.SetCount(key, pixels);
            MirrorViews.SetCount(key, pixels);
        }
    }

    /// <summary>The main camera is somewhere else, so the counts that are still on their way mean nothing.</summary>
    public static void ForgetCounts() => counter.Forget();

    /// <summary>
    /// Asked for each mirror right before the game renders its texture for the main camera. If it returns true the main
    /// camera draws this mirror later on.
    /// </summary>
    public static bool Take(Mirror_2DandOculus mirror, Camera screen)
    {
        if (chosen == null || frame != Time.frameCount)
            return false;
        if (!planned)
        {
            planned = true;
            cpu.Start();
            try
            {
                Plan(screen);
            }
            catch (Exception exception)
            {
                Fail(exception.ToString());
            }
            cpu.Stop();
        }
        return MirrorTree.Roots.Exists(root => root.Mirror == mirror);
    }

    private static void Plan(Camera screen)
    {
        using DebugTools.Zone zone = new("EngineTweaks.Mirrors.Plan");
        if (!Native.CreateObjects())
        {
            Fail("could not create the Direct3D objects");
            return;
        }
        MirrorTree.Build(screen, chosen);
    }

    /// <summary>Right before Unity culls for the main camera.</summary>
    public static void BeforeMain(ref CameraData cameraData)
    {
        GpuTimer.Mirrors.Collect();
        if ((MirrorTree.Roots.Count == 0 && InView.Count == 0) || frame != Time.frameCount)
            return;
        if (!Native.CreateObjects())
        {
            Fail("could not create the Direct3D objects");
            return;
        }
        cpu.Start();
        MirrorViews.SwitchOff();
        MirrorViews.HideSurfaces(MirrorTree.Roots);
        cpu.Stop();
        cameraData.renderer.EnqueuePass(pass);
    }

    // ---- Drawing ----

    private sealed class MirrorPass : ScriptableRenderPass
    {
        public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
        {
            if (MirrorTree.Roots.Count == 0 && InView.Count == 0)
                return;
            // Without a view there is no time of ours to tell apart.
            bool drawsViews = MirrorTree.Drawn.Count > 0;
            if (drawsViews)
                DebugTools.SubmitApart(context, renderingData.cameraData.renderer, "Unity.Submit, before the mirrors");
            cpu.Start();
            CommandBuffer commands = CommandBufferPool.Get("Mirrors");
            try
            {
                Draw(context, commands, ref renderingData);
                drawn += MirrorTree.Drawn.Count;
                skipped += MirrorTree.Skipped;
                foreach (MirrorNode node in MirrorTree.Drawn)
                    deepest = Math.Max(deepest, node.ShownDepth);
            }
            catch (Exception exception)
            {
                Fail(exception.ToString());
                // Some of the commands may have run already, so all that they could have changed is put back.
                commands.Clear();
                DebugTools.EndOpen(commands, openNames);
                commands.DisableScissorRect();
                commands.SetGlobalDepthBias(0, 0);
            }
            Finish(commands, ref renderingData.cameraData);
            Flush(context, commands);
            CommandBufferPool.Release(commands);
            cpu.Stop();
            if (drawsViews)
                DebugTools.SubmitApart(context, renderingData.cameraData.renderer, "EngineTweaks.Mirrors.UnitySubmit");
            // If the main camera renders again, its mirrors are chosen again.
            MirrorTree.Clear();
            InView.Clear();
        }
    }

    private static void Draw(ScriptableRenderContext context, CommandBuffer commands, ref RenderingData main)
    {
        using DebugTools.Zone zone = new("EngineTweaks.Mirrors.Record");
        ScriptableRenderer renderer = main.cameraData.renderer;
        GpuTimer.Mirrors.Mark(commands, true);
        PixelCounter.Collect(commands);
        MirrorViews.ShowSurfaces(); // the main camera's culling is done
        SetView(commands, renderer, ref main.cameraData, 0);
        StoreDepth(commands, MirrorTree.Roots);
        DebugTools.Begin(commands, "EngineTweaks.Mirrors.CountHidden");
        foreach (Mirror_2DandOculus mirror in InView)
            if (mirror != null && !MirrorTree.Roots.Exists(root => root.Drawn && root.Mirror == mirror))
                DrawCounted(commands, main.cameraData, mirror, MirrorStep.Count, mirror.GetInstanceID());
        DebugTools.End(commands);
        if (MirrorTree.Drawn.Count == 0)
            return;

        MirrorLights.Begin(main.lightData);
        foreach (MirrorNode node in MirrorTree.Drawn)
            Cull(context, node, main);
        MirrorViews.ShowSurfaces();
        MirrorLights.Upload(commands, renderer);

        HideMain(commands, main.cameraData);
        MirrorShader.SetReflectivity(commands, Reflectivity);
        DrawReflections(context, commands, MirrorTree.Roots, ref main, 0);
    }

    // What the shaders know about the main camera's view and must not use in a mirror.
    private static void HideMain(CommandBuffer commands, in CameraData main)
    {
        for (int i = 0; i < viewDependent.Length; i++)
        {
            mainValues[i] = Shader.GetGlobalFloat(viewDependent[i]);
            commands.SetGlobalFloat(viewDependent[i], 0);
        }
        RenderTextureDescriptor size = main.cameraTargetDescriptor;
        DecalTextures.HideDecals(commands, main.renderer, size.width, size.height);
        // Last: after an error above, none of these commands ever run.
        mainHidden = true;
    }

    private static void ShowMain(CommandBuffer commands, ScriptableRenderer renderer)
    {
        if (!mainHidden)
            return;
        mainHidden = false;
        for (int i = 0; i < viewDependent.Length; i++)
            commands.SetGlobalFloat(viewDependent[i], mainValues[i]);
        DecalTextures.ShowDecals(commands, renderer);
    }

    // Also after an error: the rest of the frame is the game's.
    private static void Finish(CommandBuffer commands, ref CameraData main)
    {
        ShowMain(commands, main.renderer);
        GpuTimer.Mirrors.Mark(commands, false);
        commands.SetInvertCulling(false);
        SetCamera(commands, main.renderer, ref main);
    }

    // The main camera has been culled already.
    private static void Cull(ScriptableRenderContext context, MirrorNode node, in RenderingData main)
    {
        using DebugTools.Zone zone = new("EngineTweaks.Mirrors.Cull");
        Camera screen = main.cameraData.camera;
        Camera camera = MirrorViews.SetUpCamera(node.Index, node.Mirror, node.View, screen);
        camera.targetTexture = screen.targetTexture; // for its size
        camera.cullingMatrix = MirrorMath.Cropped(node.View);
        node.Camera = camera;
        node.Data = main;
        ref CameraData cameraData = ref node.Data.cameraData;
        cameraData.camera = camera;
        cameraData.worldSpaceCameraPos = node.View.Eye;
        cameraData.maxShadowDistance = 0; // No shadow maps for this view, so no culling for them.
        viewOf(ref cameraData) = node.View.View;
        projectionOf(ref cameraData) = camera.projectionMatrix;
        jitterOf(ref cameraData) = Matrix4x4.identity;

        // The game registers the mirrors in the main camera's view itself.
        if (node.Depth > 1)
            NestedViews.Seen(node.Key, camera);
        MirrorViews.HideSurfaces(node.Children, node.Mirror);
        if (!camera.TryGetCullingParameters(out ScriptableCullingParameters parameters))
            throw new InvalidOperationException("no culling parameters for a mirror's camera");
        cameraData.renderer.SetupCullingParameters(ref parameters, ref cameraData);
        SetPlanes(ref parameters, node.View);
        using (new DebugTools.Zone("EngineTweaks.Mirrors.UnityCull"))
            node.Data.cullResults = context.Cull(ref parameters);
        MirrorLights.Add(cameraData.renderer, ref node.Data);
    }

    // Around the mirror's visible part, and only what is in front of the mirror. A matrix can't have that shape: its near
    // plane would tilt the far plane too, and it always has four sides.
    private static void SetPlanes(ref ScriptableCullingParameters parameters, in MirrorView view)
    {
        Span<Vector4> planes = stackalloc Vector4[MirrorMath.MaxPlanes];
        int count = MirrorMath.CullingPlanes(view, planes);
        parameters.cullingPlaneCount = count;
        for (int i = 0; i < count; i++)
            parameters.SetCullingPlane(i, new Plane { normal = planes[i], distance = planes[i].w });
    }

    private static bool HasSky(Camera camera) => camera.clearFlags == CameraClearFlags.Skybox && RenderSettings.skybox != null;

    // Nothing else has drawn these surfaces, and one mirror can be in front of another. So all of them come before anything
    // is counted or drawn in a view.
    private static void StoreDepth(CommandBuffer commands, List<MirrorNode> mirrors)
    {
        foreach (MirrorNode mirror in mirrors)
            if (mirror.Drawn)
                MirrorShader.Draw(commands, mirror.Mirror, MirrorStep.DepthPrepass);
    }

    private static void DrawCounted(CommandBuffer commands, in CameraData view, Mirror_2DandOculus mirror, MirrorStep step, long key)
    {
        counter.Begin(commands, key, view.cameraTargetDescriptor.msaaSamples);
        MirrorShader.Draw(commands, mirror, step);
        PixelCounter.End(commands);
    }

    // After StoreDepth, in the view that it has set, and leaves that set. Depth is that of the view, 0 for the main camera's.
    private static void DrawReflections(ScriptableRenderContext context, CommandBuffer commands, List<MirrorNode> mirrors, ref RenderingData view, int depth)
    {
        ScriptableRenderer renderer = view.cameraData.renderer;
        Color background = view.cameraData.camera.backgroundColor.linear;
        background.a = 1;
        foreach (MirrorNode mirror in mirrors)
        {
            if (!mirror.Drawn)
                continue;
            if (DebugTools.HasNames)
                DebugTools.Begin(commands, $"EngineTweaks.Mirrors.View {mirror.Mirror.name}, depth {mirror.ShownDepth}");
            MirrorShader.SetBackground(commands, background);
            DrawCounted(commands, view.cameraData, mirror.Mirror, MirrorStep.Enter, mirror.Key);
            MirrorShader.Draw(commands, mirror.Mirror, MirrorStep.Clear);
            DrawContents(context, commands, mirror);
            SetView(commands, renderer, ref view.cameraData, depth);
            MirrorShader.Draw(commands, mirror.Mirror, MirrorStep.Restore);
            DebugTools.End(commands);
        }
    }

    private static void DrawContents(ScriptableRenderContext context, CommandBuffer commands, MirrorNode node)
    {
        ref RenderingData data = ref node.Data;
        ScriptableRenderer renderer = data.cameraData.renderer;
        RendererParts parts = RendererParts.Of(renderer);
        DebugTools.Begin(commands, "EngineTweaks.Mirrors.OpaqueAndSky");
        SetView(commands, renderer, ref data.cameraData, node.Depth);
        commands.SetGlobalVector(passData, new Vector4(0, 0, 0, 1));
        commands.SetGlobalFloat(alphaToMask, data.cameraData.cameraTargetDescriptor.msaaSamples > 1 ? 1 : 0);
        LimitToMirror(commands, node);
        Flush(context, commands);
        SortingCriteria opaqueOrder = data.cameraData.defaultOpaqueSortFlags;
        DrawObjects(context, node, litTags, opaqueOrder, parts.Opaque);
        if (node.Depth <= OutlineLevels)
            DrawOutlines(context, commands, node, parts, opaqueOrder, ofTransparent: false);

        if (HasSky(node.Camera))
        {
            commands.SetInvertCulling(node.Depth % 2 == 1);
            // Unity's sky ignores the stencil and has almost the same depth in all views, whatever the projection. The sky
            // around the mirror is already there. This one is farther, so it only shows in the mirror, which is empty.
            commands.SetGlobalDepthBias(node.Depth * SkyStep, 0);
            // Not the tilted projection, which would cut into the sky.
            commands.DrawRendererList(context.CreateSkyboxRendererList(node.Camera, node.View.Projection, node.View.View));
            commands.SetGlobalDepthBias(0, 0);
        }
        commands.DisableScissorRect();
        DebugTools.End(commands);

        SetView(commands, renderer, ref data.cameraData, node.Depth); // the sky has its own
        StoreDepth(commands, node.Children);
        foreach (MirrorNode child in node.Children)
            if (!child.Drawn)
                DrawCounted(commands, data.cameraData, child.Mirror, MirrorStep.Count, child.Key);
        DrawReflections(context, commands, node.Children, ref data, node.Depth);

        DebugTools.Begin(commands, "EngineTweaks.Mirrors.Transparent");
        commands.SetGlobalVector(passData, default);
        commands.SetGlobalFloat(alphaToMask, 0);
        LimitToMirror(commands, node);
        Flush(context, commands);
        // At every depth: these are also the back sides of hair.
        DrawOutlines(context, commands, node, parts, SortingCriteria.CommonTransparent, ofTransparent: true);
        DrawObjects(context, node, litTags, SortingCriteria.CommonTransparent, parts.Transparent);
        commands.DisableScissorRect();
        DebugTools.End(commands);
    }

    // The shader takes the distance from the near plane as the width, up to a limit that is reached after 70 cm. In a mirror
    // that plane is tilted, and the width is 0. Without one it is always at the limit.
    private static void DrawOutlines(ScriptableRenderContext context, CommandBuffer commands, MirrorNode node, RendererParts parts, SortingCriteria order, bool ofTransparent)
    {
        ref CameraData cameraData = ref node.Data.cameraData;
        bool hasWidth = node.Depth <= OutlineLevels;
        float flip = cameraData.IsCameraProjectionMatrixFlipped() ? -1 : 1, far = cameraData.camera.farClipPlane;
        if (hasWidth)
        {
            commands.SetGlobalVector(projectionParams, new Vector4(flip, NoNearPlane, far, 1 / far));
            Flush(context, commands);
        }
        foreach ((List<ShaderTagId> tags, FilteringSettings filter, bool transparent) in parts.Outlines)
            if (transparent == ofTransparent)
                DrawObjects(context, node, tags, order, filter);
        if (!hasWidth)
            return;
        commands.SetGlobalVector(projectionParams, new Vector4(flip, cameraData.camera.nearClipPlane, far, 1 / far));
        Flush(context, commands);
    }

    // Depth: of the view, 0 for the main camera's. Two reflections turn the triangles back the right way.
    private static void SetView(CommandBuffer commands, ScriptableRenderer renderer, ref CameraData cameraData, int depth)
    {
        commands.SetInvertCulling(depth % 2 == 1);
        MirrorShader.SetDepth(commands, depth);
        SetCamera(commands, renderer, ref cameraData);
    }

    private static void SetCamera(CommandBuffer commands, ScriptableRenderer renderer, ref CameraData cameraData)
    {
        setCamera(renderer, commands, ref cameraData);
        setClipPlanes(renderer, commands, ref cameraData);
        setBillboards(renderer, commands, ref cameraData);
    }

    private static void Flush(ScriptableRenderContext context, CommandBuffer commands)
    {
        context.ExecuteCommandBuffer(commands);
        commands.Clear();
        openNames = DebugTools.OpenNames;
    }

    private static void DrawObjects(ScriptableRenderContext context, MirrorNode node, List<ShaderTagId> tags, SortingCriteria order, FilteringSettings filter)
    {
        DrawingSettings settings = RenderingUtils.CreateDrawingSettings(tags, ref node.Data, order);
        RenderStateBlock stencilEqual = new(RenderStateMask.Stencil)
        {
            stencilReference = MirrorShader.StencilAtDepth(node.Depth),
            stencilState = new StencilState(true, 0xFF, 0, CompareFunction.Equal, StencilOp.Keep, StencilOp.Keep, StencilOp.Keep),
        };
        context.DrawRenderers(node.Data.cullResults, ref settings, ref filter, ref stencilEqual);
    }

    // The stencil alone gives the right picture, but the graphics card still shades most of what lies outside a mirror in
    // a mirror. Until DisableScissorRect.
    private static void LimitToMirror(CommandBuffer commands, MirrorNode node)
    {
        if (!CanLimit(node.Data.cameraData))
            return;
        Vector4 area = PixelsOf(node.View.Window, node.Data.cameraData, RectangleMargin);
        commands.EnableScissorRect(Rect.MinMaxRect(area.x, area.y, area.z, area.w));
    }

    // Unity draws into textures upside down, so rows count from the bottom of the screen, as in a window. Should it ever
    // draw the right way up, there is no limit.
    private static bool CanLimit(in CameraData cameraData)
    {
        CameraData copy = cameraData;
        return copy.GetGPUProjectionMatrix().m11 < 0;
    }

    private static Vector4 PixelsOf(Vector4 window, in CameraData cameraData, int margin)
    {
        RenderTextureDescriptor size = cameraData.cameraTargetDescriptor;
        return MirrorMath.Pixels(window, size.width, size.height, margin);
    }

    /// <summary>Milliseconds since the last reset.</summary>
    public static double CpuTime => cpu.Elapsed.TotalMilliseconds;

    public static string Describe(int frames) =>
        $"in the image {(float)drawn / frames:0.0} views/frame, max depth {deepest}, {(float)skipped / frames:0.0} switched off/frame";

    public static void ResetCounts()
    {
        drawn = skipped = deepest = 0;
        cpu.Reset();
    }

    // ---- What the main camera's renderer draws ----

    private sealed class RendererParts
    {
        private static FieldInfo opaquePass, transparentPass, filtering;
        private static PropertyInfo features;
        private static ScriptableRenderer owner;
        private static RendererParts current;

        public FilteringSettings Opaque, Transparent;
        public readonly List<(List<ShaderTagId> Tags, FilteringSettings Filter, bool Transparent)> Outlines = [];

        public static void Prepare()
        {
            opaquePass = AccessTools.Field(typeof(UniversalRenderer), "m_RenderOpaqueForwardPass") ?? throw new MissingFieldException("m_RenderOpaqueForwardPass");
            transparentPass = AccessTools.Field(typeof(UniversalRenderer), "m_RenderTransparentForwardPass") ?? throw new MissingFieldException("m_RenderTransparentForwardPass");
            filtering = AccessTools.Field(opaquePass.FieldType, "m_FilteringSettings") ?? throw new MissingFieldException("m_FilteringSettings");
            features = AccessTools.Property(typeof(ScriptableRenderer), "rendererFeatures") ?? throw new MissingMemberException("rendererFeatures");
        }

        public static RendererParts Of(ScriptableRenderer renderer)
        {
            if (owner == renderer)
                return current;
            RendererParts parts = new()
            {
                Opaque = (FilteringSettings)filtering.GetValue(opaquePass.GetValue(renderer)),
                Transparent = (FilteringSettings)filtering.GetValue(transparentPass.GetValue(renderer)),
            };
            foreach (ScriptableRendererFeature feature in (List<ScriptableRendererFeature>)features.GetValue(renderer))
            {
                if (feature is not OutlineRenderObjectsFeature outline || !outline.isActive || outline.settings.passNames is not { Length: > 0 } names)
                    continue;
                bool transparent = outline.settings.renderQueueType == OutlineRenderObjectsFeature.OutlineQueueType.Transparent;
                FilteringSettings filter = new(transparent ? RenderQueueRange.transparent : RenderQueueRange.opaque, outline.settings.layerMask, OutlineRenderObjectsFeature.k_OutlineBit);
                parts.Outlines.Add(([.. Array.ConvertAll(names, name => new ShaderTagId(name))], filter, transparent));
            }
            owner = renderer;
            return current = parts;
        }
    }
}
