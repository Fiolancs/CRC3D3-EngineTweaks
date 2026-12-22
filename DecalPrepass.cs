using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace CRC3D_RenderOptimize;

public enum DecalMode { Auto, Stock, Skip }

/// <summary>
/// URP's decal feature makes every camera draw the opaque scene an extra time (the DepthNormals
/// prepass), even when there is no decal. This switches the feature off while no DecalProjector is
/// enabled, and stands in for the three things the rest of the frame still takes from it:
///
///  - The game shipped its scene shaders only with _DBUFFER_MRT3 on, so the keyword has to stay on
///    and the decal textures have to hold their "no decal" values.
///  - Fog and some particles read _CameraDepthTexture, so URP is asked for its depth copy.
///  - The decal pass forces an intermediate colour target, so that is kept too.
/// </summary>
internal static class DecalPrepass
{
    private const string Keyword = "_DBUFFER_MRT3";
    private static readonly int DBuffer0 = Shader.PropertyToID("_DBufferTexture0");
    private static readonly int DBuffer1 = Shader.PropertyToID("_DBufferTexture1");
    private static readonly int DBuffer2 = Shader.PropertyToID("_DBufferTexture2");

    // What URP's DBufferClear shader writes, as read back from a capture of the game.
    private static readonly Color32 ClearAlbedoAndMask = new(0, 0, 0, 255);
    private static readonly Color32 ClearNormal = new(127, 127, 127, 255);

    private static readonly List<BgRenderGate> gates = [];
    private static ManualLogSource log;
    private static PropertyInfo rendererFeatures;
    private static FieldInfo copyDepthMode, decalPass;
    private static PropertyInfo decalTextures;

    private static ScriptableRenderer renderer;
    private static object gameCopyDepth; // before we changed it
    private static Harmony ownHarmony;
    private static ScriptableRendererFeature feature;
    private static bool skipping;
    private static bool failed;

    private static Texture2D albedoAndMask;
    private static Texture2D normal;

    public static DecalMode Mode;
    public static readonly HashSet<DecalProjector> Live = [];
    public static bool Skipping => skipping;

    public static void Install(Harmony harmony, ManualLogSource logger)
    {
        log = logger;
        failed = false;
        ownHarmony = harmony;
        try
        {
            rendererFeatures = Require(AccessTools.Property(typeof(ScriptableRenderer), "rendererFeatures"), "ScriptableRenderer.rendererFeatures");
            copyDepthMode = Require(AccessTools.Field(typeof(UniversalRenderer), "m_CopyDepthMode"), "UniversalRenderer.m_CopyDepthMode");
            MethodInfo onEnable = Require(AccessTools.DeclaredMethod(typeof(DecalProjector), "OnEnable"), "DecalProjector.OnEnable");
            MethodInfo onDisable = Require(AccessTools.DeclaredMethod(typeof(DecalProjector), "OnDisable"), "DecalProjector.OnDisable");
            MethodInfo initCamera = Require(AccessTools.DeclaredMethod(typeof(UniversalRenderPipeline), "InitializeAdditionalCameraData"), "UniversalRenderPipeline.InitializeAdditionalCameraData");
            MethodInfo needsColor = Require(AccessTools.DeclaredMethod(typeof(UniversalRenderer), "RequiresIntermediateColorTexture"), "UniversalRenderer.RequiresIntermediateColorTexture");

            harmony.Patch(onEnable, postfix: new HarmonyMethod(typeof(DecalPrepass), nameof(DecalEnabled)));
            harmony.Patch(onDisable, postfix: new HarmonyMethod(typeof(DecalPrepass), nameof(DecalDisabled)));
            harmony.Patch(initCamera, postfix: new HarmonyMethod(typeof(DecalPrepass), nameof(CameraInitialized)));
            harmony.Patch(needsColor, postfix: new HarmonyMethod(typeof(DecalPrepass), nameof(IntermediateColorChecked)));
        }
        catch (Exception exception)
        {
            log.LogError($"Could not hook URP, leaving rendering untouched: {exception}");
            harmony.UnpatchSelf();
            return;
        }

        Live.Clear();
        foreach (DecalProjector decal in UnityEngine.Object.FindObjectsOfType<DecalProjector>())
            if (decal.isActiveAndEnabled)
                Live.Add(decal);

        RenderPipelineManager.beginContextRendering += BeforeRender;
        log.LogInfo("Hooked URP");
    }

    /// <summary>Switches the game's prepass on again and removes all patches. Install starts it again.</summary>
    public static void Uninstall()
    {
        RenderPipelineManager.beginContextRendering -= BeforeRender;
        try
        {
            if (skipping)
                Switch(false);
            if (gameCopyDepth is { } mode && renderer != null)
                copyDepthMode.SetValue(renderer, mode);
            gameCopyDepth = null;
            renderer = null;
            feature = null;
        }
        finally
        {
            ownHarmony.UnpatchSelf();
        }
    }

    private static T Require<T>(T member, string name) where T : MemberInfo =>
        member ?? throw new MissingMemberException(name);

    private static void DecalEnabled(DecalProjector __instance)
    {
        Live.Add(__instance);
        GpuCulling.ForgetDecal(__instance);
    }

    private static void DecalDisabled(DecalProjector __instance)
    {
        Live.Remove(__instance);
        GpuCulling.ForgetDecal(__instance);
    }

    // Runs inside UniversalRenderPipeline.Render, before any camera is set up, so a decal that was
    // enabled this frame is drawn this frame.
    private static void BeforeRender(ScriptableRenderContext context, List<Camera> cameras)
    {
        if (failed)
            return;
        try
        {
            Hotkey.EnsureExists();
            FindFeature();
            bool skip = feature != null && (Mode == DecalMode.Skip || (Mode == DecalMode.Auto && !AnyDecalInUse()));
            if (skip != skipping)
                Switch(skip);
            if (skipping)
                BindStandIns();
        }
        catch (Exception exception)
        {
            failed = true;
            Switch(false);
            log.LogError($"Failed, going back to stock rendering: {exception}");
        }
    }

    // The whole world stays loaded, including rooms with decals that are nowhere near the camera. The
    // game marks a room's gate as hidden once its occlusion culling has not seen it for a few seconds. Our
    // culling tests the decals themselves.
    private static bool AnyDecalInUse()
    {
        foreach (DecalProjector decal in Live)
            if (GpuCulling.Running ? GpuCulling.IsDecalVisible(decal) : !IsRoomHidden(decal))
                return true;
        return false;
    }

    private static bool IsRoomHidden(DecalProjector decal)
    {
        decal.GetComponentsInParent(true, gates);
        foreach (BgRenderGate gate in gates)
            if (gate.IsHidden)
                return true;
        return false;
    }

    private static void FindFeature()
    {
        ScriptableRenderer current = GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset asset ? asset.scriptableRenderer : null;
        // A feature that Unity destroyed compares equal to null without being null: look again then.
        bool featureDestroyed = feature is not null && feature == null;
        if (ReferenceEquals(current, renderer) && !featureDestroyed)
            return;

        if (skipping)
            Switch(false);
        renderer = current;
        gameCopyDepth = null;
        feature = null;
        if (current is not UniversalRenderer)
            return;

        foreach (ScriptableRendererFeature candidate in (List<ScriptableRendererFeature>)rendererFeatures.GetValue(current))
            if (candidate != null && candidate.isActive && candidate.GetType().Name == "DecalRendererFeature")
                feature = candidate;
        log.LogInfo(feature != null ? "Found the decal feature" : "This renderer has no active decal feature, nothing to do");
    }

    private static void Switch(bool skip)
    {
        skipping = skip;
        if (feature != null)
            feature.SetActive(!skip);
        // The decal pass sets the keyword itself when it runs.
        if (!skip)
            Shader.DisableKeyword(Keyword);
        log.LogInfo($"Prepass {(skip ? "skipped" : "on")} (mode {Mode}, {Live.Count} live decals)");
        if (!skip)
            foreach (DecalProjector decal in Live)
                log.LogInfo($"  decal{(IsRoomHidden(decal) ? " (room hidden)" : "")}: {PathOf(decal.transform)} at {decal.transform.position}");
    }

    private static string PathOf(Transform transform) =>
        transform.parent == null ? $"[{transform.gameObject.scene.name}] {transform.name}" : $"{PathOf(transform.parent)}/{transform.name}";

    private static void BindStandIns()
    {
        Shader.EnableKeyword(Keyword);
        if (albedoAndMask != null)
        {
            Shader.SetGlobalTexture(DBuffer0, albedoAndMask);
            Shader.SetGlobalTexture(DBuffer1, normal);
            Shader.SetGlobalTexture(DBuffer2, albedoAndMask);
        }

        // In the "after transparents" mode the copy would come too late for fog. URP itself switches to
        // this mode for good once any pass asks for depth earlier.
        if ((CopyDepthMode)copyDepthMode.GetValue(renderer) != CopyDepthMode.AfterTransparents)
            return;
        gameCopyDepth = CopyDepthMode.AfterTransparents;
        copyDepthMode.SetValue(renderer, CopyDepthMode.AfterOpaques);
    }

    private static void CameraInitialized(ref CameraData cameraData)
    {
        if (!skipping)
            return;
        // The prepass gave every camera a depth texture, including those with the option turned off.
        cameraData.requiresDepthTexture = true;
        RenderTextureDescriptor target = cameraData.cameraTargetDescriptor;
        if (EnsureStandIns(target.width, target.height))
            BindStandIns();
    }

    /// <summary>For another view inside the main camera's: its decals are placed for its own.</summary>
    public static void HideDecals(CommandBuffer commands, int width, int height)
    {
        if (skipping || feature == null)
            return;
        EnsureStandIns(width, height);
        commands.SetGlobalTexture(DBuffer0, albedoAndMask);
        commands.SetGlobalTexture(DBuffer1, normal);
        commands.SetGlobalTexture(DBuffer2, albedoAndMask);
    }

    public static void ShowDecals(CommandBuffer commands)
    {
        if (skipping || feature == null)
            return;
        decalPass ??= Require(AccessTools.Field(feature.GetType(), "m_DBufferRenderPass"), "DecalRendererFeature.m_DBufferRenderPass");
        decalTextures ??= Require(AccessTools.Property(decalPass.FieldType, "dBufferColorHandles"), "DBufferRenderPass.dBufferColorHandles");
        if (decalPass.GetValue(feature) is not { } pass)
            return;
        foreach (RTHandle texture in (RTHandle[])decalTextures.GetValue(pass))
            if (texture?.rt != null)
                commands.SetGlobalTexture(texture.name, texture.nameID);
    }

    private static void IntermediateColorChecked(ref bool __result) => __result |= skipping;

    // The shaders fetch these by pixel position, and a fetch outside the texture returns 0, which means
    // "fully covered by a black decal". So they must be at least as large as the largest camera target.
    private static bool EnsureStandIns(int width, int height)
    {
        if (albedoAndMask != null && normal != null && albedoAndMask.width >= width && albedoAndMask.height >= height)
            return false;

        if (albedoAndMask != null)
        {
            width = Math.Max(width, albedoAndMask.width);
            height = Math.Max(height, albedoAndMask.height);
        }
        UnityEngine.Object.Destroy(albedoAndMask);
        UnityEngine.Object.Destroy(normal);
        albedoAndMask = CreateSolid("NoDecal_AlbedoMask", width, height, ClearAlbedoAndMask);
        normal = CreateSolid("NoDecal_Normal", width, height, ClearNormal);
        log.LogInfo($"Created {width}x{height} no-decal textures");
        return true;
    }

    private static Texture2D CreateSolid(string name, int width, int height, Color32 color)
    {
        Texture2D texture = new(width, height, TextureFormat.RGBA32, mipChain: false, linear: true)
        {
            name = name,
            filterMode = FilterMode.Point,
            hideFlags = HideFlags.HideAndDontSave,
        };
        NativeArray<Color32> pixels = texture.GetPixelData<Color32>(0);
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] = color;
        texture.Apply(updateMipmaps: false, makeNoLongerReadable: true);
        return texture;
    }
}
