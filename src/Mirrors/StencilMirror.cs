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
/// objects and its sky, the visible part of a mirror is marked in the stencil, the reflection is drawn where the mark is, and the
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
    private const int BeginTimeEvent = 10000, EndTimeEvent = 10001; // same as in mirror.cpp
    private const int TimeWindow = 30; // frames
    private const int TintSize = 1024;
    private const int SkyMargin = 1; // pixels around a mirror
    private const float SkyStep = 65536; // how much farther each sky is than the one around it, about 0.6 % of its depth

    private const int OutlineLevels = 2; // deeper than this, outlines are thinner than a quarter of a pixel
    private const float NoNearPlane = 1e9f;

    // Same as in mirror.cpp, which explains them.
    private enum Step { Mark, Clear, Restore, Paint, Count }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CreateFunction(IntPtr texture);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DrawFunction(Vector4* corners, Color* color, Step step, int depth, long key, IntPtr tint, Vector4* rays, float reflectivity);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr CreateTintFunction(IntPtr texture);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ReleaseTintFunction(IntPtr view);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int TakeTimeFunction(out float ms);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int TakeCountFunction(out long key, out int pixels);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ForgetFunction();

    private delegate void SetCameraFunction(ScriptableRenderer renderer, CommandBuffer commands, ref CameraData cameraData);

    private static readonly int occlusionCut = Shader.PropertyToID("_OcclusionCutEnable");
    private static readonly int faceOverdraw = Shader.PropertyToID("_FaceOverdrawSystemActive");
    private static readonly int hairMask = Shader.PropertyToID("_HairOwnerMaskEnabled");
    private static readonly int passData = Shader.PropertyToID("_DrawObjectPassData");
    private static readonly int alphaToMask = Shader.PropertyToID("_AlphaToMaskAvailable");
    private static readonly int projectionParams = Shader.PropertyToID("_ProjectionParams");
    private static readonly int[] viewDependent = [occlusionCut, faceOverdraw, hairMask];
    private static readonly List<ShaderTagId> litTags = [new("SRPDefaultUnlit"), new("UniversalForward"), new("UniversalForwardOnly")];

    /// <summary>Mirrors in the main camera's view, to count how much of each can be seen. Those that are drawn are counted then.</summary>
    public static readonly List<(Mirror_2DandOculus Mirror, Vector3[] Corners)> InView = [];

    private static bool installed, failed, created;
    private static MirrorPass pass;
    private static IntPtr renderEvent;
    private static CreateFunction create;
    private static DrawFunction draw;
    private static CreateTintFunction createTint;
    private static ReleaseTintFunction releaseTint;
    private static Native.GetIntFunction takeError;
    private static TakeTimeFunction takeTime;
    private static TakeCountFunction takeCount;
    private static ForgetFunction forgetCounts;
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
    private static int drawn, skipped, deepest, timeFrames;
    private static float timeSum, logSum;

    /// <summary>GPU time of all mirrors in a frame, whichever way they are rendered.</summary>
    public static float GpuMs { get; private set; }
    /// <summary>The share of the light that a mirror reflects straight on. 1: all of it, at every angle.</summary>
    public static float Reflectivity = 1;
    public static bool Active => installed && !failed;

    /// <summary>If this is not possible, all mirrors use textures.</summary>
    public static void Install()
    {
        failed = false;
        try
        {
            renderEvent = Native.Load<Native.GetPointerFunction>("MirrorGetRenderEvent")();
            create = Native.Load<CreateFunction>("MirrorCreate");
            draw = Native.Load<DrawFunction>("MirrorDraw");
            createTint = Native.Load<CreateTintFunction>("MirrorCreateTint");
            releaseTint = Native.Load<ReleaseTintFunction>("MirrorReleaseTint");
            takeError = Native.Load<Native.GetIntFunction>("MirrorTakeError");
            takeTime = Native.Load<TakeTimeFunction>("MirrorTakeTime");
            takeCount = Native.Load<TakeCountFunction>("MirrorTakeCount");
            forgetCounts = Native.Load<ForgetFunction>("MirrorForgetCounts");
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
            installed = true;
        }
        catch (Exception exception)
        {
            Feature.Log.LogError($"Drawing mirrors into the image is not possible, they use textures: {exception}");
        }
    }

    private static SetCameraFunction CameraFunction(string name)
    {
        MethodInfo method = AccessTools.DeclaredMethod(typeof(ScriptableRenderer), name, [typeof(CommandBuffer), typeof(CameraData).MakeByRefType()])
            ?? throw new MissingMethodException(nameof(ScriptableRenderer), name);
        return (SetCameraFunction)Delegate.CreateDelegate(typeof(SetCameraFunction), method);
    }

    private static void Fail(string reason)
    {
        failed = true;
        MirrorTree.Clear();
        Feature.Log.LogError($"Mirrors use textures until restart: {reason}");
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
        installed = false;
        InView.Clear();
        Choose(null);
    }

    /// <summary>What was visible of each mirror a few frames ago. Before the mirrors of this frame are chosen.</summary>
    public static void TakeCounts()
    {
        if (!Active)
            return;
        while (takeCount(out long key, out int pixels) != 0)
        {
            MirrorTree.SetCount(key, pixels);
            MirrorViews.SetCount(key, pixels);
        }
    }

    /// <summary>The main camera is somewhere else, so the counts that are still on their way mean nothing.</summary>
    public static void ForgetCounts()
    {
        if (Active)
            forgetCounts();
    }

    /// <summary>
    /// Asked for each mirror right before the game renders its texture. If it returns true the main camera
    /// draws this mirror later on.
    /// </summary>
    public static bool Take(ScriptableRenderContext context, Mirror_2DandOculus mirror, Camera screen)
    {
        if (!Active || chosen == null || frame != Time.frameCount || !Cameras.IsMain(screen) || screen.orthographic)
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
        if (!Create())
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
        MarkTime(context, true);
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
        MarkTime(context, false);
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
        if (!installed || failed)
            return;
        CollectTime();
        int error = takeError();
        if (error != 0)
            Fail(error < 0 ? $"the depth buffer has no stencil, format {-error}" : $"Direct3D call failed at mirror.cpp:{error}");
        if ((MirrorTree.Roots.Count == 0 && InView.Count == 0) || frame != Time.frameCount || failed)
            return;
        if (!Create())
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
            if ((MirrorTree.Roots.Count == 0 && InView.Count == 0) || failed)
                return;
            cpu.Start();
            try
            {
                Draw(context, ref renderingData);
                drawn += MirrorTree.Drawn.Count;
                skipped += MirrorTree.Skipped;
                foreach (MirrorNode node in MirrorTree.Drawn)
                    deepest = Math.Max(deepest, node.Depth);
            }
            catch (Exception exception)
            {
                Fail(exception.ToString());
                CommandBuffer commands = CommandBufferPool.Get("Mirrors failed");
                Return(commands, renderingData.cameraData.renderer, ref renderingData.cameraData);
                Flush(context, commands);
                CommandBufferPool.Release(commands);
            }
            cpu.Stop();
            // If the main camera renders again in this frame, its mirrors use textures.
            MirrorTree.Clear();
            InView.Clear();
        }
    }

    private static void Draw(ScriptableRenderContext context, ref RenderingData main)
    {
        ScriptableRenderer renderer = main.cameraData.renderer;
        CommandBuffer commands = CommandBufferPool.Get("Mirrors");
        commands.IssuePluginEvent(renderEvent, BeginTimeEvent);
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

            Span<float> before = stackalloc float[viewDependent.Length];
            for (int i = 0; i < before.Length; i++)
            {
                before[i] = Shader.GetGlobalFloat(viewDependent[i]);
                commands.SetGlobalFloat(viewDependent[i], 0);
            }
            RenderTextureDescriptor size = main.cameraData.cameraTargetDescriptor;
            DecalTextures.HideDecals(commands, renderer, size.width, size.height);
            DrawMirrors(context, commands, MirrorTree.Roots, ref main, 0);
            for (int i = 0; i < before.Length; i++)
                commands.SetGlobalFloat(viewDependent[i], before[i]);
            DecalTextures.ShowDecals(commands, renderer);
        }
        // Last, because the mirrors that were drawn can hide others.
        foreach ((Mirror_2DandOculus mirror, Vector3[] corners) in InView)
            if (mirror != null && !MirrorTree.Roots.Exists(root => root.Mirror == mirror))
                DrawQuad(commands, main.cameraData, MirrorViews.InFrontOfReplacement(mirror, corners), Step.Count, 0, default, mirror.GetInstanceID());
        commands.IssuePluginEvent(renderEvent, EndTimeEvent);
        Return(commands, renderer, ref main.cameraData);
        Flush(context, commands);
        CommandBufferPool.Release(commands);
    }

    // The main camera has been culled already.
    private static void Cull(ScriptableRenderContext context, MirrorNode node, in RenderingData main)
    {
        Camera screen = main.cameraData.camera;
        Camera camera = MirrorViews.SetUpCamera(-1 - node.Index, node.Mirror, node.View, screen);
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
        node.Data.cullResults = context.Cull(ref parameters);
        MirrorLights.Add(cameraData.renderer, ref node.Data);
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
                DrawQuad(commands, view.cameraData, MirrorViews.InFrontOfReplacement(mirror.Mirror, mirror.Corners), Step.Count, depth, default, mirror.Key);
        if (count == 0)
            return;
        // Nothing has drawn the surfaces. Several need their depth, because one can be in front of another.
        foreach (MirrorNode mirror in mirrors)
            if (mirror.Drawn && count == 1)
                DrawQuad(commands, view.cameraData, mirror.Corners, Step.Mark, mirror.Depth, default, mirror.Key);
            else if (mirror.Drawn)
                DrawQuad(commands, view.cameraData, mirror.Corners, Step.Paint, depth, default);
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
            if (count > 1)
                DrawQuad(commands, view.cameraData, mirror.Corners, Step.Mark, mirror.Depth, default, mirror.Key);
            DrawQuad(commands, view.cameraData, mirror.Corners, Step.Clear, mirror.Depth, background);
            DrawContents(context, commands, mirror);
            tinted.TryGetValue(mirror.Mirror, out IntPtr tint);
            DrawQuad(commands, view.cameraData, mirror.Corners, Step.Restore, mirror.Depth, default, tint: tint, reflectivity: Reflectivity);
        }
    }

    private static void DrawContents(ScriptableRenderContext context, CommandBuffer commands, MirrorNode node)
    {
        ref RenderingData data = ref node.Data;
        ScriptableRenderer renderer = data.cameraData.renderer;
        RendererParts parts = RendererParts.Of(renderer);
        SetView(commands, renderer, node);
        commands.SetGlobalVector(passData, new Vector4(0, 0, 0, 1));
        commands.SetGlobalFloat(alphaToMask, data.cameraData.cameraTargetDescriptor.msaaSamples > 1 ? 1 : 0);
        Flush(context, commands);
        SortingCriteria opaqueOrder = data.cameraData.defaultOpaqueSortFlags;
        DrawObjects(context, node, litTags, opaqueOrder, parts.Opaque);
        if (node.Depth <= OutlineLevels)
            DrawOutlines(context, commands, node, parts, opaqueOrder, ofTransparent: false);

        if (HasSky(node.Camera))
        {
            commands.SetInvertCulling(IsFlipped(node));
            bool limited = CanLimit(data.cameraData);
            if (limited)
            {
                Vector4 area = PixelsOf(node.View.Window, data.cameraData, SkyMargin);
                commands.EnableScissorRect(Rect.MinMaxRect(area.x, area.y, area.z, area.w));
            }
            // Unity's sky ignores the stencil and has almost the same depth in all views, whatever the projection. The sky
            // around the mirror is already there. This one is farther, so it only shows in the mirror, which is empty.
            commands.SetGlobalDepthBias(node.Depth * SkyStep, 0);
            // Not the tilted projection, which would cut into the sky.
            commands.DrawRendererList(context.CreateSkyboxRendererList(node.Camera, node.View.Projection, node.View.View));
            commands.SetGlobalDepthBias(0, 0);
            if (limited)
                commands.DisableScissorRect();
        }
        DrawMirrors(context, commands, node.Children, ref data, node.Depth);

        SetView(commands, renderer, node);
        commands.SetGlobalVector(passData, default);
        commands.SetGlobalFloat(alphaToMask, 0);
        Flush(context, commands);
        // At every depth: these are also the back sides of hair.
        DrawOutlines(context, commands, node, parts, SortingCriteria.CommonTransparent, ofTransparent: true);
        DrawObjects(context, node, litTags, SortingCriteria.CommonTransparent, parts.Transparent);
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

    private static void Return(CommandBuffer commands, ScriptableRenderer renderer, ref CameraData main)
    {
        commands.SetInvertCulling(false);
        SetCamera(commands, renderer, ref main);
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

    private static void DrawQuad(CommandBuffer commands, in CameraData cameraData, Vector3[] quad, Step step, int depth, Color color, long key = 0, IntPtr tint = default, float reflectivity = 1)
    {
        CameraData copy = cameraData;
        Matrix4x4 matrix = copy.GetGPUProjectionMatrix() * copy.GetViewMatrix();
        Vector4* points = stackalloc Vector4[4];
        for (int i = 0; i < 4; i++)
            points[i] = matrix * new Vector4(quad[i].x, quad[i].y, quad[i].z, 1);
        // From the eye of this view: seen in a mirror, that is the reflected one.
        Vector3 eye = cameraData.worldSpaceCameraPos;
        float height = Math.Abs(Vector3.Dot(Vector3.Cross(quad[1] - quad[0], quad[3] - quad[0]).normalized, quad[0] - eye));
        Vector4* rays = stackalloc Vector4[4];
        for (int i = 0; i < 4; i++)
        {
            Vector3 ray = quad[i] - eye;
            rays[i] = new Vector4(ray.x, ray.y, ray.z, height);
        }
        commands.IssuePluginEvent(renderEvent, draw(points, &color, step, depth, key, tint, rays, reflectivity));
    }

    // Unity draws into textures upside down, so rows count from the bottom of the screen, as in a window. Should it ever
    // draw the right way up, the sky covers the whole screen.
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

    // ---- Timing, for both ways to render a mirror ----

    private static bool Create() => created || (created = create(Texture2D.blackTexture.GetNativeTexturePtr()) != 0);

    /// <summary>Counts the GPU time of what the context gets until the second call as a mirror's.</summary>
    public static void MarkTime(ScriptableRenderContext context, bool begin)
    {
        if (!installed || !Create())
            return;
        CommandBuffer commands = CommandBufferPool.Get("Mirror time");
        commands.IssuePluginEvent(renderEvent, begin ? BeginTimeEvent : EndTimeEvent);
        Flush(context, commands);
        CommandBufferPool.Release(commands);
    }

    private static void CollectTime()
    {
        takeTime(out float ms);
        timeSum += ms;
        logSum += ms;
        if (++timeFrames < TimeWindow)
            return;
        GpuMs = timeSum / timeFrames;
        timeSum = timeFrames = 0;
    }

    public static string DescribeAndReset(int frames)
    {
        string text = $"in the image {(float)drawn / frames:0.0} views/frame, up to {deepest} deep, {(float)skipped / frames:0.0} switched off/frame, CPU {cpu.Elapsed.TotalMilliseconds / frames:0.00} ms/frame, all mirrors GPU {logSum / frames:0.00} ms/frame";
        ResetCounts();
        return text;
    }

    public static void ResetCounts()
    {
        drawn = skipped = deepest = 0;
        logSum = 0;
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
