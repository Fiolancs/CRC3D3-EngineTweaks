using System;
using UnityEngine;

namespace CRC3D_RenderOptimize;

/// <summary>What one viewer sees, directly or through mirrors, limited to a rectangle of the screen.</summary>
internal struct MirrorView
{
    public Matrix4x4 View, Projection;
    public Vector3 Eye;
    public Vector4 Window; // min x, min y, max x, max y in normalized device coordinates (-1..1)
    public Vector4 Plane;  // of the mirror looked through; only its front side can be seen
    public Vector4[] Cone; // from the eye through the mirror's edges. The window is only the rectangle around it.
    public float MaxDistance; // along the view direction, 0: no limit

    public static readonly Vector4 FullWindow = new(-1, -1, 1, 1);
}

/// <summary>Projection of mirrors. Nothing here calls into the engine, so test/ can run it without the game.</summary>
internal static class MirrorMath
{
    private const int MaxCorners = 12;
    // Added around the window, for filtering and distortion in the mirror's shader.
    private const float WindowMargin = 0.02f;
    private const float ConeMargin = 0.05f; // of the mirror's size

    public static Matrix4x4 Reflection(Vector4 plane)
    {
        Vector3 n = new(plane.x, plane.y, plane.z);
        Matrix4x4 m = Matrix4x4.identity;
        for (int row = 0; row < 3; row++)
        {
            for (int column = 0; column < 3; column++)
                m[row, column] -= 2 * n[row] * n[column];
            m[row, 3] = -2 * plane.w * n[row];
        }
        return m;
    }

    public static Vector4 PlaneAt(Vector3 normal, Vector3 point) => new(normal.x, normal.y, normal.z, -Vector3.Dot(normal, point));

    /// <summary>
    /// How far in front of its surface a mirror reflects. The game has a fixed distance, but with the eye between that
    /// plane and the surface, what is far away would cover what is near.
    /// </summary>
    public static float LimitOffset(float offset, Vector3 normal, Vector3 surface, Vector3 eye) =>
        Math.Min(offset, 0.5f * Math.Max(0, Vector3.Dot(normal, eye - surface)));

    /// <summary>
    /// The planes from the eye through the edges of a mirror, facing inwards. Seen from the side a mirror is a
    /// narrow slanted shape, much smaller than the rectangle around it.
    /// </summary>
    public static Vector4[] Cone(Vector3 eye, Vector3[] corners)
    {
        Vector3 center = Vector3.zero;
        foreach (Vector3 corner in corners)
            center += corner / corners.Length;
        Vector4[] planes = new Vector4[corners.Length];
        for (int i = 0; i < corners.Length; i++)
        {
            Vector3 a = corners[i], b = corners[(i + 1) % corners.Length];
            a += (a - center) * ConeMargin;
            b += (b - center) * ConeMargin;
            Vector3 normal = Vector3.Cross(a - eye, b - eye);
            float length = (float)Math.Sqrt(normal.sqrMagnitude);
            float side = Vector3.Dot(normal, center - eye);
            // An eye in the plane of the mirror gives no direction: no limit then.
            planes[i] = length < 1e-6f || Math.Abs(side) < 1e-5f * length ? new Vector4(0, 0, 0, 1)
                : PlaneAt(normal * (Math.Sign(side) / length), eye);
        }
        return planes;
    }

    // A reflection is its own inverse, so planes go through its transpose.
    private static Vector4 Reflect(in Matrix4x4 reflection, Vector4 plane)
    {
        Vector4 result = default;
        for (int column = 0; column < 4; column++)
            for (int row = 0; row < 4; row++)
                result[column] += reflection[row, column] * plane[row];
        return result;
    }

    /// <summary>The view through a mirror that covers the given window and cone of the viewer.</summary>
    public static MirrorView Through(in MirrorView viewer, Vector4 plane, Vector4 window, Vector4[] cone, float maxDistance)
    {
        Matrix4x4 reflection = Reflection(plane);
        return new MirrorView
        {
            View = viewer.View * reflection, Projection = viewer.Projection, Eye = reflection.MultiplyPoint3x4(viewer.Eye),
            Window = window, Plane = plane, Cone = Array.ConvertAll(cone, side => Reflect(reflection, side)), MaxDistance = maxDistance,
        };
    }

    /// <summary>
    /// Projects a mirror's four corners (in order around it) onto the screen and clips them to what the
    /// viewer sees. Returns the covered area as a share of the screen, 0 if nothing is visible.
    /// </summary>
    public static float Project(in MirrorView viewer, Vector3[] corners, out Vector4 window)
    {
        window = default;
        Span<Vector4> points = stackalloc Vector4[MaxCorners], clipped = stackalloc Vector4[MaxCorners];
        Matrix4x4 matrix = viewer.Projection * viewer.View;
        int count = corners.Length;
        for (int i = 0; i < count; i++)
        {
            points[i] = matrix * new Vector4(corners[i].x, corners[i].y, corners[i].z, 1);
        }
        // In front of the eye, then the four sides of the window. As planes over (x, y, z, w).
        Span<Vector4> sides = stackalloc Vector4[]
        {
            new Vector4(0, 0, 0, 1), new Vector4(1, 0, 0, -viewer.Window.x), new Vector4(-1, 0, 0, viewer.Window.z),
            new Vector4(0, 1, 0, -viewer.Window.y), new Vector4(0, -1, 0, viewer.Window.w),
        };
        for (int side = 0; side < sides.Length && count > 0; side++)
        {
            float bias = side == 0 ? -1e-3f : 0;
            int next = 0;
            for (int i = 0; i < count; i++)
            {
                Vector4 a = points[i], b = points[(i + 1) % count];
                float da = Vector4.Dot(sides[side], a) + bias, db = Vector4.Dot(sides[side], b) + bias;
                if (da >= 0)
                    clipped[next++] = a;
                if (da >= 0 != db >= 0)
                    clipped[next++] = a + (b - a) * (da / (da - db));
            }
            count = next;
            Span<Vector4> swap = points;
            points = clipped;
            clipped = swap;
        }
        if (count < 3)
            return 0;

        float area = 0;
        window = new Vector4(1, 1, -1, -1);
        for (int i = 0; i < count; i++)
        {
            Vector4 a = points[i] / points[i].w, b = points[(i + 1) % count] / points[(i + 1) % count].w;
            area += a.x * b.y - b.x * a.y;
            window = new Vector4(Math.Min(window.x, a.x), Math.Min(window.y, a.y), Math.Max(window.z, a.x), Math.Max(window.w, a.y));
        }
        // Shoelace gives twice the area, and the screen is 2 x 2.
        return Math.Abs(area) / 8;
    }

    /// <summary>View projection matrix whose frustum is only the window.</summary>
    public static Matrix4x4 Cropped(in MirrorView view)
    {
        float left = view.Window.x - WindowMargin, bottom = view.Window.y - WindowMargin;
        float width = view.Window.z + WindowMargin - left, height = view.Window.w + WindowMargin - bottom;
        Matrix4x4 crop = Matrix4x4.identity;
        crop.m00 = 2 / width;
        crop.m03 = -(2 * left + width) / width;
        crop.m11 = 2 / height;
        crop.m13 = -(2 * bottom + height) / height;
        return crop * view.Projection * view.View;
    }

    /// <summary>The planes of the cropped frustum, the mirror, its edges and the distance limit, facing inwards.</summary>
    public static Vector4[] Planes(in MirrorView view)
    {
        Vector4 backwards = view.View.GetRow(2);
        backwards.w += view.MaxDistance;
        Vector4 limit = view.MaxDistance > 0 ? backwards : new Vector4(0, 0, 0, 1);
        return [.. FrustumPlanes(Cropped(view)), view.Plane, limit, .. view.Cone];
    }

    /// <summary>The planes of a view projection matrix (not the GPU's version of it), facing inwards.</summary>
    public static Vector4[] FrustumPlanes(Matrix4x4 m)
    {
        Vector4 x = m.GetRow(0), y = m.GetRow(1), z = m.GetRow(2), w = m.GetRow(3);
        return [w + x, w - x, w + y, w - y, w + z, w - z];
    }

    /// <summary>
    /// How far the farthest corner of the view is from the eye, when nothing deeper than its limit is drawn.
    /// </summary>
    public static float Reach(in MirrorView view)
    {
        Matrix4x4 p = view.Projection;
        float x = Math.Max(Math.Abs(view.Window.x - WindowMargin + p.m02), Math.Abs(view.Window.z + WindowMargin + p.m02)) / Math.Abs(p.m00);
        float y = Math.Max(Math.Abs(view.Window.y - WindowMargin + p.m12), Math.Abs(view.Window.w + WindowMargin + p.m12)) / Math.Abs(p.m11);
        return view.MaxDistance * (float)Math.Sqrt(1 + x * x + y * y);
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
