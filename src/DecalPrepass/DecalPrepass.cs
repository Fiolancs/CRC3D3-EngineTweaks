using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace CRC3D_RenderOptimize;

/// <summary>
/// URP's decal feature makes every camera draw the opaque scene an extra time (the DepthNormals
/// prepass), even when there is no decal. This switches the feature off while no DecalProjector can be
/// seen, and stands in for the three things the rest of the frame still takes from it:
///
///  - The game shipped its scene shaders only with _DBUFFER_MRT3 on, so the keyword has to stay on
///    and the decal textures have to hold their "no decal" values.
///  - Fog and some particles read _CameraDepthTexture, so URP is asked for its depth copy.
///  - The decal pass forces an intermediate colour target, so that is kept too.
/// </summary>
internal static class DecalPrepass
{
    private const string Keyword = "_DBUFFER_MRT3";
    private const float Hold = 1f; // seconds

    private static readonly HashSet<DecalProjector> live = [];
    private static readonly Dictionary<DecalProjector, float> seen = []; // and when
    private static readonly List<BgRenderGate> gates = [];
    private static readonly Stack<List<(DecalProjector Decal, Vector3 Center, float Radius)>> spare = [];
    private static readonly DepthTestUser tester = new(AddBoxes, Receive, () => { }, Fail);

    private static Feature self;
    private static FieldInfo copyDepthMode;
    private static ScriptableRenderer renderer;
    private static object gameCopyDepth; // before we changed it
    private static ScriptableRendererFeature feature;

    /// <summary>For testing: decals disappear.</summary>
    public static bool Always;
    public static int LiveCount => live.Count;
    public static bool Skipping { get; private set; }

    public static void Install(Feature owner)
    {
        self = owner;
        copyDepthMode = AccessTools.Field(typeof(UniversalRenderer), "m_CopyDepthMode") ?? throw new MissingFieldException("m_CopyDepthMode");
        Patch(typeof(DecalProjector), "OnEnable", nameof(DecalEnabled));
        Patch(typeof(DecalProjector), "OnDisable", nameof(DecalDisabled));
        Patch(typeof(UniversalRenderPipeline), "InitializeAdditionalCameraData", nameof(CameraInitialized));
        Patch(typeof(UniversalRenderer), "RequiresIntermediateColorTexture", nameof(IntermediateColorChecked));
        foreach (DecalProjector decal in UnityEngine.Object.FindObjectsOfType<DecalProjector>())
            if (decal.isActiveAndEnabled)
                live.Add(decal);
        DepthTests.Add(tester);
        RenderPipelineManager.beginContextRendering += BeforeRender;
    }

    private static void Patch(Type type, string method, string postfix) =>
        self.Harmony.Patch(AccessTools.DeclaredMethod(type, method) ?? throw new MissingMethodException(type.Name, method),
            postfix: new HarmonyMethod(typeof(DecalPrepass), postfix));

    public static void Uninstall()
    {
        RenderPipelineManager.beginContextRendering -= BeforeRender;
        DepthTests.Remove(tester);
        live.Clear();
        seen.Clear();
        GiveBack();
        renderer = null;
    }

    private static void Fail(string reason)
    {
        self.Fail(reason);
        GiveBack();
    }

    private static void GiveBack()
    {
        if (Skipping)
            Switch(false);
        if (gameCopyDepth != null && renderer != null)
            copyDepthMode.SetValue(renderer, gameCopyDepth);
        gameCopyDepth = null;
        feature = null;
    }

    // ---- Which decals can be seen ----

    // What was known about a decal means nothing once it was switched off.
    private static void DecalEnabled(DecalProjector __instance)
    {
        live.Add(__instance);
        seen.Remove(__instance);
    }

    private static void DecalDisabled(DecalProjector __instance)
    {
        live.Remove(__instance);
        seen.Remove(__instance);
    }

    // The whole world stays loaded, including rooms with decals that are nowhere near the camera. Without the tests,
    // the rooms the game has hidden have to do: it marks a room's gate once it has not seen it for a few seconds.
    private static bool AnyDecalInUse()
    {
        bool tested = DepthTests.Problem == null && Cameras.IsMainActive;
        if (!tested)
            seen.Clear();
        foreach (DecalProjector decal in live)
            if (tested ? !seen.TryGetValue(decal, out float last) || Time.unscaledTime - last < Hold : !IsRoomHidden(decal))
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

    private static object AddBoxes(DepthTests.BoxList boxes, ref RenderingData renderingData)
    {
        if (!self.Works || live.Count == 0)
            return null;
        List<(DecalProjector Decal, Vector3 Center, float Radius)> request = spare.Count > 0 ? spare.Pop() : [];
        foreach (DecalProjector decal in live)
        {
            if (decal == null)
                continue;
            Transform place = decal.transform;
            Vector3 scale = place.lossyScale;
            float largest = Math.Max(Math.Abs(scale.x), Math.Max(Math.Abs(scale.y), Math.Abs(scale.z)));
            float radius = (decal.size.magnitude * .5f + decal.pivot.magnitude) * Math.Max(1f, largest);
            Vector3 center = place.position;
            if (!boxes.Add(center, Vector3.one * radius))
                break;
            request.Add((decal, center, radius));
        }
        return request;
    }

    private static void Receive(object request, DepthTests.Test test, uint[] results, int start)
    {
        List<(DecalProjector Decal, Vector3 Center, float Radius)> decals = (List<(DecalProjector, Vector3, float)>)request;
        if (test != null)
            foreach ((DecalProjector decal, Vector3 center, float radius) in decals)
            {
                uint result = results[start++] & 3;
                if (decal == null || !live.Contains(decal))
                    continue;
                // The prepass is on or off for all cameras together.
                if (result is DepthTests.OnScreen or DepthTests.NearScreen || Cameras.OthersSee(center, radius, 1 << decal.gameObject.layer))
                    seen[decal] = Time.unscaledTime;
                else if (!seen.ContainsKey(decal))
                    seen[decal] = float.MinValue;
            }
        decals.Clear();
        spare.Push(decals);
    }

    // ---- Switching the prepass ----

    // Runs inside UniversalRenderPipeline.Render, before any camera is set up, so a decal that was
    // enabled this frame is drawn this frame.
    private static void BeforeRender(ScriptableRenderContext context, List<Camera> cameras)
    {
        if (!self.Works)
            return;
        try
        {
            FindFeature();
            bool skip = feature != null && (Always || !AnyDecalInUse());
            if (skip != Skipping)
                Switch(skip);
            if (Skipping)
                BindStandIns();
        }
        catch (Exception exception)
        {
            Fail(exception.ToString());
        }
    }

    private static void FindFeature()
    {
        ScriptableRenderer current = GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset asset ? asset.scriptableRenderer : null;
        ScriptableRendererFeature found = DecalTextures.FeatureOf(current);
        if (ReferenceEquals(current, renderer) && ReferenceEquals(found, feature))
            return;
        GiveBack();
        renderer = current;
        // One that the game has switched off itself is none of our business.
        if (found == null || !found.isActive)
            return;
        feature = found;
        Feature.Log.LogInfo("Found the decal feature");
    }

    private static void Switch(bool skip)
    {
        Skipping = skip;
        if (feature != null)
            feature.SetActive(!skip);
        // The decal pass sets the keyword itself when it runs.
        if (!skip)
            Shader.DisableKeyword(Keyword);
        Feature.Log.LogInfo($"Decal prepass {(skip ? "skipped" : "rendered")} ({live.Count} live decals)");
        if (!skip)
            foreach (DecalProjector decal in live)
                if (decal != null)
                    Feature.Log.LogInfo($"  decal{(IsRoomHidden(decal) ? " (room hidden)" : "")}: {ObjectPath.Of(decal.transform)} at {decal.transform.position}");
    }

    private static void BindStandIns()
    {
        Shader.EnableKeyword(Keyword);
        DecalTextures.BindEmpty();
        // In the "after transparents" mode the copy would come too late for fog. URP itself switches to
        // this mode for good once any pass asks for depth earlier.
        if ((CopyDepthMode)copyDepthMode.GetValue(renderer) != CopyDepthMode.AfterTransparents)
            return;
        gameCopyDepth = CopyDepthMode.AfterTransparents;
        copyDepthMode.SetValue(renderer, CopyDepthMode.AfterOpaques);
    }

    private static void CameraInitialized(ref CameraData cameraData)
    {
        if (!Skipping)
            return;
        // The prepass gave every camera a depth texture, including those with the option turned off.
        cameraData.requiresDepthTexture = true;
        RenderTextureDescriptor target = cameraData.cameraTargetDescriptor;
        if (DecalTextures.Ensure(target.width, target.height))
            BindStandIns();
    }

    private static void IntermediateColorChecked(ref bool __result) => __result |= Skipping;
}
