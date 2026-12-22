using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering.Universal;

namespace CRC3D_RenderOptimize.Mirrors;

/// <summary>A mirror as it appears in one view. The same mirror can appear in several.</summary>
internal sealed class MirrorNode
{
    public Mirror_2DandOculus Mirror;
    public long Key; // the way to it, from the main camera through all mirrors
    public int Depth; // 1: in the main camera's view
    public float Share; // of the screen
    public Vector4 Window;
    public Vector4[] Outline;
    public Vector3[] Corners;
    public MirrorNode Parent;
    public readonly List<MirrorNode> Children = [];

    // What is seen through it, if anything is drawn there. Otherwise the mirror looks switched off.
    public bool Drawn;
    public int Index; // in MirrorTree.Drawn
    public MirrorView View;
    public Vector4[] Planes;
    public Camera Camera;
    public RenderingData Data;
}

/// <summary>
/// Decides which mirrors of a picture are drawn: all that the main camera sees, and those seen in them. Each costs a
/// culling and draw calls of its own, so their number is limited, and the largest go first.
/// </summary>
internal static class MirrorTree
{
    private const float Hold = 0.3f; // seconds
    private const float KeepShare = 0.8f; // of the minimum size, for a mirror that is drawn already
    private const int MaxKnown = 1024;

    private sealed class Known
    {
        public float Counted = float.MinValue, SmallSince = -1;
        public bool Direct, Drawn;
        public float Limit => Math.Max(1, MirrorViews.MinPixels) * (Drawn ? KeepShare : 1);
    }

    private static readonly Dictionary<long, Known> known = [];
    private static readonly List<MirrorNode> waiting = [];
    private static readonly List<long> old = [];

    /// <summary>The mirrors in the main camera's view.</summary>
    public static readonly List<MirrorNode> Roots = [];
    /// <summary>All that are drawn, each after the one it is seen in.</summary>
    public static readonly List<MirrorNode> Drawn = [];
    public static int Skipped { get; private set; }

    public static void Clear()
    {
        Roots.Clear();
        Drawn.Clear();
        waiting.Clear();
        Skipped = 0;
    }

    /// <summary>The main camera is somewhere else, so nothing is known about what it sees.</summary>
    public static void Forget() => known.Clear();

    public static void Build(Camera screen, IEnumerable<Mirror_2DandOculus> mirrors)
    {
        Clear();
        MirrorView viewer = MirrorViews.ViewOf(screen);
        float pixels = screen.pixelWidth * screen.pixelHeight;
        foreach (Mirror_2DandOculus mirror in mirrors)
            if (MirrorViews.Find(viewer, mirror, out MirrorViews.Sighting sighting))
                Roots.Add(NodeOf(sighting, null));
        int budget = MirrorViews.MaxDepth * Roots.Count;
        waiting.AddRange(Roots);
        while (waiting.Count > 0)
        {
            MirrorNode node = TakeNext();
            node.Drawn = node.Depth <= MirrorViews.MaxDepth && budget > 0 && IsLargeEnough(node, node.Share * pixels);
            if (!node.Drawn)
            {
                Skipped++;
                continue;
            }
            budget--;
            node.Index = Drawn.Count;
            Drawn.Add(node);
            MirrorView from = node.Parent?.View ?? viewer;
            node.View = MirrorViews.Through(from, node.Mirror, node.Window, node.Outline, node.Corners);
            node.Planes = MirrorMath.Planes(node.View);
            foreach (MirrorViews.Sighting sighting in MirrorViews.FindInside(node.Mirror, node.View))
            {
                MirrorNode child = NodeOf(sighting, node);
                node.Children.Add(child);
                waiting.Add(child);
            }
        }
    }

    private static MirrorNode NodeOf(in MirrorViews.Sighting sighting, MirrorNode parent)
    {
        return new MirrorNode
        {
            Mirror = sighting.Mirror,
            Parent = parent,
            Depth = parent == null ? 1 : parent.Depth + 1,
            Key = parent == null ? sighting.Mirror.GetInstanceID() : parent.Key * 1000003 + sighting.Mirror.GetInstanceID(),
            Share = sighting.Share,
            Window = sighting.Window,
            Outline = sighting.Outline,
            Corners = sighting.Corners,
        };
    }

    // Those in the main camera's view before all others.
    private static MirrorNode TakeNext()
    {
        int best = 0;
        for (int i = 1; i < waiting.Count; i++)
        {
            MirrorNode a = waiting[i], b = waiting[best];
            if (a.Depth == 1 != (b.Depth == 1) ? a.Depth == 1 : a.Share > b.Share)
                best = i;
        }
        MirrorNode next = waiting[best];
        waiting.RemoveAt(best);
        return next;
    }

    // ---- Too small to be drawn ----

    // By its size on the screen at once, and by the pixels that were really visible once they have been too few for a while.
    private static bool IsLargeEnough(MirrorNode node, float pixels)
    {
        if (!known.TryGetValue(node.Key, out Known mirror))
            known[node.Key] = mirror = new Known { Direct = node.Depth == 1 };
        float now = Time.unscaledTime;
        bool hidden = now - mirror.Counted <= Hold && mirror.SmallSince >= 0 && now - mirror.SmallSince > Hold;
        return mirror.Drawn = pixels >= mirror.Limit && !hidden;
    }

    /// <summary>How many pixels of a mirror were visible a few frames ago, whether it was drawn or not.</summary>
    public static void SetCount(long key, int pixels)
    {
        if (!known.TryGetValue(key, out Known mirror))
            return;
        float now = Time.unscaledTime;
        if (now - mirror.Counted > Hold)
            mirror.SmallSince = -1;
        mirror.Counted = now;
        // One that is hidden from the main camera and still chosen is about to come into view, see MirrorViews.Choose.
        bool small = pixels < mirror.Limit && !(mirror.Direct && pixels == 0);
        mirror.SmallSince = !small ? -1 : mirror.SmallSince < 0 ? now : mirror.SmallSince;
        if (known.Count <= MaxKnown)
            return;
        foreach (KeyValuePair<long, Known> other in known)
            if (now - other.Value.Counted > Hold)
                old.Add(other.Key);
        foreach (long other in old)
            known.Remove(other);
        old.Clear();
    }
}
