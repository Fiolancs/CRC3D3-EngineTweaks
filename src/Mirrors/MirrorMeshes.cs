using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using CRC3D_RenderOptimize.Common;
using UnityEngine;
using UnityEngine.Rendering;

namespace CRC3D_RenderOptimize.Mirrors;

/// <summary>
/// The meshes of the mirrors, for the DLL. Many are not rectangles: some are round, others several panes with wall between
/// them. A mirror whose mesh can't be used gets no reflection, and the log says why.
/// </summary>
internal static class MirrorMeshes
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CreateFunction(IntPtr vertices, IntPtr indices, int stride, int offset, int vertexCount, int indexSize, int first, int count, int baseVertex);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ReleaseFunction(int mesh);

    // By mesh, because the same room can exist several times. Below 0: can't be used.
    private static readonly Dictionary<Mesh, int> handles = [];
    private static readonly HashSet<int> refused = []; // mirrors that the log has named
    private static readonly List<Mesh> gone = [];
    private static CreateFunction create;
    private static ReleaseFunction release;

    public static void Prepare()
    {
        create = Native.Load<CreateFunction>("MirrorCreateMesh");
        release = Native.Load<ReleaseFunction>("MirrorReleaseMesh");
    }

    public static void Clear()
    {
        foreach (int handle in handles.Values)
            if (handle >= 0)
                release(handle);
        handles.Clear();
        refused.Clear();
    }

    /// <summary>What the DLL knows the mesh of a mirror by, or below 0 if it can't be used.</summary>
    public static int Of(Mirror_2DandOculus mirror)
    {
        Renderer renderer = MirrorViews.SurfaceOf(mirror).Renderer;
        Mesh mesh = renderer != null && renderer.TryGetComponent(out MeshFilter filter) ? filter.sharedMesh : null;
        if (mesh != null && !renderer.isPartOfStaticBatch && handles.TryGetValue(mesh, out int known) && known >= 0)
            return known;
        if (refused.Contains(mirror.GetInstanceID()))
            return -1;
        string problem = mesh == null ? "it has no mesh" : renderer.isPartOfStaticBatch ? "its mesh is merged with others" : null;
        int handle = -1;
        if (problem == null)
        {
            ReleaseGone();
            handle = Create(mesh, out problem);
            handles[mesh] = handle;
        }
        if (problem != null)
        {
            refused.Add(mirror.GetInstanceID());
            Feature.Log.LogError($"Mirror '{mirror.name}' gets no reflection: {problem}");
        }
        return handle;
    }

    // The first part: that is the one with the mirror's material.
    private static int Create(Mesh mesh, out string problem)
    {
        SubMeshDescriptor part = mesh.GetSubMesh(0);
        VertexAttributeFormat format = mesh.GetVertexAttributeFormat(VertexAttribute.Position);
        int dimension = mesh.GetVertexAttributeDimension(VertexAttribute.Position);
        problem = part.topology != MeshTopology.Triangles ? $"its mesh is made of {part.topology}"
            : format != VertexAttributeFormat.Float32 || dimension != 3 ? $"the positions in its mesh are {dimension} x {format}, not 3 x Float32" : null;
        if (problem != null)
            return -1;
        int stream = mesh.GetVertexAttributeStream(VertexAttribute.Position);
        int handle = create(mesh.GetNativeVertexBufferPtr(stream), mesh.GetNativeIndexBufferPtr(), mesh.GetVertexBufferStride(stream),
            mesh.GetVertexAttributeOffset(VertexAttribute.Position), mesh.vertexCount, mesh.indexFormat == IndexFormat.UInt16 ? 2 : 4,
            part.indexStart, part.indexCount, part.baseVertex);
        if (handle < 0)
            problem = handle == -1 ? "Unity gave no vertex and index buffers for its mesh" : "the buffers of its mesh are too small";
        return handle;
    }

    // Unity destroys the meshes of rooms that it unloads.
    private static void ReleaseGone()
    {
        foreach (Mesh mesh in handles.Keys)
            if (mesh == null)
                gone.Add(mesh);
        foreach (Mesh mesh in gone)
        {
            if (handles[mesh] >= 0)
                release(handles[mesh]);
            handles.Remove(mesh);
        }
        gone.Clear();
    }
}
