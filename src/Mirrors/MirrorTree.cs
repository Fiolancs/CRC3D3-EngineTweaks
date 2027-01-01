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
    public long Key; // the way to it, from the camera through all mirrors
    public long ViewKey; // the same, but it stays after a jump of the camera
    public int Depth; // 1: in the camera's view
    /// <summary>For names and the log. Counts like the setting MaxRecursionDepth, 0 for a mirror in the camera's view.</summary>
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
/// Decides which mirrors of a picture are drawn: all that the camera sees, and those seen in them. Each costs a
/// culling and draw calls of its own, so the number of those in mirrors is limited, and the largest go first.
/// </summary>
internal static class MirrorTree
{
    private const float KeepShare = 0.8f; // of the minimum size, for a mirror that is drawn already
    private const int MaxNames = 4096;

    private static readonly HashSet<long> drawnBefore = [];
    private static readonly Dictionary<int, KnownCamera> knownCameras = []; // by instance ID
    // Only for the log: what the keys are, and which mirrors were seen in which.
    private record struct Named(Mirror_2DandOculus Mirror, Mirror_2DandOculus Outer, string Camera, int ShownDepth);
    private static readonly Dictionary<long, Named> named = [];
    private static readonly HashSet<(int Outer, int Inner)> pairs = [];
    private static readonly List<MirrorNode> waiting = [];

    /// <summary>What could be seen of each mirror.</summary>
    public static readonly MirrorMemory Memory = new() { WentOff = LogOff, CameBack = LogOn };

    /// <summary>The mirrors in the camera's view, also those that are not drawn.</summary>
    public static readonly List<MirrorNode> Roots = [];
    /// <summary>All that are drawn, each after the one it is seen in.</summary>
    public static readonly List<MirrorNode> Drawn = [];
    public static int Skipped { get; private set; }
    /// <summary>How many of the Roots are not drawn.</summary>
    public static int Hidden { get; private set; }

    public static void Clear()
    {
        Roots.Clear();
        Drawn.Clear();
        waiting.Clear();
        Skipped = Hidden = 0;
    }

    public static void Forget()
    {
        Clear();
        Memory.Forget();
        knownCameras.Clear();
        drawnBefore.Clear();
    }

    public static void Build(Camera camera)
    {
        Clear();
        MirrorView viewer = MirrorViews.ViewOf(camera);
        List<MirrorNode> inView = MirrorViews.FindIn(viewer, camera.cullingMask);
        inView.RemoveAll(node => MirrorViews.IsTooFar(node, viewer.Eye));
        if (inView.Count == 0)
            return;
        KnownCamera known = Know(camera);
        float pixels = camera.pixelWidth * camera.pixelHeight;
        foreach (MirrorNode node in inView)
            Add(node, Roots, known.Key, known.Id, pixels, camera);
        Hidden = Roots.Count - waiting.Count;
        int budget = MirrorViews.MaxDepth * waiting.Count;
        while (waiting.Count > 0)
        {
            if (budget-- <= 0)
            {
                Skipped += waiting.Count;
                break;
            }
            MirrorNode node = TakeNext();
            node.Drawn = true;
            node.Index = Drawn.Count;
            Drawn.Add(node);
            MirrorView from = node.Parent?.View ?? viewer;
            node.View = MirrorViews.Through(from, node.Mirror, node.Window, node.Outline, node.Corners);
            // None deeper is ever drawn. For the log they are counted all the same, to find out which there are.
            if (node.Depth >= MirrorViews.MaxDepth && !MirrorViews.LogChanges)
                continue;
            foreach (MirrorNode child in MirrorViews.FindIn(node.View, MirrorViews.MaskOf(node.Mirror), node))
                Add(child, node.Children, node.Key, node.ViewKey, pixels, camera);
        }
    }

    private static KnownCamera Know(Camera camera)
    {
        int id = camera.GetInstanceID();
        if (!knownCameras.TryGetValue(id, out KnownCamera known))
            knownCameras[id] = known = new KnownCamera(id);
        camera.transform.GetPositionAndRotation(out Vector3 position, out Quaternion rotation);
        known.Move(position, rotation, camera.fieldOfView);
        return known;
    }

    // The keys are those of what it is seen in.
    private static void Add(MirrorNode node, List<MirrorNode> mirrors, long outerKey, long outerViewKey, float screenPixels, Camera camera)
    {
        int id = node.Mirror.GetInstanceID();
        node.Key = KnownCamera.KeyInside(outerKey, id);
        node.ViewKey = KnownCamera.KeyInside(outerViewKey, id);
        if (MirrorViews.LogChanges)
            Name(node, camera);
        bool large = IsLargeEnough(node, node.Share * screenPixels);
        // No more of it can be visible than its size, so a small one isn't even counted.
        if (large || MirrorViews.LogChanges)
            mirrors.Add(node);
        if (large && node.Depth <= MirrorViews.MaxDepth && !Memory.IsHidden(node.Key, LimitOf(node), Time.unscaledTime))
            waiting.Add(node);
        else
            Skipped++;
    }

    // Those in the camera's view before all others.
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

    // The setting is only for mirrors in mirrors.
    private static float LimitOf(MirrorNode node) =>
        node.Depth == 1 ? 1 : Math.Max(1, MirrorViews.MinPixels) * (drawnBefore.Contains(node.Key) ? KeepShare : 1);

    // By its size on the screen. Memory knows if too few of its pixels were really visible for a while.
    private static bool IsLargeEnough(MirrorNode node, float pixels)
    {
        bool large = pixels >= LimitOf(node);
        if (large)
            drawnBefore.Add(node.Key);
        else
            drawnBefore.Remove(node.Key);
        return large;
    }

    /// <summary>How many pixels of a mirror were visible a few frames ago, whether it was drawn or not.</summary>
    public static void SetCount(long key, int pixels)
    {
        Memory.SetCount(key, pixels, Time.unscaledTime);
        if (MirrorViews.LogChanges && pixels > 0)
            LogPair(key, pixels);
    }

    /// <summary>Once per frame, after all counts.</summary>
    public static void Trim()
    {
        Memory.Trim(Time.unscaledTime);
        if (drawnBefore.Count > MaxNames)
            drawnBefore.Clear();
    }

    // ---- The log ----

    private static void Name(MirrorNode node, Camera camera)
    {
        if (named.Count > MaxNames)
            named.Clear();
        named[node.Key] = new Named(node.Mirror, node.Parent?.Mirror, camera.name, node.ShownDepth);
    }

    private static void LogOff(long key, float unseen) => LogChange(key, $"off, not seen for {unseen:0.00} s");

    private static void LogOn(long key, float unseen) => LogChange(key, $"on, was not seen for {unseen:0.00} s");

    private static void LogChange(long key, string change)
    {
        if (MirrorViews.LogChanges && named.TryGetValue(key, out Named node) && node.Mirror != null)
            Feature.Log.LogInfo($"Mirror '{node.Mirror.name}', camera '{node.Camera}', depth {node.ShownDepth}: {change}");
    }

    private static void LogPair(long key, int pixels)
    {
        if (!named.TryGetValue(key, out Named node) || node.Mirror == null || node.Outer == null
            || !pairs.Add((node.Outer.GetInstanceID(), node.Mirror.GetInstanceID())))
            return;
        Feature.Log.LogInfo($"Mirror pair: '{node.Mirror.name}' at {node.Mirror.transform.position} is seen in '{node.Outer.name}' at {node.Outer.transform.position}, {pixels} pixels, depth {node.ShownDepth}");
    }
}
