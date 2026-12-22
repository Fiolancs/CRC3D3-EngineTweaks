using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace CRC3D_RenderOptimize;

/// <summary>
/// Prototype: draws the largest mirror straight into the main camera's image instead of a texture. Once the main
/// camera has its opaque objects, the visible part of the mirror is marked in the stencil, the reflection is drawn
/// where the mark is, and the depth of the mirror's surface is put back. So nothing hidden behind something in
/// front of the mirror is ever shaded.
///
/// The mirror's surface can have a texture of its own that tints the reflection. The game's shader draws it flat into
/// a small texture, and the last step multiplies by that.
///
/// All views use the main camera's shadow maps: they are still bound, so there is nothing to do for them here.
/// </summary>
internal static unsafe class StencilMirrors
{
    // After the opaque outlines, before the sky: Unity's sky ignores the stencil, so what the reflected one paints
    // outside of the mirror has to be covered by the real one.
    private const RenderPassEvent When = RenderPassEvent.BeforeRenderingSkybox - 1;
    private const int Mark = 0x80; // stencil bit, same as in mirror.cpp
    private const int BeginTimeEvent = 1000, EndTimeEvent = 1001; // same as in mirror.cpp
    private const int TimeWindow = 30; // frames
    private const int TintSize = 1024;

    // Same as in mirror.cpp.
    private enum Step { MarkVisible, ClearInside, Paint, Restore }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CreateFunction(IntPtr texture);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DrawFunction(Vector4* corners, Color* color, Step step, IntPtr tint);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr CreateTintFunction(IntPtr texture);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ReleaseTintFunction(IntPtr view);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int TakeTimeFunction(out float ms);

    private delegate void SetCameraFunction(ScriptableRenderer renderer, CommandBuffer commands, ref CameraData cameraData);

    private static readonly int occlusionCut = Shader.PropertyToID("_OcclusionCutEnable");
    private static readonly int faceOverdraw = Shader.PropertyToID("_FaceOverdrawSystemActive");
    private static readonly int hairMask = Shader.PropertyToID("_HairOwnerMaskEnabled");
    private static readonly int passData = Shader.PropertyToID("_DrawObjectPassData");
    private static readonly int alphaToMask = Shader.PropertyToID("_AlphaToMaskAvailable");
    private static readonly int[] viewDependent = [occlusionCut, faceOverdraw, hairMask];
    private static readonly List<ShaderTagId> litTags = [new("SRPDefaultUnlit"), new("UniversalForward"), new("UniversalForwardOnly")];

    private static ManualLogSource log;
    private static bool installed, failed, created;
    private static MirrorPass pass;
    private static IntPtr renderEvent;
    private static CreateFunction create;
    private static DrawFunction draw;
    private static CreateTintFunction createTint;
    private static ReleaseTintFunction releaseTint;
    private static GpuCulling.GetIntFunction takeError;
    private static TakeTimeFunction takeTime;
    private static SetCameraFunction setCamera, setClipPlanes, setBillboards;
    private static AccessTools.StructFieldRef<CameraData, Matrix4x4> viewOf, projectionOf, jitterOf;

    // The mirror for this frame, and the same one once its view is known and until it is drawn.
    private static Mirror_2DandOculus chosen, waiting;
    private static int frame;
    private static MirrorView view;
    private static Vector4[] planes;
    private static readonly Vector3[] corners = new Vector3[4];
    private static readonly List<Vector3[]> others = [];

    private static RenderTexture tint;
    private static IntPtr tintView; // of `tint`
    private static bool tinted; // the mirror of this frame
    private static MaterialPropertyBlock block;
    private static readonly Dictionary<Material, bool> tints = []; // whether a material has one

    private static int drawn, timeFrames;
    private static float timeSum, logSum;

    public static bool Enabled, MaskOnly, ShowEarly;
    /// <summary>GPU time of all mirrors in a frame, whichever way they are rendered.</summary>
    public static float GpuMs { get; private set; }
    public static bool Active => Enabled && installed && !failed;

    public static void Install(IntPtr library, ManualLogSource logger)
    {
        log = logger;
        failed = false;
        try
        {
            renderEvent = GpuCulling.Load<GpuCulling.GetPointerFunction>(library, "MirrorGetRenderEvent")();
            create = GpuCulling.Load<CreateFunction>(library, "MirrorCreate");
            draw = GpuCulling.Load<DrawFunction>(library, "MirrorDraw");
            createTint = GpuCulling.Load<CreateTintFunction>(library, "MirrorCreateTint");
            releaseTint = GpuCulling.Load<ReleaseTintFunction>(library, "MirrorReleaseTint");
            takeError = GpuCulling.Load<GpuCulling.GetIntFunction>(library, "MirrorTakeError");
            takeTime = GpuCulling.Load<TakeTimeFunction>(library, "MirrorTakeTime");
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
            log.LogError($"Stencil mirrors are not available, mirrors use textures: {exception}");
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
        waiting = null;
        log.LogError($"Stencil mirrors are off until restart, mirrors use textures: {reason}");
    }

    // ---- Which mirror ----

    /// <summary>Before any camera renders: the largest mirror in the main camera's view, or null.</summary>
    public static void Choose(Mirror_2DandOculus mirror)
    {
        chosen = mirror;
        waiting = null;
        frame = Time.frameCount;
    }

    public static void Uninstall()
    {
        installed = false;
        Choose(null);
    }

    /// <summary>
    /// Asked for each mirror right before the game renders its texture. If it returns true the main camera
    /// draws this mirror later on.
    /// </summary>
    public static bool Take(ScriptableRenderContext context, Mirror_2DandOculus mirror, in MirrorView mirrorView, Vector3[] mirrorCorners, Camera screen)
    {
        if (!Active || mirror != chosen || frame != Time.frameCount || waiting != null || !GpuCulling.IsMain(screen) || screen.orthographic)
            return false;
        waiting = mirror;
        view = mirrorView;
        planes = MirrorMath.Planes(view);
        mirrorCorners.CopyTo(corners, 0);
        tinted = !MaskOnly && DrawTint(context, mirror);
        return true;
    }

    // ---- The tint ----

    /// <summary>
    /// The mirror's surface as the game's shader draws it with a white reflection, from corner to corner. Returns
    /// false if it has no tint. Every frame, because it is cheap, rare, and the texture may still be loading.
    /// </summary>
    private static bool DrawTint(ScriptableRenderContext context, Mirror_2DandOculus mirror)
    {
        (Renderer renderer, Material material) = Mirrors.SurfaceOf(mirror);
        if (material == null || !HasTint(material) || !renderer.TryGetComponent<MeshFilter>(out MeshFilter filter) || filter.sharedMesh == null
            || !Create() || !CreateTintTarget())
            return false;
        block ??= new MaterialPropertyBlock();
        block.SetTexture(Mirrors.MainTex, Texture2D.whiteTexture);
        // From the world to the rectangle: (0, 0) at the first corner, (1, 1) at the opposite one, and the height above it.
        Vector3 right = corners[1] - corners[0], up = corners[3] - corners[0], normal = Mirrors.NormalOf(mirror).normalized;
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
        return true;
    }

    // The game never changes a mirror's textures, except for the reflection, so once is enough. Without a tint
    // the shader takes a white texture.
    private static bool HasTint(Material material)
    {
        if (tints.TryGetValue(material, out bool known))
            return known;
        Texture surface = null;
        foreach (int id in material.GetTexturePropertyNameIDs())
            if (id != Mirrors.MainTex && material.GetTexture(id) is Texture texture && texture != null && texture.name != "UnityWhite")
                surface = texture;
        log.LogInfo($"Mirror material '{material.name}': {(surface != null ? $"tinted by '{surface.name}', {surface.width}x{surface.height}" : "no tint")}");
        return tints[material] = surface != null;
    }

    private static bool CreateTintTarget()
    {
        if (tint != null && tint.IsCreated() && tintView != IntPtr.Zero)
            return true;
        if (tint == null)
            tint = new RenderTexture(TintSize, TintSize, 0, UnityEngine.Experimental.Rendering.GraphicsFormat.R16G16B16A16_SFloat)
            {
                name = "Mirror tint", useMipMap = true, autoGenerateMips = false, hideFlags = HideFlags.HideAndDontSave,
            };
        // Unity can lose it, for example when the window changes to full screen.
        tint.Create();
        releaseTint(tintView);
        tintView = createTint(tint.GetNativeTexturePtr());
        return tintView != IntPtr.Zero;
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
        if (waiting == null || frame != Time.frameCount)
            return;
        if (!Create())
        {
            Fail("could not create the Direct3D objects");
            return;
        }
        // The shadow maps are the main camera's, so what casts shadows into the reflection has to be on for them.
        if (ShowEarly)
            GpuCulling.Reveal(~0, planes);
        else
            GpuCulling.RevealShadows(planes);
        cameraData.renderer.EnqueuePass(pass);
    }

    // ---- Drawing ----

    private sealed class MirrorPass : ScriptableRenderPass
    {
        public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
        {
            Mirror_2DandOculus mirror = waiting;
            waiting = null;
            if (mirror == null || failed)
                return;
            try
            {
                Draw(context, ref renderingData, mirror);
                drawn++;
            }
            catch (Exception exception)
            {
                Fail(exception.ToString());
                CommandBuffer commands = CommandBufferPool.Get("Stencil mirror failed");
                Return(commands, renderingData.cameraData.renderer, ref renderingData.cameraData);
                Flush(context, commands);
                CommandBufferPool.Release(commands);
            }
        }
    }

    private static void Draw(ScriptableRenderContext context, ref RenderingData main, Mirror_2DandOculus mirror)
    {
        ScriptableRenderer renderer = main.cameraData.renderer;
        RendererParts parts = RendererParts.Of(renderer);
        Camera camera = Mirrors.SetUpCamera(0, mirror, view, main.cameraData.camera);
        camera.targetTexture = main.cameraData.camera.targetTexture; // for its size
        camera.cullingMatrix = MirrorMath.Cropped(view);

        RenderingData data = main;
        ref CameraData cameraData = ref data.cameraData;
        cameraData.camera = camera;
        cameraData.worldSpaceCameraPos = view.Eye;
        cameraData.maxShadowDistance = 0; // No shadow maps for this view, so no culling for them.
        viewOf(ref cameraData) = view.View;
        projectionOf(ref cameraData) = camera.projectionMatrix;
        jitterOf(ref cameraData) = Matrix4x4.identity;

        // The main camera has been culled already. What is switched on now is only for the mirror, and stays on
        // until everything has been submitted.
        GpuCulling.Reveal(camera.cullingMask, planes);
        if (!camera.TryGetCullingParameters(out ScriptableCullingParameters parameters))
            throw new InvalidOperationException("no culling parameters for the mirror's camera");
        renderer.SetupCullingParameters(ref parameters, ref cameraData);
        data.cullResults = context.Cull(ref parameters);

        CommandBuffer commands = CommandBufferPool.Get("Stencil mirror");
        bool hasSky = camera.clearFlags == CameraClearFlags.Skybox && RenderSettings.skybox != null;
        Span<float> before = stackalloc float[viewDependent.Length];
        for (int i = 0; i < before.Length; i++)
            before[i] = Shader.GetGlobalFloat(viewDependent[i]);

        commands.IssuePluginEvent(renderEvent, BeginTimeEvent);
        DrawQuad(commands, main.cameraData, corners, Step.MarkVisible, default);
        DrawQuad(commands, main.cameraData, corners, Step.ClearInside,
            MaskOnly ? Color.magenta : hasSky ? Color.black : camera.backgroundColor.linear);
        if (!MaskOnly)
        {
            foreach (int id in viewDependent)
                commands.SetGlobalFloat(id, 0);
            RenderTextureDescriptor size = cameraData.cameraTargetDescriptor;
            DecalPrepass.HideDecals(commands, size.width, size.height);
            MirrorLights.Share(commands, renderer, main.lightData, ref data);
            SetView(commands, renderer, ref cameraData);
            commands.SetGlobalVector(passData, new Vector4(0, 0, 0, 1));
            commands.SetGlobalFloat(alphaToMask, cameraData.cameraTargetDescriptor.msaaSamples > 1 ? 1 : 0);
            Flush(context, commands);

            SortingCriteria opaqueOrder = main.cameraData.defaultOpaqueSortFlags;
            DrawObjects(context, ref data, litTags, opaqueOrder, parts.Opaque);
            foreach ((List<ShaderTagId> tags, FilteringSettings filter, bool transparent) in parts.Outlines)
                if (!transparent)
                    DrawObjects(context, ref data, tags, opaqueOrder, filter);

            // Mirrors in the mirror are black for now.
            Mirrors.FindOthers(mirror, view, others);
            foreach (Vector3[] other in others)
                DrawQuad(commands, cameraData, other, Step.Paint, Color.black);
            others.Clear();
            // Not the tilted projection, which would cut into the sky.
            if (hasSky)
                commands.DrawRendererList(context.CreateSkyboxRendererList(camera, view.Projection, view.View));

            SetView(commands, renderer, ref cameraData);
            commands.SetGlobalVector(passData, default);
            commands.SetGlobalFloat(alphaToMask, 0);
            Flush(context, commands);
            foreach ((List<ShaderTagId> tags, FilteringSettings filter, bool transparent) in parts.Outlines)
                if (transparent)
                    DrawObjects(context, ref data, tags, SortingCriteria.CommonTransparent, filter);
            DrawObjects(context, ref data, litTags, SortingCriteria.CommonTransparent, parts.Transparent);

            for (int i = 0; i < before.Length; i++)
                commands.SetGlobalFloat(viewDependent[i], before[i]);
            DecalPrepass.ShowDecals(commands);
        }
        DrawQuad(commands, main.cameraData, corners, Step.Restore, default);
        commands.IssuePluginEvent(renderEvent, EndTimeEvent);
        Return(commands, renderer, ref main.cameraData);
        Flush(context, commands);
        CommandBufferPool.Release(commands);
    }

    // Always after the native draws: Unity forgets the flipped triangles then.
    private static void SetView(CommandBuffer commands, ScriptableRenderer renderer, ref CameraData cameraData)
    {
        commands.SetInvertCulling(true);
        SetCamera(commands, renderer, ref cameraData);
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

    private static void DrawObjects(ScriptableRenderContext context, ref RenderingData data, List<ShaderTagId> tags, SortingCriteria order, FilteringSettings filter)
    {
        DrawingSettings settings = RenderingUtils.CreateDrawingSettings(tags, ref data, order);
        RenderStateBlock onlyMarked = new(RenderStateMask.Stencil)
        {
            stencilReference = Mark,
            stencilState = new StencilState(true, Mark, 0, CompareFunction.Equal, StencilOp.Keep, StencilOp.Keep, StencilOp.Keep),
        };
        context.DrawRenderers(data.cullResults, ref settings, ref filter, ref onlyMarked);
    }

    private static void DrawQuad(CommandBuffer commands, in CameraData cameraData, Vector3[] quad, Step step, Color color)
    {
        CameraData copy = cameraData;
        Matrix4x4 matrix = copy.GetGPUProjectionMatrix() * copy.GetViewMatrix();
        Vector4* points = stackalloc Vector4[4];
        for (int i = 0; i < 4; i++)
            points[i] = matrix * new Vector4(quad[i].x, quad[i].y, quad[i].z, 1);
        commands.IssuePluginEvent(renderEvent, draw(points, &color, step, step == Step.Restore && tinted ? tintView : IntPtr.Zero));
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
        string text = $"{(float)drawn / frames:0.0} by stencil/frame, all mirrors GPU {logSum / frames:0.00} ms/frame";
        drawn = 0;
        logSum = 0;
        return text;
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
