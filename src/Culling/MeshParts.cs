using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using CRC3D_RenderOptimize.Common;
using UnityEngine;
using UnityEngine.Rendering;

namespace CRC3D_RenderOptimize.Culling;

/// <summary>
/// Meshes cut into parts of a few triangles (native/clusters.cpp). A building is always partly in view, its parts are not.
/// </summary>
internal static unsafe class MeshParts
{
    private const int ReadsPerFrame = 4; // each one waits for the render thread

    /// <summary>Where the parts of a mesh are. The count is 0 as long as there are none.</summary>
    public sealed class Entry
    {
        public int First, Count, Kind;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ReadFunction(int id, IntPtr vertices, int stride, int offset, int format, IntPtr indices, int indexSize, int* ranges, int rangeCount);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int TakeFunction(out int id, out int first, out int count, out int kind);

    private static readonly Dictionary<Mesh, Entry> entries = [];
    private static readonly List<Entry> asked = []; // the ID is the index
    private static readonly Queue<Mesh> waiting = [];
    private static ReadFunction read;
    private static TakeFunction take;
    private static int ready;
    private static long parts;

    public static void Install()
    {
        read = Native.Load<ReadFunction>("ClusterRead");
        take = Native.Load<TakeFunction>("ClusterTake");
    }

    /// <summary>Never null. The first call for a mesh has it read.</summary>
    public static Entry Of(Mesh mesh)
    {
        if (entries.TryGetValue(mesh, out Entry entry))
            return entry;
        entries[mesh] = entry = new Entry();
        // The game can still change those that are readable.
        if (!mesh.isReadable)
            waiting.Enqueue(mesh);
        return entry;
    }

    /// <summary>Once per frame.</summary>
    public static void Update()
    {
        while (take(out int id, out int first, out int count, out int kind) != 0)
        {
            Entry entry = asked[id];
            (entry.First, entry.Count, entry.Kind) = (first, count, kind);
            parts += count;
            ready += count > 0 ? 1 : 0;
        }
        for (int i = 0; i < ReadsPerFrame && waiting.Count > 0; i++)
        {
            Mesh mesh = waiting.Dequeue();
            if (mesh != null)
                Read(mesh);
        }
    }

    private static void Read(Mesh mesh)
    {
        const VertexAttribute Position = VertexAttribute.Position;
        int stream = mesh.GetVertexAttributeStream(Position);
        VertexAttributeFormat format = mesh.GetVertexAttributeFormat(Position);
        if (stream < 0 || mesh.GetVertexAttributeDimension(Position) < 3 || format is not (VertexAttributeFormat.Float32 or VertexAttributeFormat.Float16))
            return;
        int count = mesh.subMeshCount;
        int[] ranges = new int[3 * count];
        for (int i = 0; i < count; i++)
        {
            SubMeshDescriptor part = mesh.GetSubMesh(i);
            if (part.topology != MeshTopology.Triangles)
                return;
            (ranges[3 * i], ranges[(3 * i) + 1], ranges[(3 * i) + 2]) = (part.indexStart, part.indexCount, part.baseVertex);
        }
        IntPtr vertices = mesh.GetNativeVertexBufferPtr(stream), indices = mesh.GetNativeIndexBufferPtr();
        if (vertices == IntPtr.Zero || indices == IntPtr.Zero)
            return;
        fixed (int* first = ranges)
            read(asked.Count, vertices, mesh.GetVertexBufferStride(stream), mesh.GetVertexAttributeOffset(Position),
                format == VertexAttributeFormat.Float32 ? 0 : 1, indices, mesh.indexFormat == IndexFormat.UInt16 ? 2 : 4, first, count);
        asked.Add(entries[mesh]);
    }

    public static string Describe() => $"{ready} of {entries.Count} meshes in {parts} parts, {waiting.Count} waiting";
}
