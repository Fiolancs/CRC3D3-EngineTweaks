using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace CRC3D_RenderOptimize.Common;

/// <summary>
/// Tells the features about every camera right before Unity culls for it, and remembers what cameras other than the
/// main one saw. Mirrors raise no camera events, so this hooks the method that all cameras go through.
/// </summary>
internal static class Cameras
{
    /// <summary>Narrows a view and returns what is left of it, or false for a view it does not know.</summary>
    public delegate bool LimitHandler(ref CameraData cameraData, out Vector4[] planes);
    /// <summary>The planes are null for the main camera, which has the depth tests instead.</summary>
    public delegate void CameraHandler(ref CameraData cameraData, Vector4[] planes);

    private const int MainTimeout = 10, ViewAge = 5; // frames

    private static readonly List<(int Frame, int Mask, Vector4[] Planes)> otherViews = [];
    private static int mainFrame = -1000, frames;

    // In the order they run. Each is for one feature, and null while that is off.
    public static Action<Camera> BeforeFrame; // with the main camera, before any camera renders
    public static LimitHandler Limit;
    public static CameraHandler BeforeCulling;
    public static CameraHandler Ready; // all objects are as the culling wants them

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
        otherViews.Clear();
        mainFrame = -1000;
    }

    public static bool IsMain(Camera camera)
    {
        CameraMain main = GameMain.MainCamera;
        return main != null && main.camera == camera;
    }

    private static void BeforeRender(ScriptableRenderContext context, List<Camera> cameras)
    {
        otherViews.RemoveAll(view => Time.frameCount - view.Frame > ViewAge);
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
        Vector4[] planes = null;
        if (IsMain(cameraData.camera))
            DepthTests.BeforeMain(ref cameraData);
        else
        {
            if (Limit == null || !Limit(ref cameraData, out planes))
                // Without the far plane: the game's mirrors tilt the near one, which ruins it.
                planes = ViewMath.FrustumPlanes(cameraData.GetProjectionMatrix() * cameraData.GetViewMatrix())[..5];
            AddView(cameraData.camera.cullingMask, planes);
        }
        BeforeCulling?.Invoke(ref cameraData, planes);
        Ready?.Invoke(ref cameraData, planes);
    }

    // ---- What other cameras see ----

    /// <summary>For a view that is not rendered by a camera of its own.</summary>
    public static void AddView(int mask, Vector4[] planes) => otherViews.Add((Time.frameCount, mask, planes));

    /// <summary>Whether a sphere, that may move along a sweep, was in a view of the last frames other than the main camera's.</summary>
    public static bool OthersSee(Vector3 center, float radius, int layers, Vector3 sweep = default)
    {
        foreach ((int _, int mask, Vector4[] planes) in otherViews)
            if ((mask & layers) != 0 && ViewMath.Intersects(planes, center, radius, sweep))
                return true;
        return false;
    }

    /// <summary>Frames of the main camera since the last call.</summary>
    public static int TakeFrames()
    {
        int result = frames;
        frames = 0;
        return result;
    }
}
