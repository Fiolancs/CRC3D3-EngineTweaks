using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using CRC3D_RenderOptimize.Common;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace CRC3D_RenderOptimize.Mirrors;

/// <summary>
/// Draws the mirrors straight into the main camera's image instead of textures. Once the main camera has its opaque
/// objects and its sky, the visible part of a mirror's mesh is marked in the stencil, the reflection is drawn where the mark is, and the
/// depth of the mirror's surface is put back. So nothing hidden behind something in front of the mirror is ever shaded.
///
/// Mirrors seen in a mirror are drawn the same way, before its transparent objects. Each depth has a mark of
/// its own. Mirrors with the same depth share one, because each is finished before the next begins. All views are culled
/// before the first is drawn, so that they can share one list of lights.
///
/// The mirror's surface can have a texture of its own that tints the reflection. The game's shader draws it flat into
/// a small texture, and the last step multiplies by that. It also darkens the reflection where one looks straight at the
/// mirror, because real ones reflect less there. In mirrors in mirrors that adds up.
///
/// All views use the main camera's shadow maps: they are still bound, so there is nothing to do for them here.
/// </summary>
internal static unsafe class StencilMirror
{
    // After the sky, before the image is copied for the transparent objects.
    private const RenderPassEvent When = RenderPassEvent.BeforeRenderingSkybox + 1;
    private const int TintSize = 1024;
    private const int RectangleMargin = 1; // pixels around a mirror
    private const float SkyStep = 65536; // how much farther each sky is than the one around it, about 0.6 % of its depth

    private const int OutlineLevels = 2; // deeper than this, outlines are thinner than a quarter of a pixel
    private const float NoNearPlane = 1e9f;

    // Same as in mirror.cpp, which explains them.
    private enum Step { Mark, Clear, Restore, Paint, Count }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DrawFunction(int mesh, Matrix4x4* toClip, Matrix4x4* toEye, Vector4* area, float height, Color* color, Step step, int depth, int counter, long key, IntPtr tint, float reflectivity);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr CreateTintFunction(IntPtr texture);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ReleaseTintFunction(IntPtr view);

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
    private static readonly List<ShaderTagId> litTags = [new("SRPDefaultUnlit"), new("UniversalForward"), new("UniversalForwardOnly")];

    /// <summary>Mirrors in the main camera's view, to count how much of each can be seen. Those that are drawn are counted then.</summary>
    public static readonly List<Mirror_2DandOculus> InView = [];

    private static Feature self;
    private static MirrorPass pass;
    private static PixelCounter counter;
    private static DrawFunction draw;
    private static CreateTintFunction createTint;
    private static ReleaseTintFunction releaseTint;
    private static Native.GetIntFunction takeError;
    private static SetCameraFunction setCamera, setClipPlanes, setBillboards;
    private static AccessTools.StructFieldRef<CameraData, Matrix4x4> viewOf, projectionOf, jitterOf;

    // The mirrors that are on in this frame. What is drawn for them is in MirrorTree, from the first one on that the
    // game asks for until the main camera has drawn them.
    private static HashSet<Mirror_2DandOculus> chosen;
    private static int frame;
    private static bool planned;

    // One target for each mirror of a frame that has a tint. Used again in the next frame, for whichever mirror.
    private static readonly List<(RenderTexture Texture, IntPtr View)> tintTargets = [];
    private static readonly Dictionary<Mirror_2DandOculus, IntPtr> tinted = []; // null: no tint
    private static int usedTints;
    private static MaterialPropertyBlock block;
    private static readonly Dictionary<Material, bool> tints = []; // whether a material has one

    private static readonly Stopwatch cpu = new();
    private static int drawn, skipped, deepest;

    /// <summary>The share of the light that a mirror reflects straight on. 1: all of it, at every angle.</summary>
    public static float Reflectivity = 1;

    /// <summary>Throws if this is not possible.</summary>
    public static void Install(Feature owner)
    {
        self = owner;
        counter ??= new PixelCounter();
        draw = Native.Load<DrawFunction>("MirrorDraw");
        MirrorMeshes.Prepare();
        createTint = Native.Load<CreateTintFunction>("MirrorCreateTint");
        releaseTint = Native.Load<ReleaseTintFunction>("MirrorReleaseTint");
        takeError = Native.Load<Native.GetIntFunction>("MirrorTakeError");
        takeError(); // one from before it was switched off says nothing about now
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
        MethodInfo method = AccessTools.DeclaredMethod(typeof(ScriptableRenderer), name, [typeof(CommandBuffer), typeof(CameraData).MakeByRefType()])
            ?? throw new MissingMethodException(nameof(ScriptableRenderer), name);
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
        MirrorMeshes.Clear();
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
    public static bool Take(ScriptableRenderContext context, Mirror_2DandOculus mirror, Camera screen)
    {
        if (chosen == null || frame != Time.frameCount)
            return false;
        if (!planned)
        {
            planned = true;
            cpu.Start();
            try
            {
                Plan(context, screen);
            }
            catch (Exception exception)
            {
                Fail(exception.ToString());
            }
            cpu.Stop();
        }
        return MirrorTree.Roots.Exists(root => root.Mirror == mirror);
    }

    private static void Plan(ScriptableRenderContext context, Camera screen)
    {
        using DebugTools.Zone zone = new("RenderOptimize.Mirrors.Plan");
        if (!Native.CreateObjects())
        {
            Fail("could not create the Direct3D objects");
            return;
        }
        MirrorTree.Build(screen, chosen);
        usedTints = 0;
        tinted.Clear();
        foreach (MirrorNode node in MirrorTree.Drawn)
            if (!tinted.ContainsKey(node.Mirror))
                tinted[node.Mirror] = DrawTint(context, node.Mirror, node.Corners);
    }

    // ---- The tint ----

    /// <summary>
    /// The mirror's surface as the game's shader draws it with a white reflection, from corner to corner. Returns
    /// null if it has no tint. Every frame, because it is cheap, rare, and the texture may still be loading.
    /// </summary>
    private static IntPtr DrawTint(ScriptableRenderContext context, Mirror_2DandOculus mirror, Vector3[] corners)
    {
        (Renderer renderer, Material material) = MirrorViews.SurfaceOf(mirror);
        if (material == null || !HasTint(material) || !renderer.TryGetComponent<MeshFilter>(out MeshFilter filter) || filter.sharedMesh == null)
            return IntPtr.Zero;
        (RenderTexture tint, IntPtr view) = NextTintTarget();
        if (view == IntPtr.Zero)
            return view;
        block ??= new MaterialPropertyBlock();
        block.SetTexture(MirrorViews.MainTex, Texture2D.whiteTexture);
        // From the world to the rectangle: (0, 0) at the first corner, (1, 1) at the opposite one, and the height above it.
        Vector3 right = corners[1] - corners[0], up = corners[3] - corners[0], normal = MirrorViews.NormalOf(mirror).normalized;
        Matrix4x4 toRectangle = new Matrix4x4(right, up, normal, new Vector4(corners[0].x, corners[0].y, corners[0].z, 1)).inverse;
        GpuTimer.Mirrors.Mark(context, true);
        CommandBuffer commands = CommandBufferPool.Get("Mirror tint");
        commands.SetRenderTarget(tint);
        commands.ClearRenderTarget(false, true, Color.white);
        commands.SetViewProjectionMatrices(toRectangle, Matrix4x4.Ortho(0, 1, 0, 1, -1, 1));
        // Cameras look at a left-handed world with a right-handed view. If this one does not, front is back.
        commands.SetInvertCulling(toRectangle.determinant > 0);
        // Static batching puts many objects into one mesh, in world space.
        bool batched = renderer.isPartOfStaticBatch;
        commands.DrawMesh(filter.sharedMesh, batched ? Matrix4x4.identity : renderer.localToWorldMatrix, material,
            batched ? ((MeshRenderer)renderer).subMeshStartIndex : 0, 0, block);
        commands.SetInvertCulling(false);
        commands.GenerateMips(tint);
        Flush(context, commands);
        CommandBufferPool.Release(commands);
        GpuTimer.Mirrors.Mark(context, false);
        return view;
    }

    // The game never changes a mirror's textures, except for the reflection, so once is enough. Without a tint
    // the shader takes a white texture.
    private static bool HasTint(Material material)
    {
        if (tints.TryGetValue(material, out bool known))
            return known;
        Texture surface = null;
        foreach (int id in material.GetTexturePropertyNameIDs())
            if (id != MirrorViews.MainTex && material.GetTexture(id) is Texture texture && texture != null && texture.name != "UnityWhite")
                surface = texture;
        Feature.Log.LogInfo($"Mirror material '{material.name}': {(surface != null ? $"tinted by '{surface.name}', {surface.width}x{surface.height}" : "no tint")}");
        return tints[material] = surface != null;
    }

    private static (RenderTexture Texture, IntPtr View) NextTintTarget()
    {
        int index = usedTints++;
        if (index == tintTargets.Count)
            tintTargets.Add(default);
        (RenderTexture texture, IntPtr view) = tintTargets[index];
        if (texture != null && texture.IsCreated() && view != IntPtr.Zero)
            return (texture, view);
        if (texture == null)
            texture = new RenderTexture(TintSize, TintSize, 0, UnityEngine.Experimental.Rendering.GraphicsFormat.R16G16B16A16_SFloat)
            {
                name = "Mirror tint",
                useMipMap = true,
                autoGenerateMips = false,
                hideFlags = HideFlags.HideAndDontSave,
            };
        // Unity can lose it, for example when the window changes to full screen.
        texture.Create();
        releaseTint(view);
        return tintTargets[index] = (texture, createTint(texture.GetNativeTexturePtr()));
    }

    /// <summary>Right before Unity culls for the main camera.</summary>
    public static void BeforeMain(ref CameraData cameraData)
    {
        GpuTimer.Mirrors.Collect();
        int error = takeError();
        if (error != 0)
        {
            Fail(error < 0 ? $"the depth buffer has no stencil, format {-error}" : $"Direct3D call failed at mirror.cpp:{error}");
            return;
        }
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
                    deepest = Math.Max(deepest, node.Depth);
            }
            catch (Exception exception)
            {
                Fail(exception.ToString());
                // Some of the commands may have run already, so all that they could have changed is put back.
                commands.Clear();
                commands.DisableScissorRect();
                commands.SetGlobalDepthBias(0, 0);
            }
            Finish(commands, ref renderingData.cameraData);
            Flush(context, commands);
            CommandBufferPool.Release(commands);
            cpu.Stop();
            if (drawsViews)
                DebugTools.SubmitApart(context, renderingData.cameraData.renderer, "RenderOptimize.Mirrors.UnitySubmit");
            // If the main camera renders again, its mirrors are chosen again.
            MirrorTree.Clear();
            InView.Clear();
        }
    }

    private static void Draw(ScriptableRenderContext context, CommandBuffer commands, ref RenderingData main)
    {
        using DebugTools.Zone zone = new("RenderOptimize.Mirrors.Record");
        ScriptableRenderer renderer = main.cameraData.renderer;
        GpuTimer.Mirrors.Mark(commands, true);
        MirrorViews.ShowSurfaces(); // the main camera's culling is done
        if (MirrorTree.Drawn.Count == 0)
            DrawMirrors(context, commands, MirrorTree.Roots, ref main, 0);
        else
        {
            MirrorLights.Begin(main.lightData);
            foreach (MirrorNode node in MirrorTree.Drawn)
                Cull(context, node, main);
            MirrorViews.ShowSurfaces();
            MirrorLights.Upload(commands, renderer);

            HideMain(commands, main.cameraData);
            DrawMirrors(context, commands, MirrorTree.Roots, ref main, 0);
        }
        // Last, because the mirrors that were drawn can hide others.
        DebugTools.Begin(commands, "RenderOptimize.Mirrors.CountHidden");
        foreach (Mirror_2DandOculus mirror in InView)
            if (mirror != null && !MirrorTree.Roots.Exists(root => root.Mirror == mirror))
                DrawSurface(commands, main.cameraData, mirror, Step.Count, 0, default, mirror.GetInstanceID(), MirrorViews.InFrontOfReplacement(mirror));
        DebugTools.End(commands);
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
        using DebugTools.Zone zone = new("RenderOptimize.Mirrors.Cull");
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
        using (new DebugTools.Zone("RenderOptimize.Mirrors.UnityCull"))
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

    /// <summary>The mirrors in a view, once it has its opaque objects. Depth is that of the view, 0 for the main camera's.</summary>
    private static void DrawMirrors(ScriptableRenderContext context, CommandBuffer commands, List<MirrorNode> mirrors, ref RenderingData view, int depth)
    {
        int count = 0;
        foreach (MirrorNode mirror in mirrors)
            if (mirror.Drawn)
                count++;
            else // to notice when more of it can be seen
                DrawSurface(commands, view.cameraData, mirror.Mirror, Step.Count, depth, default, mirror.Key, MirrorViews.InFrontOfReplacement(mirror.Mirror));
        if (count == 0)
            return;
        // Nothing has drawn the surfaces. Several need their depth, because one can be in front of another.
        foreach (MirrorNode mirror in mirrors)
            if (mirror.Drawn && count == 1)
                DrawSurface(commands, view.cameraData, mirror.Mirror, Step.Mark, mirror.Depth, default, mirror.Key);
            else if (mirror.Drawn)
                DrawSurface(commands, view.cameraData, mirror.Mirror, Step.Paint, depth, default);
        Camera camera = view.cameraData.camera;
        bool hasSky = HasSky(camera);
        // The sky and what is in front of it cover everything, so there is no color to clear.
        Color background = hasSky ? default : camera.backgroundColor.linear;
        if (!hasSky)
            background.a = 1;
        foreach (MirrorNode mirror in mirrors)
        {
            if (!mirror.Drawn)
                continue;
            if (DebugTools.On)
                DebugTools.Begin(commands, $"RenderOptimize.Mirrors.View {mirror.Mirror.name}, {mirror.Depth} deep");
            if (count > 1)
                DrawSurface(commands, view.cameraData, mirror.Mirror, Step.Mark, mirror.Depth, default, mirror.Key);
            DrawSurface(commands, view.cameraData, mirror.Mirror, Step.Clear, mirror.Depth, background);
            DrawContents(context, commands, mirror);
            tinted.TryGetValue(mirror.Mirror, out IntPtr tint);
            DrawSurface(commands, view.cameraData, mirror.Mirror, Step.Restore, mirror.Depth, default, tint: tint, reflectivity: Reflectivity);
            DebugTools.End(commands);
        }
    }

    private static void DrawContents(ScriptableRenderContext context, CommandBuffer commands, MirrorNode node)
    {
        ref RenderingData data = ref node.Data;
        ScriptableRenderer renderer = data.cameraData.renderer;
        RendererParts parts = RendererParts.Of(renderer);
        DebugTools.Begin(commands, "RenderOptimize.Mirrors.OpaqueAndSky"); // before the view, which flips the triangles
        SetView(commands, renderer, node);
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
            commands.SetInvertCulling(IsFlipped(node));
            // Unity's sky ignores the stencil and has almost the same depth in all views, whatever the projection. The sky
            // around the mirror is already there. This one is farther, so it only shows in the mirror, which is empty.
            commands.SetGlobalDepthBias(node.Depth * SkyStep, 0);
            // Not the tilted projection, which would cut into the sky.
            commands.DrawRendererList(context.CreateSkyboxRendererList(node.Camera, node.View.Projection, node.View.View));
            commands.SetGlobalDepthBias(0, 0);
        }
        commands.DisableScissorRect();
        DebugTools.End(commands);
        DrawMirrors(context, commands, node.Children, ref data, node.Depth);

        DebugTools.Begin(commands, "RenderOptimize.Mirrors.Transparent");
        SetView(commands, renderer, node);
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

    private static int MarkOf(MirrorNode node) => 0x7F + node.Depth; // same as in mirror.cpp

    // Two reflections turn the triangles back the right way.
    private static bool IsFlipped(MirrorNode node) => node.Depth % 2 == 1;

    // Always after the native draws: Unity forgets the flipped triangles then.
    private static void SetView(CommandBuffer commands, ScriptableRenderer renderer, MirrorNode node)
    {
        commands.SetInvertCulling(IsFlipped(node));
        SetCamera(commands, renderer, ref node.Data.cameraData);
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
    }

    private static void DrawObjects(ScriptableRenderContext context, MirrorNode node, List<ShaderTagId> tags, SortingCriteria order, FilteringSettings filter)
    {
        DrawingSettings settings = RenderingUtils.CreateDrawingSettings(tags, ref node.Data, order);
        RenderStateBlock onlyMarked = new(RenderStateMask.Stencil)
        {
            stencilReference = MarkOf(node),
            stencilState = new StencilState(true, 0xFF, 0, CompareFunction.Equal, StencilOp.Keep, StencilOp.Keep, StencilOp.Keep),
        };
        context.DrawRenderers(node.Data.cullResults, ref settings, ref filter, ref onlyMarked);
    }

    // All steps use the mirror's own mesh, so that what one of them marks, the others cover to the last sample.
    private static void DrawSurface(CommandBuffer commands, in CameraData cameraData, Mirror_2DandOculus mirror, Step step, int depth, Color color,
        long key = 0, Vector3 lift = default, IntPtr tint = default, float reflectivity = 1)
    {
        Renderer renderer = MirrorViews.SurfaceOf(mirror).Renderer;
        CameraData copy = cameraData;
        Vector3 eye = cameraData.worldSpaceCameraPos; // of this view: seen in a mirror, that is the reflected one
        Matrix4x4 toWorld = Matrix4x4.Translate(lift) * renderer.localToWorldMatrix;
        Matrix4x4 toClip = copy.GetGPUProjectionMatrix() * copy.GetViewMatrix() * toWorld, toEye = Matrix4x4.Translate(-eye) * toWorld;
        // The same rectangle as in MirrorViews.See, whose corners the tint is stretched over.
        Bounds bounds = renderer.localBounds;
        Vector4 area = new(bounds.min.x, bounds.min.y, 1 / bounds.size.x, 1 / bounds.size.y);
        float height = Math.Abs(Vector3.Dot(MirrorViews.NormalOf(mirror).normalized, toEye.MultiplyPoint3x4(bounds.center)));
        int id = draw(MirrorMeshes.Of(mirror), &toClip, &toEye, &area, height, &color, step, depth, key != 0 ? counter.Handle : -1, key, tint, reflectivity);
        if (id < 0)
            throw new InvalidOperationException($"the mesh of '{mirror.name}' is gone");
        commands.IssuePluginEvent(Native.RenderEvent, id);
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

    public static string DescribeAndReset(int frames)
    {
        string text = $"in the image {(float)drawn / frames:0.0} views/frame, up to {deepest} deep, {(float)skipped / frames:0.0} switched off/frame, CPU {cpu.Elapsed.TotalMilliseconds / frames:0.00} ms/frame, all mirrors GPU {GpuTimer.Mirrors.TakeTotal() / frames:0.00} ms/frame";
        ResetCounts();
        return text;
    }

    public static void ResetCounts()
    {
        drawn = skipped = deepest = 0;
        GpuTimer.Mirrors.TakeTotal();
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
