using System;
using CRC3D_RenderOptimize;
using UnityEngine;

// Follows random light paths eye -> mirror -> ... -> point, and checks that the point is inside the culling
// frustum of every view on the way. The path is built backwards by plain geometry, not with the tested matrices.
static class MirrorTest
{
    const float Limit = 30;
    static readonly System.Random random = new(1);
    static float R(float a, float b) => a + (float)random.NextDouble() * (b - a);
    static Vector3 V(float s) => new(R(-s, s), R(-s, s), R(-s, s));

    class Mirror { public Vector3 Center, Right, Up, Normal; public Vector4 Plane; public Vector3[] Corners; }

    static Mirror RandomMirror(Vector3 center, Vector3 towards)
    {
        var n = ((towards - center).normalized + V(.5f)).normalized;
        var right = Vector3.Cross(Math.Abs(n.y) > .9f ? Vector3.right : Vector3.up, n).normalized;
        var up = Vector3.Cross(n, right);
        right *= R(.1f, 2); up *= R(.1f, 2);
        return new Mirror { Center = center, Right = right, Up = up, Normal = n, Plane = MirrorMath.PlaneAt(n, center),
            Corners = [center - right - up, center + right - up, center + right + up, center - right + up] };
    }

    static Matrix4x4 Look(Vector3 eye, Vector3 at)
    {
        Vector3 f = (at - eye).normalized, r = Vector3.Cross(Vector3.up, f).normalized, u = Vector3.Cross(f, r);
        var m = Matrix4x4.identity;
        m.SetRow(0, new Vector4(r.x, r.y, r.z, -Vector3.Dot(r, eye)));
        m.SetRow(1, new Vector4(u.x, u.y, u.z, -Vector3.Dot(u, eye)));
        m.SetRow(2, new Vector4(-f.x, -f.y, -f.z, Vector3.Dot(f, eye)));
        return m;
    }

    // Depth of a point in a view whose near plane is the mirror: Unity's CalculateObliqueMatrix, -1 is nearest.
    static float ObliqueDepth(in MirrorView v, Vector3 point)
    {
        var p = v.Projection; Vector4 n = v.Plane; Vector4 r = v.View.GetRow(0), u = v.View.GetRow(1), b = v.View.GetRow(2);
        var c = new Vector4(n.x * r.x + n.y * r.y + n.z * r.z, n.x * u.x + n.y * u.y + n.z * u.z, n.x * b.x + n.y * b.y + n.z * b.z, n.x * v.Eye.x + n.y * v.Eye.y + n.z * v.Eye.z + n.w);
        var q = new Vector4((Math.Sign(c.x) + p.m02) / p.m00, (Math.Sign(c.y) + p.m12) / p.m11, -1, (1 + p.m22) / p.m23);
        c *= 2 / Vector4.Dot(c, q);
        var at = v.View * new Vector4(point.x, point.y, point.z, 1);
        return Vector4.Dot(c, at) / -at.z - 1;
    }

    // An eye close to a mirror, like in mirror_bug.rdc: 8.8 cm, while the game reflects 10 cm in front of the surface.
    static (int Wrong, int All) CloseOrder(bool limited)
    {
        int wrong = 0, all = 0;
        for (var i = 0; i < 20000; i++)
        {
            Vector3 normal = Vector3.back, surface = Vector3.zero, eye = new(R(-1.5f, 1.5f), R(-1, 1), i % 2 == 0 ? -.0885f : -R(.002f, 1));
            var plane = MirrorMath.PlaneAt(normal, surface + normal * (limited ? MirrorMath.LimitOffset(.1f, normal, surface, eye) : .1f));
            float t = 3.17f, near = .05f, far = 300; var p = Matrix4x4.zero; p.m00 = t * 9 / 16; p.m11 = t; p.m22 = -(far + near) / (far - near); p.m23 = -2 * far * near / (far - near); p.m32 = -1;
            var target = new Vector3(R(-1.5f, 1.5f), R(-1, 1), 0);
            var view = MirrorMath.Through(new MirrorView { View = Look(eye, target), Projection = p, Eye = eye, Window = MirrorView.FullWindow }, plane, MirrorView.FullWindow, [], 0);
            // Along the reflected ray, all in front of the mirror and its plane.
            var ray = (target - view.Eye).normalized; var start = -(plane.x * view.Eye.x + plane.y * view.Eye.y + plane.z * view.Eye.z + plane.w) / Vector3.Dot(ray, normal);
            float a = Math.Max(start, .1f) + R(.01f, 5), b = a + R(.1f, 5);
            all++; if (ObliqueDepth(view, view.Eye + ray * a) >= ObliqueDepth(view, view.Eye + ray * b)) wrong++;
        }
        return (wrong, all);
    }

    static int Main()
    {
        var (before, _) = CloseOrder(false); var (after, close) = CloseOrder(true);
        Console.WriteLine($"near and far swapped close to a mirror: {after} of {close} (with the game's fixed distance {before})");
        if (after != 0 || before < close / 2) return 1;
        int tooFar = 0, sweepMissed = 0, sweepNeeded = 0, coneCulled = 0, windowLeft = 0, paths = 0, failures = 0, culled = 0, all = 0, areaErrors = 0, areas = 0; var byDepth = new int[7];
        for (var scene = 0; scene < 20000; scene++)
        {
            var eye = V(3);
            var depth = random.Next(1, 7);
            var mirrors = new Mirror[depth];
            var at = eye;
            if (scene % 2 == 1)
            {   // Two large mirrors that face each other, looked at from between them.
                var axis = V(1).normalized; var gap = R(1, 4); eye = V(.3f);
                var pair = new[] { RandomMirror(axis * gap, eye), RandomMirror(axis * -gap, eye) };
                foreach (var mi in pair)
                {
                    var n = (((mi == pair[0] ? -1 : 1) * axis) + V(.03f)).normalized; var side = Vector3.Cross(Math.Abs(n.y) > .9f ? Vector3.right : Vector3.up, n).normalized;
                    mi.Normal = n; mi.Right = side * R(1, 3); mi.Up = Vector3.Cross(n, side) * R(1, 3); mi.Plane = MirrorMath.PlaneAt(n, mi.Center);
                    mi.Corners = [mi.Center - mi.Right - mi.Up, mi.Center + mi.Right - mi.Up, mi.Center + mi.Right + mi.Up, mi.Center - mi.Right + mi.Up];
                }
                for (var i = 0; i < depth; i++) mirrors[i] = pair[i % 2];
            }
            else for (var i = 0; i < depth; i++) { var c = at + V(4); mirrors[i] = RandomMirror(c, at); at = c; }
            float t = 1 / (float)Math.Tan(R(.3f, .8f)), aspect = R(.6f, 2), near = .05f, far = 300;
            var p = Matrix4x4.zero; p.m00 = t / aspect; p.m11 = t; p.m22 = -(far + near) / (far - near); p.m23 = -2 * far * near / (far - near); p.m32 = -1;
            var view = new MirrorView { View = Look(eye, mirrors[0].Center + V(.5f)), Projection = p, Eye = eye, Window = MirrorView.FullWindow };
            var root = view; var views = new MirrorView[depth]; var ok = true;
            for (var i = 0; i < depth && ok; i++)
            {
                var share = MirrorMath.Project(view, mirrors[i].Corners, out var window);
                ok = share > 0;
                if (i == 0 && scene % 20 == 0)
                {   // the area against counting pixels
                    var hits = 0; var inverse = root.Projection * root.View;
                    for (var k = 0; k < 40000; k++)
                    {
                        Vector2 s = new(R(-1, 1), R(-1, 1));
                        var dir = new Vector3(s.x * aspect / t, s.y / t, -1);
                        var m = root.View; Vector3 r = m.GetRow(0), u = m.GetRow(1), b = m.GetRow(2);
                        var d = r * dir.x + u * dir.y + b * dir.z;
                        var mi = mirrors[0]; var dist = Vector3.Dot(mi.Center - eye, mi.Normal) / Vector3.Dot(d, mi.Normal);
                        if (dist <= 0) continue;
                        var h = eye + d * dist - mi.Center;
                        if (Math.Abs(Vector3.Dot(h, mi.Right)) <= mi.Right.sqrMagnitude && Math.Abs(Vector3.Dot(h, mi.Up)) <= mi.Up.sqrMagnitude) hits++;
                    }
                    areas++; if (Math.Abs(hits / 40000f - share) > .015f) areaErrors++;
                }
                if (ok) views[i] = view = MirrorMath.Through(view, mirrors[i].Plane, window, MirrorMath.Cone(view.Eye, mirrors[i].Corners), Limit);
            }
            if (!ok) continue;
            for (var k = 0; k < 40; k++)
            {
                // Shoot a real ray from the eye through a screen position and bounce it.
                var m = root.View; Vector3 r = m.GetRow(0), u = m.GetRow(1), b = m.GetRow(2);
                var target = mirrors[0].Center + mirrors[0].Right * R(-1, 1) + mirrors[0].Up * R(-1, 1);
                var clip = root.Projection * root.View * new Vector4(target.x, target.y, target.z, 1);
                if (clip.w <= near || Math.Abs(clip.x) > clip.w || Math.Abs(clip.y) > clip.w) continue;
                Vector3 pos = eye, dir = (target - eye).normalized; var good = true; float length = 0;
                for (var i = 0; i < depth && good; i++)
                {
                    var mi = mirrors[i]; var facing = Vector3.Dot(dir, mi.Normal);
                    var dist = Vector3.Dot(mi.Center - pos, mi.Normal) / facing;
                    var hit = pos + dir * dist; var h = hit - mi.Center;
                    good = facing < -1e-4f && dist > 1e-3f && Math.Abs(Vector3.Dot(h, mi.Right)) <= mi.Right.sqrMagnitude && Math.Abs(Vector3.Dot(h, mi.Up)) <= mi.Up.sqrMagnitude;
                    if (!good) break;
                    length += dist; pos = hit; dir -= 2 * facing * mi.Normal;
                    // Everything along the reflected ray is visible in view i.
                    var point = pos + dir * R(.01f, 20);
                    paths++; byDepth[i + 1]++;
                              // The game draws nothing beyond this depth.
                    if (-(views[i].View * new Vector4(point.x, point.y, point.z, 1)).z > Limit) continue;
                    if (length > near && Vector3.Distance(views[i].Eye, point) > MirrorMath.Reach(views[i])) tooFar++;
                    // A sphere that passes the point on its way along a light.
                    var sweep = V(30); var from = point - sweep * R(0, 1);
                    if (length > near && !MirrorMath.Intersects(MirrorMath.Planes(views[i]), from, 2e-3f, sweep)) sweepMissed++;
                    if (length > near && !MirrorMath.Intersects(MirrorMath.Planes(views[i]), from, 2e-3f)) sweepNeeded++;
                    if (length > near && !MirrorMath.Intersects(MirrorMath.Planes(views[i]), point, 2e-3f)) failures++;
                }
            }
            // How much the window saves compared to the uncropped reflected frustum.
            var last = views[depth - 1]; var full = last; full.Window = MirrorView.FullWindow;
            var noCone = last; noCone.Cone = []; var window2 = MirrorMath.Planes(noCone); full.Cone = []; var tight = MirrorMath.Planes(last); var loose = MirrorMath.Planes(full);
            for (var k = 0; k < 20; k++) { var c = V(20); if (!MirrorMath.Intersects(loose, c, .3f)) continue; all++; if (!MirrorMath.Intersects(tight, c, .3f)) culled++; if (MirrorMath.Intersects(window2, c, .3f)) { windowLeft++; if (!MirrorMath.Intersects(tight, c, .3f)) coneCulled++; } }
        }
        Console.WriteLine($"{paths} points seen through mirrors (by depth: {string.Join(", ", byDepth[1..])}), wrongly culled: {failures}");
        Console.WriteLine($"area compared with counted pixels: {areas} mirrors, off by more than 1.5% of the screen: {areaErrors}");
        Console.WriteLine($"window and outline remove {100.0 * culled / Math.Max(1, all):0}% of what is in the uncropped reflected view");
        Console.WriteLine($"of what the rectangle leaves, the outline removes another {100.0 * coneCulled / Math.Max(1, windowLeft):0}%");
        Console.WriteLine($"visible points beyond the shadow distance: {tooFar}, swept spheres missed: {sweepMissed} (without the sweep {sweepNeeded})");
        return failures + areaErrors + tooFar + sweepMissed == 0 && sweepNeeded > 1000 && paths > 1000 ? 0 : 1;
    }
}
