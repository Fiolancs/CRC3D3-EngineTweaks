using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Rendering.Universal.Internal;

namespace CRC3D_RenderOptimize.Mirrors;

/// <summary>
/// One list of lights for the main camera and all mirrors in its image. Every object refers to its lights by their
/// place in the list of its own view, so the mirrors' objects are pointed to the main camera's list. Lights that only
/// mirrors see are added at the end. The main camera's lights and their shadows stay where they are, so nothing
/// has to be put back.
/// </summary>
internal static class MirrorLights
{
    private static readonly string[] vectorNames =
        ["_AdditionalLightsPosition", "_AdditionalLightsColor", "_AdditionalLightsAttenuation", "_AdditionalLightsSpotDir", "_AdditionalLightsOcclusionProbes"];
    private static readonly string[] vectorFields =
        ["m_AdditionalLightPositions", "m_AdditionalLightColors", "m_AdditionalLightAttenuations", "m_AdditionalLightSpotDirections", "m_AdditionalLightOcclusionProbeChannels"];

    private static readonly Dictionary<Light, int> places = [];
    private static readonly List<Light> additional = [];
    private static readonly FieldInfo[] vectors = new FieldInfo[vectorFields.Length];
    private static readonly Vector4[][] values = new Vector4[vectorFields.Length][];
    private static FieldInfo forwardLights, layerMasks;
    private static Func<uint, uint> validLayers;
    // The game's own values for each light, see LightCustomParameterRendererFeature.
    private static Vector4[] colors;
    private static float[] intensities, shadowIntensities;
    private static Light mainLight;
    private static int limit, shared; // the main camera's

    public static void Prepare()
    {
        forwardLights = AccessTools.Field(typeof(UniversalRenderer), "m_ForwardLights") ?? throw new MissingFieldException("m_ForwardLights");
        FieldInfo Field(string name) => AccessTools.Field(forwardLights.FieldType, name) ?? throw new MissingFieldException("ForwardLights", name);
        for (int i = 0; i < vectors.Length; i++)
            vectors[i] = Field(vectorFields[i]);
        layerMasks = Field("m_AdditionalLightsLayerMasks");
        validLayers = AccessTools.MethodDelegate<Func<uint, uint>>(AccessTools.DeclaredMethod(
            typeof(ForwardLights).Assembly.GetType("UnityEngine.Rendering.Universal.RenderingLayerUtils"), "ToValidRenderingLayers")
            ?? throw new MissingMethodException("ToValidRenderingLayers"));
    }

    /// <summary>Starts with the main camera's lights. Then Add for each mirror, and Upload before the first of them is drawn.</summary>
    public static void Begin(in LightData main)
    {
        limit = UniversalRenderPipeline.maxVisibleAdditionalLights;
        places.Clear();
        additional.Clear();
        mainLight = main.mainLightIndex >= 0 ? main.visibleLights[main.mainLightIndex].light : null;
        // Without any light of its own the main camera draws with shaders that have no lamps at all.
        if (main.additionalLightsCount > 0)
            for (int i = 0; i < main.visibleLights.Length && additional.Count < limit; i++)
                if (i != main.mainLightIndex)
                    Add(main.visibleLights[i].light);
        shared = additional.Count;
    }

    public static void Add(ScriptableRenderer renderer, ref RenderingData mirror)
    {
        NativeArray<VisibleLight> lights = mirror.cullResults.visibleLights;
        NativeArray<int> map = mirror.cullResults.GetLightIndexMap(Allocator.Temp);
        mirror.lightData.mainLightIndex = -1;
        for (int i = 0; i < map.Length; i++)
        {
            Light light = i < lights.Length ? lights[i].light : null;
            map[i] = -1;
            if (light == null)
                continue;
            if (light == mainLight)
                mirror.lightData.mainLightIndex = i;
            else if (places.TryGetValue(light, out int place))
                map[i] = place;
            else if (shared > 0 && additional.Count < limit)
            {
                if (additional.Count == shared)
                    Load(renderer);
                map[i] = additional.Count;
                Describe(lights, i, additional.Count);
                Add(light);
            }
        }
        mirror.cullResults.SetLightIndexMap(map);
        map.Dispose();
    }

    // Lights destroyed in this frame still take a place.
    private static void Add(Light light)
    {
        if (light != null)
            places[light] = additional.Count;
        additional.Add(light);
    }

    // The arrays URP has filled for the main camera, to be extended in place.
    private static void Load(ScriptableRenderer renderer)
    {
        object source = forwardLights.GetValue(renderer);
        for (int i = 0; i < vectors.Length; i++)
            values[i] = (Vector4[])vectors[i].GetValue(source);
    }

    private static void Describe(NativeArray<VisibleLight> lights, int index, int place)
    {
        UniversalRenderPipeline.InitializeLightConstants_Common(lights, index, out values[0][place], out values[1][place], out values[2][place],
            out values[3][place], out values[4][place]);
        values[1][place].w = 0; // not a light that is baked and subtracted
    }

    public static void Upload(CommandBuffer commands, ScriptableRenderer renderer)
    {
        if (additional.Count == shared)
            return;
        if (colors == null)
        {
            colors = new Vector4[limit];
            intensities = new float[limit];
            shadowIntensities = new float[limit];
        }
        float[] masks = (float[])layerMasks.GetValue(forwardLights.GetValue(renderer));
        for (int i = 0; i < additional.Count; i++)
        {
            Light light = additional[i];
            LightCustomParameter own = null;
            bool hasOwn = light != null && light.TryGetComponent(out own);
            colors[i] = hasOwn ? own._TestColor : Vector4.zero;
            intensities[i] = hasOwn ? own._TestLightIntensity : 1;
            shadowIntensities[i] = hasOwn ? own._TestShadowIntensity : 1;
            if (i >= shared)
                masks[i] = BitConverter.Int32BitsToSingle((int)validLayers(light.GetUniversalAdditionalLightData().renderingLayers));
        }
        for (int i = 0; i < values.Length; i++)
            commands.SetGlobalVectorArray(vectorNames[i], values[i]);
        commands.SetGlobalFloatArray("_AdditionalLightsLayerMasks", masks);
        commands.SetGlobalVectorArray("_AdditionalLightCustomParametersTestColor", colors);
        commands.SetGlobalFloatArray("_AdditionalLightCustomParametersTestLightIntensity", intensities);
        commands.SetGlobalFloatArray("_AdditionalLightCustomParametersTestShadowIntensity", shadowIntensities);
    }
}
