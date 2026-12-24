using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using CRC3D_RenderOptimize.Common;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace CRC3D_RenderOptimize.Culling;

/// <summary>
/// The culling for mirrors. What a mirror shows is tested against the depth inside of it, and each mirror has its own
/// results, also when it is seen through another one. An object can be hidden in one view and visible in the next, so
/// it is switched right before Unity culls each of them. Before anything is drawn, all are back on.
/// Most of what a mirror draws for nothing are buildings and corridors that are partly behind it. Their boxes would
/// always be visible, so their meshes are tested in parts, see MeshParts.
/// </summary>
internal static unsafe partial class GpuCulling
{
    private const int MaxKnownViews = 1024;
    // While the camera turns, how much wider than the screen a view counts, and when it does. In degrees and metres per frame.
    private const float TurnGuard = 1.3f, GuardAngle = 0.05f, GuardDistance = 0.005f;

    private sealed class ViewState
    {
        public World World;
        public int Frame;
        public Dictionary<int, byte> Votes = [], Next = []; // for how many results in a row an object was hidden
    }

    private sealed class ViewRequest
    {
        public World World;
        public readonly List<(long Key, int Start, int Count)> Views = [];
        public readonly List<(int Index, bool HasParts)> Items = [];
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GroupFunction(DepthTests.Box* boxes, int count);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int FindInViewFunction(DepthTests.Box* boxes, int count, Vector4* planes, int planeCount, int* found);

    private sealed class MirrorCuller : ViewCuller
    {
        public override bool Enabled => CullMirrors && self.Works && Running && !viewsFailed;
        public override void Begin() => BeginViews();
        public override void Prepare(in InnerView view) => PrepareView(view);
        public override void End() => EndViews();
        public override void Test(CommandBuffer commands, int view) => DepthTests.TestView(commands, view);
        public override void Finish(CommandBuffer commands) => DepthTests.FinishViews(commands);
    }

    private static readonly MirrorCuller mirrorCuller = new();
    private static readonly Dictionary<long, ViewState> viewStates = [];
    private static readonly DepthTestUser viewTester = new(NoBoxes, ReceiveViews, viewStates.Clear, FailViews);
    private static readonly List<long> oldViews = [];
    private static readonly Stack<ViewRequest> spareViews = [];
    private static readonly Stopwatch viewWatch = new();
    private static GroupFunction group;
    private static FindInViewFunction findInView;
    private static DepthTests.BoxList viewBoxes;
    private static ViewRequest viewRequest;
    private static DepthTests.Content[] contents;
    private static DepthTests.Instance[] instances;
    private static int instanceCount;
    private static Vector3 lastPosition;
    private static Quaternion lastRotation;
    private static bool viewsFailed;

    // Since the last log line.
    private static long viewObjects, viewHidden, viewLate, viewSwitches;

    public static bool CullMirrors;
    /// <summary>Of the last frame with mirrors: background objects in all of them, and how many were hidden.</summary>
    public static (int Objects, int Hidden) InMirrors { get; private set; }

    private static void InstallViews()
    {
        group = Native.Load<GroupFunction>("CullGroup");
        findInView = Native.Load<FindInViewFunction>("CullFindInView");
        MeshParts.Install();
        viewBoxes ??= new DepthTests.BoxList();
        contents ??= new DepthTests.Content[DepthTests.Capacity];
        instances ??= new DepthTests.Instance[DepthTests.Capacity];
        viewsFailed = false;
        DepthTests.ViewsFailed = FailViews;
        DepthTests.Add(viewTester);
        ViewCuller.Current = mirrorCuller;
    }

    private static void UninstallViews()
    {
        ViewCuller.Current = null;
        DepthTests.ViewsFailed = null;
        DepthTests.Remove(viewTester);
        viewStates.Clear();
    }

    // Its boxes come with the mirrors, not with the main camera.
    private static object NoBoxes(DepthTests.BoxList boxes, ref RenderingData renderingData) => null;

    // Mirrors show everything again. The rest of the culling does not depend on this.
    private static void FailViews(string reason)
    {
        if (viewsFailed)
            return;
        viewsFailed = true;
        viewStates.Clear();
        Feature.Log.LogError($"No culling inside mirrors: {reason}");
    }

    private static void BeginViews()
    {
        viewWatch.Start();
        viewRequest = spareViews.Count > 0 ? spareViews.Pop() : new ViewRequest();
        viewRequest.World = world;
        viewBoxes.Clear();
        viewBoxes.MinPixels = MinPixels;
        bool moves = Quaternion.Angle(DepthTests.Rotation, lastRotation) > GuardAngle
            || (DepthTests.Position - lastPosition).sqrMagnitude > GuardDistance * GuardDistance;
        viewBoxes.Guard = moves ? TurnGuard : 1;
        lastPosition = DepthTests.Position;
        lastRotation = DepthTests.Rotation;
        instanceCount = 0;
        MeshParts.Update();
        InMirrors = default;
        fixed (DepthTests.Box* boxes = world.Boxes)
            group(boxes, world.Items.Length);
        viewWatch.Stop();
    }

    private static void PrepareView(in InnerView view)
    {
        viewWatch.Start();
        int count;
        fixed (DepthTests.Box* boxes = world.Boxes)
        fixed (Vector4* planes = view.Planes)
        fixed (int* found = inside)
            count = findInView(boxes, world.Items.Length, planes, view.Planes.Length, found);
        if (viewStates.TryGetValue(view.Key, out ViewState state) && (!ReferenceEquals(state.World, world) || Time.frameCount - state.Frame > MaxResultAge))
            state = null;
        int start = viewRequest.Items.Count, hiddenHere = 0;
        for (int i = 0; i < count; i++)
        {
            int index = inside[i];
            Candidate candidate = world.Items[index];
            if ((world.Flags[index] & Alive) == 0 || (view.Mask & (1 << candidate.Layer)) == 0 || candidate.Renderer == null
                || !viewBoxes.Add(world.Boxes[index].Center, world.Boxes[index].Extents))
                continue;
            DepthTests.Content content = contents[viewBoxes.Count - 1] = ContentOf(candidate);
            viewRequest.Items.Add((index, content.PartCount > 0));
            bool hide = state != null && state.Votes.TryGetValue(index, out byte votes) && votes >= HideAfter;
            if (hide)
                hiddenHere++;
            if (hide == (ShownState(candidate) == Visible))
                Switch(candidate, hide ? Off : Visible);
        }
        int added = viewRequest.Items.Count - start;
        viewRequest.Views.Add((view.Key, start, added));
        viewBoxes.AddView(view, start, added);
        InMirrors = (InMirrors.Objects + added, InMirrors.Hidden + hiddenHere);
        viewObjects += added;
        viewHidden += hiddenHere;
        viewWatch.Stop();
    }

    private static byte ShownState(Candidate candidate) => candidate.Shown ? candidate.ShownAs : candidate.State;

    // Until the main camera renders again, see HideAgain.
    private static void Switch(Candidate candidate, byte state)
    {
        byte from = ShownState(candidate);
        // Fresh, because the game may have changed it since the last read.
        if (candidate.State == Visible && !candidate.Shown && !candidate.NoShadow)
            candidate.ShadowMode = candidate.Renderer.shadowCastingMode;
        Write(candidate, state, from);
        candidate.ShownAs = state;
        viewSwitches++;
        if (candidate.Shown)
            return;
        candidate.Shown = true;
        shown.Add(candidate);
    }

    // Unity draws later on what it has culled now, so nothing may stay off that only one of the views had hidden.
    private static void EndViews()
    {
        viewWatch.Start();
        for (int i = shown.Count - 1; i >= 0; i--)
        {
            Candidate candidate = shown[i];
            if (candidate.ShownAs == Off && candidate.Renderer != null)
                Switch(candidate, Visible);
            if (candidate.State != Visible)
                continue;
            // The main camera sees it, so it is as it was.
            candidate.Shown = false;
            shown[i] = shown[^1];
            shown.RemoveAt(shown.Count - 1);
        }
        ViewRequest request = viewRequest;
        viewRequest = null;
        DepthTests.SubmitViews(viewBoxes, contents, instances, instanceCount, viewTester, request);
        viewWatch.Stop();
    }

    private static void ReceiveViews(object given, DepthTests.Test test, uint[] results, int start)
    {
        ViewRequest request = (ViewRequest)given;
        if (test != null && self.Works && Running && !viewsFailed && test.Frame >= validFrom && ReferenceEquals(request.World, world))
        {
            viewWatch.Start();
            foreach ((long key, int first, int count) in request.Views)
            {
                if (!viewStates.TryGetValue(key, out ViewState state))
                    viewStates[key] = state = new ViewState();
                if (!ReferenceEquals(state.World, world))
                    state.Votes.Clear();
                state.World = world;
                state.Frame = Time.frameCount;
                state.Next.Clear();
                for (int i = first; i < first + count; i++)
                {
                    (int index, bool hasParts) = request.Items[i];
                    uint result = results[start + i];
                    bool isSeen = (result & 3) == OnScreen && (!hasParts || (result & DepthTests.PartOnScreen) != 0);
                    bool isHidden = (result & 3) == Occluded || ((result & 3) == OnScreen && !isSeen);
                    state.Votes.TryGetValue(index, out byte votes);
                    // The bounds of an effect say little about its size a moment later.
                    if (isHidden && ((result & DepthTests.Tiny) == 0 || world.Items[index].Particles is null))
                        state.Next[index] = (byte)Math.Min(votes + 1, 200);
                    else if (votes >= HideAfter && isSeen)
                        viewLate++;
                }
                (state.Votes, state.Next) = (state.Next, state.Votes);
            }
            ForgetOldViews();
            viewWatch.Stop();
        }
        request.World = null;
        request.Views.Clear();
        request.Items.Clear();
        spareViews.Push(request);
    }

    private static void ForgetOldViews()
    {
        if (viewStates.Count <= MaxKnownViews)
            return;
        foreach (KeyValuePair<long, ViewState> pair in viewStates)
            if (Time.frameCount - pair.Value.Frame > MaxResultAge)
                oldViews.Add(pair.Key);
        foreach (long key in oldViews)
            viewStates.Remove(key);
        oldViews.Clear();
    }

    // The same in all views of a frame.
    private static DepthTests.Content ContentOf(Candidate candidate)
    {
        if (candidate.ContentFrame == Time.frameCount)
            return candidate.Content;
        candidate.ContentFrame = Time.frameCount;
        candidate.Content = default;
        // What moves is somewhere else when the result arrives, and only its box has room for that.
        if (candidate.StillFor < StillAfter || candidate.Particles is not null || candidate.Renderer.isPartOfStaticBatch)
            return default;
        if (candidate.Filter is null && !candidate.Renderer.TryGetComponent(out candidate.Filter))
            return default;
        Mesh mesh = candidate.Filter.sharedMesh;
        if (mesh == null)
            return default;
        MeshParts.Entry entry = MeshParts.Of(mesh);
        if (entry.Count == 0)
            return default;
        Matrix4x4 matrix = candidate.Renderer.localToWorldMatrix;
        instances[instanceCount] = new DepthTests.Instance { X = matrix.GetRow(0), Y = matrix.GetRow(1), Z = matrix.GetRow(2) };
        return candidate.Content = new DepthTests.Content { Instance = instanceCount++, FirstPart = entry.First, PartCount = entry.Count, Kind = entry.Kind };
    }

    private static string DescribeViewsAndReset(int perFrame)
    {
        if (viewObjects == 0)
            return "";
        return $", in mirrors hidden {(float)viewHidden / perFrame:0} of {(float)viewObjects / perFrame:0} objects/frame ({viewLate} late on screen, " +
            $"{(float)viewSwitches / perFrame:0} switches/frame, CPU {viewWatch.Elapsed.TotalMilliseconds / perFrame:0.00} ms/frame; {MeshParts.Describe()})";
    }

    private static void ResetViewCounts()
    {
        viewObjects = viewHidden = viewLate = viewSwitches = 0;
        viewWatch.Reset();
    }
}
