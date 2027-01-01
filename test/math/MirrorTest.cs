using System;
using System.Collections.Generic;
using CRC3D3_EngineTweaks.Common;
using CRC3D3_EngineTweaks.Mirrors;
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
        Vector3 n = ((towards - center).normalized + V(.5f)).normalized;
        Vector3 right = Vector3.Cross(Math.Abs(n.y) > .9f ? Vector3.right : Vector3.up, n).normalized;
        Vector3 up = Vector3.Cross(n, right);
        right *= R(.1f, 2); up *= R(.1f, 2);
        return new Mirror { Center = center, Right = right, Up = up, Normal = n, Plane = MirrorMath.PlaneAt(n, center),
            Corners = [center - right - up, center + right - up, center + right + up, center - right + up] };
    }

    // What the game's culling gets. Its margin can be made smaller, to see that this test notices when a visible point is lost.
    static Vector4[] PlanesOf(in MirrorView view, float cut = 0)
    {
        Vector4[] planes = new Vector4[MirrorMath.MaxPlanes]; MirrorView used = view;
        if (cut > 0 && view.Outline != null) used.Outline = Array.ConvertAll(view.Outline, e => e.x == 0 && e.y == 0 ? e : new Vector4(e.x, e.y, 0, e.w - cut));
        int count = MirrorMath.CullingPlanes(used, planes); sides[count - 2]++;
        foreach (Vector4 plane in planes.AsSpan(0, count))
            if (Math.Abs(((Vector3)plane).magnitude - 1) > 1e-3f) notNormal++;
        return planes[..count];
    }
    static readonly int[] sides = new int[MirrorMath.MaxPlanes - 1];
    static int notNormal, cutLost, tooManyEdges;

    static Matrix4x4 Look(Vector3 eye, Vector3 at)
    {
        Vector3 f = (at - eye).normalized, r = Vector3.Cross(Vector3.up, f).normalized, u = Vector3.Cross(f, r);
        Matrix4x4 m = Matrix4x4.identity;
        m.SetRow(0, new Vector4(r.x, r.y, r.z, -Vector3.Dot(r, eye)));
        m.SetRow(1, new Vector4(u.x, u.y, u.z, -Vector3.Dot(u, eye)));
        m.SetRow(2, new Vector4(-f.x, -f.y, -f.z, Vector3.Dot(f, eye)));
        return m;
    }

    // Depth of a point in a view whose near plane is the mirror: Unity's CalculateObliqueMatrix, -1 is nearest.
    static float ObliqueDepth(in MirrorView v, Vector3 point)
    {
        Matrix4x4 p = v.Projection; Vector4 n = v.Plane; Vector4 r = v.View.GetRow(0), u = v.View.GetRow(1), b = v.View.GetRow(2);
        Vector4 c = new(n.x * r.x + n.y * r.y + n.z * r.z, n.x * u.x + n.y * u.y + n.z * u.z, n.x * b.x + n.y * b.y + n.z * b.z, n.x * v.Eye.x + n.y * v.Eye.y + n.z * v.Eye.z + n.w);
        Vector4 q = new((Math.Sign(c.x) + p.m02) / p.m00, (Math.Sign(c.y) + p.m12) / p.m11, -1, (1 + p.m22) / p.m23);
        c *= 2 / Vector4.Dot(c, q);
        Vector4 at = v.View * new Vector4(point.x, point.y, point.z, 1);
        return Vector4.Dot(c, at) / -at.z - 1;
    }

    // An eye close to a mirror, like in mirror_bug.rdc: 8.8 cm, while the game reflects 10 cm in front of the surface.
    static (int Wrong, int All) CloseOrder(bool limited)
    {
        int wrong = 0, all = 0;
        for (int i = 0; i < 20000; i++)
        {
            Vector3 normal = Vector3.back, surface = Vector3.zero, eye = new(R(-1.5f, 1.5f), R(-1, 1), i % 2 == 0 ? -.0885f : -R(.002f, 1));
            Vector4 plane = MirrorMath.PlaneAt(normal, surface + normal * (limited ? MirrorMath.LimitOffset(.1f, normal, surface, eye) : .1f));
            float t = 3.17f, near = .05f, far = 300; Matrix4x4 p = Matrix4x4.zero; p.m00 = t * 9 / 16; p.m11 = t; p.m22 = -(far + near) / (far - near); p.m23 = -2 * far * near / (far - near); p.m32 = -1;
            Vector3 target = new(R(-1.5f, 1.5f), R(-1, 1), 0);
            MirrorView view = MirrorMath.Through(new MirrorView { View = Look(eye, target), Projection = p, Eye = eye, Window = MirrorView.FullWindow }, plane, MirrorView.FullWindow, null, 0);
            // Along the reflected ray, all in front of the mirror and its plane.
            Vector3 ray = (target - view.Eye).normalized; float start = -(plane.x * view.Eye.x + plane.y * view.Eye.y + plane.z * view.Eye.z + plane.w) / Vector3.Dot(ray, normal);
            float a = Math.Max(start, .1f) + R(.01f, 5), b = a + R(.1f, 5);
            all++; if (ObliqueDepth(view, view.Eye + ray * a) >= ObliqueDepth(view, view.Eye + ray * b)) wrong++;
        }
        return (wrong, all);
    }

    // Counts as they come from the GPU, one a frame and three frames late.
    static bool Memory()
    {
        int failed = 0;
        void Expect(bool ok, string what) { if (!ok) { failed++; Console.WriteLine($"FAIL memory: {what}"); } }
        // When a mirror is on, if it is really visible at these times.
        static (List<(float Time, bool On)>, MirrorMemory) Play(float delay, float length, Func<float, bool> visible, Func<float, bool> inView = null)
        {
            int off = 0, back = 0; MirrorMemory memory = new() { Delay = delay, WentOff = (_, _) => off++, CameBack = (_, _) => back++ }; List<(float, bool)> result = []; Queue<bool?> late = new([null, null, null]);
            for (int i = 0; i < length * 60; i++)
            {
                float now = 100 + i / 60f; bool? count = late.Dequeue();
                if (count is { } seen) memory.SetCount(7, seen ? 1 : 0, now);
                bool present = inView?.Invoke(now - 100) ?? true;
                if (present) result.Add((now - 100, !memory.IsHidden(7, 1, now)));
                late.Enqueue(present ? visible(now - 100) : null);
            }
            if (off - back is not (0 or 1) && inView == null) throw new InvalidOperationException($"{off} times off, {back} times back");
            return (result, memory);
        }
        (List<(float Time, bool On)> frames, MirrorMemory _) = Play(.3f, 3, _ => true);
        Expect(frames.TrueForAll(f => f.On), "a visible one is always on, also before its first count");
        (frames, _) = Play(.3f, 3, t => t < 1);
        Expect(frames.TrueForAll(f => f.On ? f.Time < 1.4f : f.Time > 1.3f), "goes off after the delay");
        (frames, _) = Play(.3f, 3, t => t < 1 || t > 2);
        Expect(frames.TrueForAll(f => f.On || (f.Time > 1.3f && f.Time < 2.1f)), "back a few frames after it can be seen");
        (frames, MirrorMemory memory) = Play(.3f, 3, t => t % .4f > .2f);
        Expect(frames.TrueForAll(f => f.On), "short gaps do not switch it"); Expect(memory.Describe().StartsWith("0 went off"), "nothing went off");
        (frames, memory) = Play(.1f, 3, t => t % .4f > .2f);
        string text = memory.Describe(); Expect(frames.Exists(f => !f.On) && !text.StartsWith("0 went off") && !text.Contains(" 0 of them back"), "too short a delay shows in the log line");
        (frames, _) = Play(.3f, 4, _ => false, t => t < 1 || t > 2);
        Expect(!frames.Find(f => f.Time > .9f).On && frames.Find(f => f.Time > 2).On && !frames[^1].On, "new again after it was out of the view");
        (frames, _) = Play(0, 1, _ => false);
        Expect(frames[2].On && !frames[5].On, "no delay: off with the first count");
        MirrorMemory other = new() { Delay = .3f }; other.SetCount(1, 1, 1); Expect(!other.IsSeen(1, 1), "counts of others are ignored");
        other.IsHidden(1, 1, 1); Expect(!other.IsSeen(1, 1), "new is not seen"); other.SetCount(1, 1, 1.1f); Expect(other.IsSeen(1, 1.2f) && !other.IsSeen(1, 2), "seen");
        // Side by side with the same counts, as a mirror in the camera's view and one in a mirror.
        MirrorMemory limits = new() { Delay = 0 }; limits.IsHidden(1, 1, 1); limits.IsHidden(2, 100, 1); limits.SetCount(1, 99, 1); limits.SetCount(2, 99, 1);
        Expect(limits.IsSeen(1, 1) && !limits.IsHidden(1, 1, 1) && !limits.IsSeen(2, 1) && limits.IsHidden(2, 100, 1), "each has its own minimum"); limits.SetCount(2, 100, 1.1f); Expect(limits.IsSeen(2, 1.1f), "exactly the minimum is seen");
        Console.WriteLine($"memory of mirrors: {(failed == 0 ? "ok" : "FAILED")}, for example: {text}");
        return failed == 0;
    }

    // Two cameras see the same mirror, hidden for the first and visible for the second. Then only the first one jumps.
    static bool MemoryPerCamera()
    {
        const int mirror = 7; MirrorMemory memory = new() { Delay = 0 }; KnownCamera first = new(1), second = new(2); int failed = 0;
        long KeyOf(KnownCamera camera, float x) { camera.Move(new Vector3(x, 0, 0), Quaternion.identity, 60); return KnownCamera.KeyInside(camera.Key, mirror); }
        void Expect(bool ok, string what) { if (!ok) { failed++; Console.WriteLine($"FAIL memory per camera: {what}"); } }
        long hidden = KeyOf(first, 0), seen = KeyOf(second, 0);
        memory.IsHidden(hidden, 1, 1); memory.IsHidden(seen, 1, 1); memory.SetCount(hidden, 0, 1); memory.SetCount(seen, 1, 1);
        Expect(memory.IsHidden(hidden, 1, 1) && !memory.IsHidden(seen, 1, 1), "each has its own counts");
        Expect(KeyOf(first, 1.5f) == hidden && memory.IsHidden(KeyOf(first, 3), 1, 1), "a walking camera remembers");
        long jumped = KeyOf(first, 30);
        Expect(!memory.IsHidden(jumped, 1, 1), "after a jump its mirrors are new");
        memory.SetCount(hidden, 0, 1.1f);
        Expect(!memory.IsHidden(jumped, 1, 1.1f), "a late count from before the jump does not hide them");
        Expect(KeyOf(second, 0) == seen && memory.IsSeen(seen, 1.1f), "the other camera still remembers");
        Console.WriteLine($"memory per camera: {(failed == 0 ? "ok" : "FAILED")}, keys {hidden} and {seen}, after the jump {jumped}");
        return failed == 0;
    }

    static int Main()
    {
        if (!Memory() || !MemoryPerCamera()) return 1;
        (int before, int _) = CloseOrder(false); (int after, int close) = CloseOrder(true);
        Console.WriteLine($"near and far swapped close to a mirror: {after} of {close} (with the game's fixed distance {before})");
        if (after != 0 || before < close / 2) return 1;
        int sweepMissed = 0, sweepNeeded = 0, edgeCulled = 0, windowLeft = 0, paths = 0, failures = 0, culled = 0, all = 0, areaErrors = 0, areas = 0; double counted = 0, outlined = 0, boxed = 0; int[] byDepth = new int[7];
        for (int scene = 0; scene < 20000; scene++)
        {
            Vector3 eye = V(3);
            int depth = random.Next(1, 7);
            Mirror[] mirrors = new Mirror[depth];
            Vector3 at = eye;
            if (scene % 2 == 1)
            {   // Two large mirrors that face each other, looked at from between them.
                Vector3 axis = V(1).normalized; float gap = R(1, 4); eye = V(.3f);
                Mirror[] pair = new[] { RandomMirror(axis * gap, eye), RandomMirror(axis * -gap, eye) };
                foreach (Mirror mi in pair)
                {
                    Vector3 n = (((mi == pair[0] ? -1 : 1) * axis) + V(.03f)).normalized; Vector3 side = Vector3.Cross(Math.Abs(n.y) > .9f ? Vector3.right : Vector3.up, n).normalized;
                    mi.Normal = n; mi.Right = side * R(1, 3); mi.Up = Vector3.Cross(n, side) * R(1, 3); mi.Plane = MirrorMath.PlaneAt(n, mi.Center);
                    mi.Corners = [mi.Center - mi.Right - mi.Up, mi.Center + mi.Right - mi.Up, mi.Center + mi.Right + mi.Up, mi.Center - mi.Right + mi.Up];
                }
                for (int i = 0; i < depth; i++) mirrors[i] = pair[i % 2];
            }
            else for (int i = 0; i < depth; i++) { Vector3 c = at + V(4); mirrors[i] = RandomMirror(c, at); at = c; }
            float t = 1 / (float)Math.Tan(R(.3f, .8f)), aspect = R(.6f, 2), near = .05f, far = 300;
            Matrix4x4 p = Matrix4x4.zero; p.m00 = t / aspect; p.m11 = t; p.m22 = -(far + near) / (far - near); p.m23 = -2 * far * near / (far - near); p.m32 = -1;
            MirrorView view = new() { View = Look(eye, mirrors[0].Center + V(.5f)), Projection = p, Eye = eye, Window = MirrorView.FullWindow };
            MirrorView root = view; MirrorView[] views = new MirrorView[depth]; bool ok = true;
            for (int i = 0; i < depth && ok; i++)
            {
                float share = MirrorMath.Project(view, mirrors[i].Corners, out Vector4 window, out Vector4[] outline);
                ok = share > 0 && Vector3.Dot(view.Eye - mirrors[i].Center, mirrors[i].Normal) > 0; // like the game, only from the front
                if (ok && scene % 20 < 2)
                {   // the area against counting pixels, through all mirrors before this one
                    const int rays = 40000; int hits = 0;
                    Matrix4x4 m = root.View; Vector3 r = m.GetRow(0), u = m.GetRow(1), b = m.GetRow(2);
                    for (int k = 0; k < rays; k++)
                    {
                        Vector3 pos = eye, d = r * (R(-1, 1) * aspect / t) + u * (R(-1, 1) / t) - b; bool hit = true;
                        for (int l = 0; l <= i && hit; l++)
                        {
                            Mirror mi = mirrors[l]; float facing = Vector3.Dot(d, mi.Normal), dist = Vector3.Dot(mi.Center - pos, mi.Normal) / facing; Vector3 h = pos + d * dist - mi.Center;
                            hit = dist > 0 && Math.Abs(Vector3.Dot(h, mi.Right)) <= mi.Right.sqrMagnitude && Math.Abs(Vector3.Dot(h, mi.Up)) <= mi.Up.sqrMagnitude;
                            pos += d * dist; d -= 2 * facing * mi.Normal;
                        }
                        if (hit) hits++;
                    }
                    float real = (float)hits / rays; areas++; if (Math.Abs(real - share) > 5 * Math.Sqrt(share * (1 - share) / rays) + 2e-4f) areaErrors++;
                    MirrorView box = view; box.Outline = null; box.Plane = default;
                    if (i > 0) { counted += real; outlined += share; boxed += MirrorMath.Project(box, mirrors[i].Corners, out _, out _); }
                }
                if (ok) views[i] = view = MirrorMath.Through(view, mirrors[i].Plane, window, outline, Limit);
            }
            if (!ok) continue;
            for (int k = 0; k < 40; k++)
            {
                // Shoot a real ray from the eye through a screen position and bounce it.
                Matrix4x4 m = root.View; Vector3 r = m.GetRow(0), u = m.GetRow(1), b = m.GetRow(2);
                Vector3 target = mirrors[0].Center + mirrors[0].Right * R(-1, 1) + mirrors[0].Up * R(-1, 1);
                Vector4 clip = root.Projection * root.View * new Vector4(target.x, target.y, target.z, 1);
                if (clip.w <= near || Math.Abs(clip.x) > clip.w || Math.Abs(clip.y) > clip.w) continue;
                Vector3 pos = eye, dir = (target - eye).normalized; bool good = true; float length = 0;
                for (int i = 0; i < depth && good; i++)
                {
                    Mirror mi = mirrors[i]; float facing = Vector3.Dot(dir, mi.Normal);
                    float dist = Vector3.Dot(mi.Center - pos, mi.Normal) / facing;
                    Vector3 hit = pos + dir * dist; Vector3 h = hit - mi.Center;
                    good = facing < -1e-4f && dist > 1e-3f && Math.Abs(Vector3.Dot(h, mi.Right)) <= mi.Right.sqrMagnitude && Math.Abs(Vector3.Dot(h, mi.Up)) <= mi.Up.sqrMagnitude;
                    if (!good) break;
                    length += dist; pos = hit; dir -= 2 * facing * mi.Normal;
                    // Everything along the reflected ray is visible in view i.
                    Vector3 point = pos + dir * R(.01f, 20);
                    paths++; byDepth[i + 1]++;
                              // The game draws nothing beyond this depth.
                    if (-(views[i].View * new Vector4(point.x, point.y, point.z, 1)).z > Limit) continue;
                    // A sphere that passes the point on its way along a light.
                    Vector3 sweep = V(30); Vector3 from = point - sweep * R(0, 1);
                    if (length > near && !ViewMath.Intersects(PlanesOf(views[i]), from, 2e-3f, sweep)) sweepMissed++;
                    if (length > near && !ViewMath.Intersects(PlanesOf(views[i]), from, 2e-3f)) sweepNeeded++;
                    if (length > near && !ViewMath.Intersects(PlanesOf(views[i], .06f), point, 2e-3f)) cutLost++;
                    if (views[i].Outline.Length > MirrorMath.MaxPlanes - 2) tooManyEdges++;
                    if (length > near && !ViewMath.Intersects(PlanesOf(views[i]), point, 2e-3f)) failures++;
                }
            }
            // How much the window saves compared to the uncropped reflected frustum.
            MirrorView last = views[depth - 1]; MirrorView full = last; full.Window = MirrorView.FullWindow;
            full.Outline = null; MirrorView noOutline = last; noOutline.Outline = null;
            Vector4[] window2 = PlanesOf(noOutline), tight = PlanesOf(last), loose = PlanesOf(full);
            for (int k = 0; k < 20; k++) { Vector3 c = V(20); if (!ViewMath.Intersects(loose, c, .3f)) continue; all++; if (!ViewMath.Intersects(tight, c, .3f)) culled++; if (ViewMath.Intersects(window2, c, .3f)) { windowLeft++; if (!ViewMath.Intersects(tight, c, .3f)) edgeCulled++; } }
        }
        Console.WriteLine($"{paths} points seen through mirrors (by depth: {string.Join(", ", byDepth[1..])}), wrongly culled: {failures}");
        Console.WriteLine($"area compared with counted pixels: {areas} mirrors, off by more than chance: {areaErrors}. Mirrors in mirrors: outline {100 * (outlined / counted - 1):+0.0;-0.0}%, rectangle {100 * (boxed / counted - 1):+0.0;-0.0}%");
        Console.WriteLine($"window and outline remove {100.0 * culled / Math.Max(1, all):0}% of what is in the uncropped reflected view");
        Console.WriteLine($"of what the rectangle leaves, the outline removes another {100.0 * edgeCulled / Math.Max(1, windowLeft):0}%");
        Console.WriteLine($"swept spheres missed: {sweepMissed} (without the sweep {sweepNeeded})");
        Console.WriteLine($"culling volumes by number of sides: {string.Join(", ", sides)}; points with too many edges to fit: {tooManyEdges}; planes that are not normalized: {notNormal}; lost with sides that are too tight on purpose: {cutLost}");
        return failures + areaErrors + sweepMissed + notNormal == 0 && cutLost > 1000 && sweepNeeded > 1000 && paths > 1000 ? 0 : 1;
    }
}
