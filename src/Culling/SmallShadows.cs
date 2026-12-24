using System;
using System.Reflection;
using CRC3D_RenderOptimize.Common;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Rendering.Universal.Internal;

namespace CRC3D_RenderOptimize.Culling;

/// <summary>
/// Switches off the shadows of small objects that only the two farthest cascades of the sun could show. An object has
/// one switch for all lights and cascades, so this waits until neither it nor its shadow reaches the first two, and
/// leaves alone what a lamp shines on.
/// </summary>
internal static unsafe partial class GpuCulling
{
    private const int ShadowCycle = 16; // frames until every object was looked at
    // Metres beyond the end of a cascade. A shadow is back before the camera gets there, and does not flicker at the border.
    private const float DropMargin = 6f, KeepMargin = 3f;

    private static readonly FieldInfo sunPass = AccessTools.Field(typeof(UniversalRenderer), "m_MainLightShadowCasterPass");
    private static readonly FieldInfo sunSpheres = AccessTools.Field(typeof(MainLightShadowCasterPass), "m_CascadeSplitDistances");
    private static readonly FieldInfo sunSlices = AccessTools.Field(typeof(MainLightShadowCasterPass), "m_CascadeSlices");
    private static float secondEnd, thirdEnd; // how far from the camera cascades 2 and 3 reach. 0: there are no 4 cascades
    private static int shadowCursor;
    private static bool checkAllShadows;

    public static bool DropSmallShadows;
    /// <summary>In pixels of the cascade's shadow map, the longest side. For what only cascades 3 and 4 show, and for what only 4 does.</summary>
    public static float SmallInThird, SmallInFourth;
    /// <summary>In metres. On low shadow quality a pixel is so large that the limits in pixels would reach big objects.</summary>
    public static float SmallAtMost;
    /// <summary>The limits in metres for the current field of view and shadow quality. 0: not known.</summary>
    public static float ThirdLimit { get; private set; }
    public static float FourthLimit { get; private set; }

    // After Unity has set the cascades up for the main camera.
    private static void ReadCascades(ref CameraData cameraData)
    {
        ForgetCascades();
        if (sunPass?.GetValue(cameraData.renderer) is not MainLightShadowCasterPass pass || sunSpheres?.GetValue(pass) is not Vector4[] { Length: 4 } spheres
            || sunSlices?.GetValue(pass) is not ShadowSliceData[] { Length: 4 } slices || spheres[3].w <= 0)
            return;
        secondEnd = EndOf(spheres[1], cameraData.worldSpaceCameraPos);
        thirdEnd = Math.Max(secondEnd, EndOf(spheres[2], cameraData.worldSpaceCameraPos));
        ThirdLimit = LimitOf(SmallInThird, spheres[2], slices[2]);
        FourthLimit = LimitOf(SmallInFourth, spheres[3], slices[3]);
    }

    private static void ForgetCascades() => secondEnd = thirdEnd = ThirdLimit = FourthLimit = 0;

    // A cascade's part of the shadow map is as wide as its sphere, which grows with the field of view.
    private static float LimitOf(float pixels, Vector4 sphere, in ShadowSliceData slice) => Math.Min(pixels * 2 * sphere.w / slice.resolution, SmallAtMost);

    private static float EndOf(Vector4 sphere, Vector3 camera) => ((Vector3)sphere - camera).magnitude + sphere.w;

    // Before Unity culls for the main camera.
    private static void UpdateSmallShadows()
    {
        int length = world.Items.Length;
        float largest = DropSmallShadows && secondEnd > 0 ? Math.Max(ThirdLimit, FourthLimit) : 0;
        for (int i = checkAllShadows ? length : (length / ShadowCycle) + 1; i > 0; i--)
        {
            if (shadowCursor >= length)
                shadowCursor = 0;
            int index = shadowCursor++;
            Candidate candidate = world.Items[index];
            Vector3 extents = world.Boxes[index].Extents;
            float size = 2 * Math.Max(extents.x, Math.Max(extents.y, extents.z));
            bool drop = size < largest && (world.Flags[index] & Alive) != 0 && candidate.Particles is null
                && size < SizeLimit(world.Boxes[index].Center, extents, candidate.NoShadow ? KeepMargin : DropMargin);
            if (drop != candidate.NoShadow)
                SetNoShadow(candidate, drop);
        }
        checkAllShadows = false;
    }

    private static float SizeLimit(Vector3 center, Vector3 extents, float margin)
    {
        float radius = extents.magnitude;
        Vector3 toCamera = DepthTests.Position - center;
        float nearest = toCamera.magnitude;
        foreach (Vector3 light in sunDirections)
        {
            // The closest point of the way that the shadow falls. As long as in culling.hlsl.
            float length = Math.Min(((2 * extents.y) + ShadowDrop) / Math.Max(Math.Abs(light.y), .05f), 300);
            nearest = Math.Min(nearest, (toCamera - (light * Mathf.Clamp(Vector3.Dot(toCamera, light), 0, length))).magnitude);
        }
        nearest -= radius + margin;
        if (nearest < secondEnd)
            return 0;
        for (int i = 0; i < lights.SphereCount; i++)
        {
            Vector3 lamp = new(lights.Spheres[4 * i], lights.Spheres[(4 * i) + 1], lights.Spheres[(4 * i) + 2]);
            if ((lamp - center).magnitude < lights.Spheres[(4 * i) + 3] + radius)
                return 0;
        }
        return nearest < thirdEnd ? ThirdLimit : FourthLimit;
    }

    private static void SetNoShadow(Candidate candidate, bool value)
    {
        if (value == candidate.NoShadow)
            return;
        Renderer renderer = candidate.Renderer;
        bool isListed = candidate.Index < world.Items.Length && ReferenceEquals(world.Items[candidate.Index], candidate);
        if (value)
        {
            if (renderer == null)
                return;
            if (candidate.State == Visible)
                candidate.ShadowMode = renderer.shadowCastingMode;
            // Without its shadow, something that is only a shadow would become visible.
            if (candidate.ShadowMode is ShadowCastingMode.Off or ShadowCastingMode.ShadowsOnly)
                return;
            if (candidate.State == ShadowOnly)
            {
                SetState(candidate, Off);
                if (isListed)
                    world.Votes[candidate.Index] = Off;
            }
        }
        candidate.NoShadow = value;
        // A hidden one gets its mode when it is shown again.
        if (candidate.State == Visible && renderer != null)
            renderer.shadowCastingMode = value ? ShadowCastingMode.Off : candidate.ShadowMode;
        if (!isListed)
            return;
        world.Flags[candidate.Index] = (byte)((world.Flags[candidate.Index] & ~Casts) | (candidate.CastsShadow ? Casts : 0));
        world.Hidden[candidate.Index] = HiddenMode(candidate);
    }

    private static void RestoreSmallShadows()
    {
        foreach (Candidate candidate in world.Items)
            SetNoShadow(candidate, false);
        ForgetCascades();
    }

    private static string DescribeSmallShadows(int count) => !DropSmallShadows ? "small far shadows kept"
        : $"small far shadows off {count} (under {SmallInThird:0.0} pixels = {ThirdLimit:0.00} m beyond {secondEnd:0} m, under {SmallInFourth:0.0} pixels = {FourthLimit:0.00} m beyond {thirdEnd:0} m, at most {SmallAtMost:0.0} m)";
}
