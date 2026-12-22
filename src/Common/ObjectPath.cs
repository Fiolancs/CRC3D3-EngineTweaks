using UnityEngine;

namespace CRC3D_RenderOptimize.Common;

/// <summary>For the log.</summary>
internal static class ObjectPath
{
    public static string Of(Transform transform) =>
        transform.parent == null ? $"[{transform.gameObject.scene.name}] {transform.name}" : $"{Of(transform.parent)}/{transform.name}";
}
