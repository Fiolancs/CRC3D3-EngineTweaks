using System;
using System.Collections.Generic;
using System.Linq;
using CRC3D3_EngineTweaks.Common;
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;

namespace CRC3D3_EngineTweaks.Profiling;

/// <summary>Names what Unity's frame does on the GPU before the first camera, which would have no name in RenderDoc.</summary>
internal static class GpuSteps
{
    private struct Name { }

    // These run compute shaders.
    private static readonly Type[] steps = [typeof(PostLateUpdate.VFXUpdate), typeof(PostLateUpdate.UpdateAllSkinnedMeshes)];

    /// <summary>Not only once: the game's cloth and others replace the steps with their own version.</summary>
    public static void Install()
    {
        PlayerLoopSystem loop = PlayerLoop.GetCurrentPlayerLoop();
        PlayerLoopSystem[] phases = loop.subSystemList ?? [];
        int last = Array.FindIndex(phases, phase => phase.type == typeof(PostLateUpdate));
        if (last < 0 || phases[last].subSystemList is not { } children || children.Any(step => step.type == typeof(Name)))
            return;
        phases[last].subSystemList = [.. children.SelectMany(WithName)];
        PlayerLoop.SetPlayerLoop(loop);
    }

    // Beside the step, not around it, so that whoever looks for a step by its type still finds it.
    private static IEnumerable<PlayerLoopSystem> WithName(PlayerLoopSystem step)
    {
        if (!steps.Contains(step.type))
            return [step];
        string name = $"Unity.PostLateUpdate.{step.type.Name}";
        return [Beside(() => DebugTools.IssueNow(name)), step, Beside(() => DebugTools.IssueNow(null))];

        static PlayerLoopSystem Beside(PlayerLoopSystem.UpdateFunction function) => new() { type = typeof(Name), updateDelegate = function };
    }
}
