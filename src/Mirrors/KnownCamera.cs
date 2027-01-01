using UnityEngine;

namespace CRC3D3_EngineTweaks.Mirrors;

/// <summary>
/// What a camera's mirrors are remembered by. After a jump of the camera nothing is known about what it sees, so it gets a
/// new key: then all its mirrors are new, and counts that are still on their way belong to none of them.
/// </summary>
internal sealed class KnownCamera(int id)
{
    private const float JumpDistance = 2f, JumpAngle = 25f, JumpFieldOfView = 10f; // from one picture to the next

    private Vector3 lastPosition;
    private Quaternion lastRotation = Quaternion.identity;
    private float lastFieldOfView;
    private int jumps;

    /// <summary>Stays the same after a jump.</summary>
    public int Id => id;
    public long Key { get; private set; } = KeyInside(id, 0);

    /// <summary>The key of something that is seen in what has the outer key.</summary>
    public static long KeyInside(long outer, int id) => outer * 1000003 + id;

    /// <summary>For each picture.</summary>
    public void Move(Vector3 position, Quaternion rotation, float fieldOfView)
    {
        if ((position - lastPosition).sqrMagnitude > JumpDistance * JumpDistance || Quaternion.Angle(rotation, lastRotation) > JumpAngle
            || Mathf.Abs(fieldOfView - lastFieldOfView) > JumpFieldOfView)
            Key = KeyInside(id, ++jumps);
        lastPosition = position;
        lastRotation = rotation;
        lastFieldOfView = fieldOfView;
    }
}
