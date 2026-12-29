using System;
using System.Collections.Generic;
using CRC3D3_EngineTweaks.Common;
using UnityEngine;
using UnityEngine.Rendering.Universal;

namespace CRC3D3_EngineTweaks.Mirrors;

/// <summary>A mirror as it appears in one view. The same mirror can appear in several.</summary>
internal sealed class MirrorNode
{
    public Mirror_2DandOculus Mirror;
    public long Key; // the way to it, from the main camera through all mirrors
    public int Depth; // 1: in the main camera's view
    /// <summary>For names and the log. Counts like the setting MaxRecursionDepth, 0 for a mirror in the main camera's view.</summary>
    public int ShownDepth => Depth - 1;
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
    public Camera Camera;
    public RenderingData Data;
}

/// <summary>
/// Decides which mirrors of a picture are drawn: all that the main camera sees, and those seen in them. Each costs a
/// culling and draw calls of its own, so the number of those in mirrors is limited, and the largest go first.
/// </summary>
internal static class MirrorTree
{
    private const float KeepShare = 0.8f; // of the minimum size, for a mirror that is drawn already
    private const int MaxNames = 4096;

    private static readonly HashSet<long> drawnBefore = [];
    // Only for the log: what the keys are, and which mirrors were seen in which.
    private static readonly Dictionary<long, MirrorNode> named = [];
    private static readonly HashSet<(int Outer, int Inner)> pairs = [];
    private static readonly List<MirrorNode> waiting = [];

    /// <summary>What could be seen of the mirrors in mirrors. Those in the main camera's view are chosen before, see MirrorViews.</summary>
    public static readonly MirrorMemory Memory = new();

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
    public static void Forget() => Memory.Forget();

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
            if (budget <= 0)
            {
                Skipped += waiting.Count;
                break;
            }
            MirrorNode node = TakeNext();
            node.Drawn = node.Depth > 1 || node.Share * pixels >= 1;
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
            // None deeper is ever drawn. For the log they are counted all the same, to find out which there are.
            if (node.Depth >= MirrorViews.MaxDepth && !MirrorViews.LogChanges)
                continue;
            foreach (MirrorViews.Sighting sighting in MirrorViews.FindInside(node.Mirror, node.View))
            {
                MirrorNode child = NodeOf(sighting, node);
                if (MirrorViews.LogChanges)
                    Name(child);
                bool large = IsLargeEnough(child, child.Share * pixels);
                // No more of it can be visible than its size, so a small one isn't even counted.
                if (large || MirrorViews.LogChanges)
                    node.Children.Add(child);
                if (large && child.Depth <= MirrorViews.MaxDepth && !Memory.IsHidden(child.Key, Time.unscaledTime))
                    waiting.Add(child);
                else
                    Skipped++;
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

    private static float LimitOf(long key) => Math.Max(1, MirrorViews.MinPixels) * (drawnBefore.Contains(key) ? KeepShare : 1);

    // By its size on the screen. Memory knows if too few of its pixels were really visible for a while.
    private static bool IsLargeEnough(MirrorNode node, float pixels)
    {
        bool large = pixels >= LimitOf(node.Key);
        if (large)
            drawnBefore.Add(node.Key);
        else
            drawnBefore.Remove(node.Key);
        return large;
    }

    /// <summary>How many pixels of a mirror were visible a few frames ago, whether it was drawn or not.</summary>
    public static void SetCount(long key, int pixels)
    {
        Memory.SetCount(key, pixels >= LimitOf(key), Time.unscaledTime);
        if (MirrorViews.LogChanges && pixels > 0 && named.TryGetValue(key, out MirrorNode node) && node.Mirror != null && node.Parent.Mirror != null
            && pairs.Add((node.Parent.Mirror.GetInstanceID(), node.Mirror.GetInstanceID())))
            Feature.Log.LogInfo($"Mirror pair: '{node.Mirror.name}' at {node.Mirror.transform.position} is seen in '{node.Parent.Mirror.name}' at {node.Parent.Mirror.transform.position}, {pixels} pixels, depth {node.ShownDepth}");
    }

    /// <summary>Once per frame, after all counts.</summary>
    public static void Trim()
    {
        Memory.Trim(Time.unscaledTime);
        if (drawnBefore.Count > MaxNames)
            drawnBefore.Clear();
    }

    private static void Name(MirrorNode node)
    {
        if (named.Count > MaxNames)
            named.Clear();
        named[node.Key] = new MirrorNode { Mirror = node.Mirror, Depth = node.Depth, Parent = new MirrorNode { Mirror = node.Parent.Mirror } };
    }
}
