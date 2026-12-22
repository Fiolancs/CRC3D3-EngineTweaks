using System;
using CRC3D_RenderOptimize.Common;
using UnityEngine;

namespace CRC3D_RenderOptimize.Mirrors;

/// <summary>What one viewer sees, directly or through mirrors, limited to a part of the screen.</summary>
internal struct MirrorView
{
    public Matrix4x4 View, Projection;
    public Vector3 Eye;
    public Vector4 Window; // min x, min y, max x, max y in normalized device coordinates (-1..1)
    public Vector4[] Outline; // the lines around that part as planes over clip space, facing inwards. Null: only the window
    public Vector4 Plane;  // of the mirror looked through; only its front side can be seen
    public Vector4[] Cone; // from the eye through the mirror's edges. The window is only the rectangle around it.
    public float MaxDistance; // along the view direction, 0: no limit

    public static readonly Vector4 FullWindow = new(-1, -1, 1, 1);
}

/// <summary>Projection of mirrors. Nothing here calls into the engine, so test/ can run it without the game.</summary>
internal static class MirrorMath
{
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

    /// <summary>The view through a mirror that covers the given window, outline and cone of the viewer.</summary>
    public static MirrorView Through(in MirrorView viewer, Vector4 plane, Vector4 window, Vector4[] outline, Vector4[] cone, float maxDistance)
    {
        Matrix4x4 reflection = Reflection(plane);
        return new MirrorView
        {
            View = viewer.View * reflection,
            Projection = viewer.Projection,
            Eye = reflection.MultiplyPoint3x4(viewer.Eye),
            Window = window,
            Outline = outline,
            Plane = plane,
            Cone = Array.ConvertAll(cone, side => Reflect(reflection, side)),
            MaxDistance = maxDistance,
        };
    }

    /// <summary>
    /// Projects a mirror's four corners (in order around it) onto the screen and clips them to what the viewer sees:
    /// through another mirror, that is what lies in front of that one and inside its outline. Returns the covered area
    /// as a share of the screen, 0 if nothing is visible.
    /// </summary>
    public static float Project(in MirrorView viewer, Vector3[] corners, out Vector4 window, out Vector4[] outline)
    {
        window = default;
        outline = null;
        ReadOnlySpan<Vector4> sides = viewer.Outline ?? stackalloc Vector4[]
        {
            new Vector4(1, 0, 0, -viewer.Window.x), new Vector4(-1, 0, 0, viewer.Window.z),
            new Vector4(0, 1, 0, -viewer.Window.y), new Vector4(0, -1, 0, viewer.Window.w),
        };
        // Each cut adds one corner at most.
        int most = corners.Length + sides.Length + 2;
        Span<Vector4> points = stackalloc Vector4[most], spare = stackalloc Vector4[most];
        int count = corners.Length;
        for (int i = 0; i < count; i++)
            points[i] = new Vector4(corners[i].x, corners[i].y, corners[i].z, 1);
        Clip(ref points, ref spare, ref count, viewer.Plane);
        Matrix4x4 matrix = viewer.Projection * viewer.View;
        for (int i = 0; i < count; i++)
            points[i] = matrix * points[i];
        Clip(ref points, ref spare, ref count, new Vector4(0, 0, 0, 1), -1e-3f); // in front of the eye
        foreach (Vector4 side in sides)
            Clip(ref points, ref spare, ref count, side);
        if (count < 3)
            return 0;

        float area = 0;
        window = new Vector4(1, 1, -1, -1);
        for (int i = 0; i < count; i++)
            points[i] /= points[i].w;
        for (int i = 0; i < count; i++)
        {
            Vector4 a = points[i], b = points[(i + 1) % count];
            area += a.x * b.y - b.x * a.y;
            window = new Vector4(Math.Min(window.x, a.x), Math.Min(window.y, a.y), Math.Max(window.z, a.x), Math.Max(window.w, a.y));
        }
        outline = new Vector4[count];
        for (int i = 0; i < count; i++)
        {
            Vector4 a = points[i], b = points[(i + 1) % count];
            float x = (b.x - a.x) * Math.Sign(area), y = (b.y - a.y) * Math.Sign(area);
            float length = (float)Math.Sqrt(x * x + y * y);
            // Two corners in the same place give no direction: no limit then.
            outline[i] = length < 1e-6f ? new Vector4(0, 0, 0, 1) : new Vector4(-y, x, 0, y * a.x - x * a.y) / length;
        }
        // Shoelace gives twice the area, and the screen is 2 x 2.
        return Math.Abs(area) / 8;
    }

    // Cuts off what is behind a plane. The result is in points again.
    private static void Clip(ref Span<Vector4> points, ref Span<Vector4> spare, ref int count, Vector4 plane, float bias = 0)
    {
        int next = 0;
        for (int i = 0; i < count; i++)
        {
            Vector4 a = points[i], b = points[(i + 1) % count];
            float da = Vector4.Dot(plane, a) + bias, db = Vector4.Dot(plane, b) + bias;
            if (da >= 0)
                spare[next++] = a;
            if (da >= 0 != db >= 0)
                spare[next++] = a + (b - a) * (da / (da - db));
        }
        count = next;
        Span<Vector4> swap = points;
        points = spare;
        spare = swap;
    }

    /// <summary>A window in pixels: min x, min y, max x, max y, from the bottom of the screen.</summary>
    public static Vector4 Pixels(Vector4 window, int width, int height, int margin) => new(
        Math.Max(0, (float)Math.Floor((window.x + 1) / 2 * width) - margin), Math.Max(0, (float)Math.Floor((window.y + 1) / 2 * height) - margin),
        Math.Min(width, (float)Math.Ceiling((window.z + 1) / 2 * width) + margin), Math.Min(height, (float)Math.Ceiling((window.w + 1) / 2 * height) + margin));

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
        return [.. ViewMath.FrustumPlanes(Cropped(view)), view.Plane, limit, .. view.Cone];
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
}
