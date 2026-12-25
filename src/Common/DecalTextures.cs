using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace CRC3D_RenderOptimize.Common;

/// <summary>
/// The textures through which URP puts decals on the scene, one set for the main camera's image. The game shipped its
/// scene shaders only with decals on, so whatever is drawn without them needs textures that say "no decal here".
/// </summary>
internal static class DecalTextures
{
    private static readonly int DBuffer0 = Shader.PropertyToID("_DBufferTexture0");
    private static readonly int DBuffer1 = Shader.PropertyToID("_DBufferTexture1");
    private static readonly int DBuffer2 = Shader.PropertyToID("_DBufferTexture2");

    // What URP's DBufferClear shader writes, as read back from a capture of the game.
    private static readonly Color32 ClearAlbedoAndMask = new(0, 0, 0, 255);
    private static readonly Color32 ClearNormal = new(127, 127, 127, 255);

    private static PropertyInfo rendererFeatures, decalTextures;
    private static FieldInfo decalPass;
    private static ScriptableRenderer owner;
    private static ScriptableRendererFeature feature;
    private static Texture2D albedoAndMask, normal;

    // Active or not, or null.
    private static ScriptableRendererFeature FeatureOf(ScriptableRenderer renderer)
    {
        // A feature that Unity destroyed compares equal to null without being null: look again then.
        bool destroyed = feature is not null && feature == null;
        if (ReferenceEquals(renderer, owner) && !destroyed)
            return feature;
        owner = renderer;
        feature = null;
        if (renderer is not UniversalRenderer)
            return null;
        rendererFeatures ??= Require(AccessTools.Property(typeof(ScriptableRenderer), "rendererFeatures"), "ScriptableRenderer.rendererFeatures");
        foreach (ScriptableRendererFeature candidate in (List<ScriptableRendererFeature>)rendererFeatures.GetValue(renderer))
            if (candidate != null && candidate.GetType().Name == "DecalRendererFeature")
                feature = candidate;
        return feature;
    }

    /// <summary>For another view inside the main camera's: its decals are placed for its own.</summary>
    public static void HideDecals(CommandBuffer commands, ScriptableRenderer renderer, int width, int height)
    {
        if (!HasDecals(renderer))
            return;
        // Now, so that ShowDecals can't fail when they are hidden already.
        decalPass ??= Require(AccessTools.Field(feature.GetType(), "m_DBufferRenderPass"), "DecalRendererFeature.m_DBufferRenderPass");
        decalTextures ??= Require(AccessTools.Property(decalPass.FieldType, "dBufferColorHandles"), "DBufferRenderPass.dBufferColorHandles");
        Ensure(width, height);
        commands.SetGlobalTexture(DBuffer0, albedoAndMask);
        commands.SetGlobalTexture(DBuffer1, normal);
        commands.SetGlobalTexture(DBuffer2, albedoAndMask);
    }

    public static void ShowDecals(CommandBuffer commands, ScriptableRenderer renderer)
    {
        if (!HasDecals(renderer))
            return;
        if (decalPass.GetValue(feature) is not { } pass)
            return;
        foreach (RTHandle texture in (RTHandle[])decalTextures.GetValue(pass))
            if (texture?.rt != null)
                commands.SetGlobalTexture(texture.name, texture.nameID);
    }

    // While the feature is off no decals are drawn, so there is nothing to hide.
    private static bool HasDecals(ScriptableRenderer renderer)
    {
        ScriptableRendererFeature decals = FeatureOf(renderer);
        return decals != null && decals.isActive;
    }

    // The shaders fetch these by pixel position, and a fetch outside the texture returns 0, which means
    // "fully covered by a black decal". So they must be at least as large as the largest camera target.
    private static void Ensure(int width, int height)
    {
        if (albedoAndMask != null && normal != null && albedoAndMask.width >= width && albedoAndMask.height >= height)
            return;

        if (albedoAndMask != null)
        {
            width = Math.Max(width, albedoAndMask.width);
            height = Math.Max(height, albedoAndMask.height);
        }
        UnityEngine.Object.Destroy(albedoAndMask);
        UnityEngine.Object.Destroy(normal);
        albedoAndMask = CreateSolid("NoDecal_AlbedoMask", width, height, ClearAlbedoAndMask);
        normal = CreateSolid("NoDecal_Normal", width, height, ClearNormal);
        Feature.Log.LogInfo($"Created {width}x{height} no-decal textures");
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

    private static T Require<T>(T member, string name) where T : MemberInfo => member ?? throw new MissingMemberException(name);
}
