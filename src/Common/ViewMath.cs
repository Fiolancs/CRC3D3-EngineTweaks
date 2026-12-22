using System;
using UnityEngine;

namespace CRC3D_RenderOptimize.Common;

/// <summary>Views as sets of planes that face inwards. Nothing here calls into the engine, so test/ can run it without the game.</summary>
internal static class ViewMath
{
    /// <summary>The planes of a view projection matrix (not the GPU's version of it): the four sides, near and far.</summary>
    public static Vector4[] FrustumPlanes(Matrix4x4 m)
    {
        Vector4 x = m.GetRow(0), y = m.GetRow(1), z = m.GetRow(2), w = m.GetRow(3);
        return [w + x, w - x, w + y, w - y, w + z, w - z];
    }

    /// <summary>Whether a sphere touches the volume, at any time if it moves along the sweep. May say yes for a near miss.</summary>
    public static bool Intersects(Vector4[] planes, Vector3 center, float radius, Vector3 sweep = default)
    {
        foreach (Vector4 plane in planes)
        {
            float distance = plane.x * center.x + plane.y * center.y + plane.z * center.z + plane.w;
            float change = plane.x * sweep.x + plane.y * sweep.y + plane.z * sweep.z;
            if (distance + Math.Max(change, 0) < -radius * Math.Sqrt(plane.x * plane.x + plane.y * plane.y + plane.z * plane.z))
                return false;
        }
        return true;
    }
}
