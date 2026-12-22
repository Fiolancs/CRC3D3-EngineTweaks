using System;
using System.Collections.Generic;
using CRC3D_RenderOptimize.Common;
using UnityEngine;

namespace CRC3D_RenderOptimize.Mirrors;

/// <summary>
/// The game's culling, if it is the one that runs, only knows its own views. It hides rooms that are only seen in a
/// mirror inside a mirror, unless those views are registered with it like the game registers its mirrors.
/// </summary>
internal static class NestedViews
{
    private const int MaxViews = 8; // each draws the rooms once more
    private const float Timeout = 1f; // seconds, also until the next try. Same as for the game's mirrors.

    private sealed class View : IOcclusionViewSource
    {
        public Camera Camera; // only a name for the view, it never renders
        public long Key;
        public bool Registered;
        public float LastSeen, NextTry;
        private Matrix4x4 view, projection;
        private float fieldOfView;

        public void Set(Camera camera)
        {
            view = camera.worldToCameraMatrix;
            projection = camera.projectionMatrix;
            fieldOfView = camera.fieldOfView;
        }

        public bool TryGetOcclusionView(float fovExpansion, out Matrix4x4 viewProj, out Vector3 right, out Vector3 forward)
        {
            Matrix4x4 wider = projection;
            float scale = Mathf.Tan(fieldOfView * 0.5f * Mathf.Deg2Rad) / Mathf.Tan((fieldOfView + Math.Max(0, fovExpansion)) * 0.5f * Mathf.Deg2Rad);
            wider.m00 *= scale;
            wider.m11 *= scale;
            // An odd number of reflections turns the triangles around, and the game's shader does not expect that.
            bool mirrored = view.determinant > 0;
            viewProj = (mirrored ? Matrix4x4.Scale(new Vector3(-1, 1, 1)) : Matrix4x4.identity) * wider * view;
            Vector3 up = view.GetRow(1);
            forward = -(Vector3)view.GetRow(2);
            right = Vector3.Cross(up, forward);
            return true;
        }
    }

    private static readonly List<View> views = [];
    private static readonly Stack<Camera> spare = [];
    private static OcclusionCullingMgr manager;

    /// <summary>For each view that is rendered, with its camera set up.</summary>
    public static void Seen(long key, Camera camera)
    {
        // Whoever hides objects here also brings them back for every view.
        if (HiddenRenderers.Revealing != null)
            return;
        View view = views.Find(view => view.Key == key);
        if (view == null)
        {
            if (views.Count >= MaxViews)
                return;
            views.Add(view = new View { Key = key, Camera = NewCamera() });
        }
        view.Set(camera);
        view.LastSeen = Time.unscaledTime;
    }

    /// <summary>Once per frame, before anything renders.</summary>
    public static void Update()
    {
        OcclusionCullingMgr current = OcclusionCullingMgr.Instance;
        if (HiddenRenderers.Revealing != null || !ReferenceEquals(current, manager))
            Clear();
        manager = current;
        if (current == null)
            return;
        float now = Time.unscaledTime;
        for (int i = views.Count - 1; i >= 0; i--)
        {
            View view = views[i];
            if (now - view.LastSeen > Timeout)
            {
                Remove(view);
                views.RemoveAt(i);
            }
            else if (!view.Registered && now >= view.NextTry)
            {
                view.Registered = current.AddViewSourceCamera(view.Camera, view);
                view.NextTry = now + Timeout;
            }
        }
    }

    public static void Clear()
    {
        foreach (View view in views)
            Remove(view);
        views.Clear();
    }

    private static void Remove(View view)
    {
        if (view.Registered && manager != null)
            manager.RemoveViewSourceCamera(view.Camera);
        if (view.Camera != null)
            spare.Push(view.Camera);
    }

    private static Camera NewCamera()
    {
        while (spare.Count > 0)
        {
            Camera camera = spare.Pop();
            if (camera != null)
                return camera;
        }
        GameObject owner = new("Nested mirror view") { hideFlags = HideFlags.HideAndDontSave };
        UnityEngine.Object.DontDestroyOnLoad(owner);
        Camera created = owner.AddComponent<Camera>();
        created.enabled = false;
        return created;
    }
}
