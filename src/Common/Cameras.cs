using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace CRC3D3_EngineTweaks.Common;

/// <summary>
/// Tells the mirrors about every camera right before Unity culls for it. There is no event for that, so this hooks the
/// method that all cameras go through.
/// </summary>
internal static class Cameras
{
    public delegate void CameraHandler(ref CameraData cameraData);

    private static int lastFrame = -1;

    // Null while nobody wants to know.
    public static Action BeforeFrame; // once per frame, before any camera renders
    public static CameraHandler BeforeCamera; // right before Unity culls for it

    public static void Install(Harmony harmony)
    {
        MethodInfo render = Require.Method(typeof(UniversalRenderPipeline), "RenderSingleCamera",
            typeof(ScriptableRenderContext), typeof(CameraData).MakeByRefType());
        harmony.Patch(render, prefix: new HarmonyMethod(typeof(Cameras), nameof(BeforeRenderSingleCamera)));
        RenderPipelineManager.beginContextRendering += BeforeRender;
    }

    public static void Uninstall() => RenderPipelineManager.beginContextRendering -= BeforeRender;

    // Also runs for each picture that the game takes with Camera.Render.
    private static void BeforeRender(ScriptableRenderContext context, List<Camera> cameras)
    {
        if (lastFrame == Time.frameCount)
            return;
        lastFrame = Time.frameCount;
        BeforeFrame?.Invoke();
    }

    private static void BeforeRenderSingleCamera(ref CameraData cameraData) => BeforeCamera?.Invoke(ref cameraData);
}
