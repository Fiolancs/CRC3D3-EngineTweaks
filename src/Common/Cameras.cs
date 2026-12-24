using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace CRC3D_RenderOptimize.Common;

/// <summary>
/// Tells the mirrors about every camera right before Unity culls for it. Mirrors raise no camera events, so this hooks
/// the method that all cameras go through.
/// </summary>
internal static class Cameras
{
    public delegate void CameraHandler(ref CameraData cameraData);

    private const int MainTimeout = 10; // frames

    private static int mainFrame = -1000, frames;

    // Null while nobody wants to know.
    public static Action<Camera> BeforeFrame; // with the main camera, before any camera renders
    public static CameraHandler BeforeMain;
    public static CameraHandler Limit; // any other camera, whose view can be narrowed

    /// <summary>Minigames can render without the main camera. What depends on it has to leave everything to the game then.</summary>
    public static bool IsMainActive => Time.frameCount - mainFrame <= MainTimeout;

    public static void Install(Harmony harmony)
    {
        MethodInfo render = AccessTools.DeclaredMethod(typeof(UniversalRenderPipeline), "RenderSingleCamera",
            [typeof(ScriptableRenderContext), typeof(CameraData).MakeByRefType()]) ?? throw new MissingMethodException("RenderSingleCamera");
        harmony.Patch(render, prefix: new HarmonyMethod(typeof(Cameras), nameof(BeforeCamera)));
        RenderPipelineManager.beginContextRendering += BeforeRender;
    }

    public static void Uninstall()
    {
        RenderPipelineManager.beginContextRendering -= BeforeRender;
        mainFrame = -1000;
    }

    public static bool IsMain(Camera camera)
    {
        CameraMain main = GameMain.MainCamera;
        return main != null && main.camera == camera;
    }

    private static void BeforeRender(ScriptableRenderContext context, List<Camera> cameras)
    {
        foreach (Camera camera in cameras)
        {
            if (!IsMain(camera))
                continue;
            if (mainFrame != Time.frameCount)
                frames++;
            mainFrame = Time.frameCount;
            BeforeFrame?.Invoke(camera);
        }
    }

    private static void BeforeCamera(ref CameraData cameraData)
    {
        if (!IsMain(cameraData.camera))
        {
            Limit?.Invoke(ref cameraData);
            return;
        }
        DepthTests.BeforeMain(ref cameraData);
        BeforeMain?.Invoke(ref cameraData);
    }

    /// <summary>Frames of the main camera since the last call.</summary>
    public static int TakeFrames()
    {
        int result = frames;
        frames = 0;
        return result;
    }
}
