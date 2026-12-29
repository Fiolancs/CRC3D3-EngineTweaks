using UnityEngine;

namespace CRC3D3_EngineTweaks.Common;

/// <summary>The one object that the mod adds to the game. Everything else that needs an object is below it.</summary>
internal static class ModObject
{
    private static GameObject root;

    /// <summary>Only once the engine is fully up, such as from rendering.</summary>
    public static GameObject Root
    {
        get
        {
            if (root != null)
                return root;
            root = new GameObject("CRC3D3_EngineTweaks") { hideFlags = HideFlags.HideAndDontSave };
            Object.DontDestroyOnLoad(root);
            return root;
        }
    }

    /// <summary>A camera that never renders by itself. On an object of its own, because each has its own position.</summary>
    public static Camera NewCamera(string name)
    {
        GameObject owner = new(name) { hideFlags = HideFlags.HideAndDontSave };
        owner.transform.SetParent(Root.transform, false);
        Camera camera = owner.AddComponent<Camera>();
        camera.enabled = false;
        return camera;
    }
}
