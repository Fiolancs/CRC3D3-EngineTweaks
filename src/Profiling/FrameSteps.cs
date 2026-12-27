using System;
using System.Collections.Generic;
using System.Linq;
using CRC3D_RenderOptimize.Common;
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;

namespace CRC3D_RenderOptimize.Profiling;

/// <summary>Measures every step of Unity's frame: scripts, physics, animation, rendering, waiting for the GPU.</summary>
internal static class FrameSteps
{
    private struct Clock { }

    private static readonly Dictionary<string, int> clocks = [];

    /// <summary>The step in which the main thread waits for the last image to be shown.</summary>
    public const string Wait = "Unity.TimeUpdate.WaitForLastPresentationAndUpdateTime";

    /// <summary>Not only once: the game's cloth and others replace the steps with their own version.</summary>
    public static void Install()
    {
        PlayerLoopSystem loop = PlayerLoop.GetCurrentPlayerLoop();
        PlayerLoopSystem[] phases = loop.subSystemList ?? [];
        bool changed = false;
        for (int i = 0; i < phases.Length; i++)
        {
            PlayerLoopSystem[] steps = phases[i].subSystemList;
            if (steps == null || steps.Length == 0 || steps.Any(step => step.type == typeof(Clock)))
                continue;
            string phase = phases[i].type?.Name;
            phases[i].subSystemList = [.. steps.SelectMany(step => Measure(phase, step))];
            changed = true;
        }
        if (changed)
            PlayerLoop.SetPlayerLoop(loop);
    }

    // Beside the step, not around it, so that whoever looks for a step by its type still finds it.
    private static IEnumerable<PlayerLoopSystem> Measure(string phase, PlayerLoopSystem step)
    {
        // Tracy's own step ends its frame, which must not be inside a zone.
        if (step.type == null || step.type.Assembly.GetName().Name.StartsWith("CRC3D_Tracy", StringComparison.Ordinal))
            return [step];
        string name = $"{DebugTools.OwnerOf(step.type)}{phase}.{step.type.Name}";
        if (!clocks.TryGetValue(name, out int clock))
            clocks[name] = clock = CpuTimes.Add(name, CpuTimes.Kind.Step);
        // These two run compute shaders before the first camera, which would have no name on the GPU.
        bool onGpu = step.type == typeof(PostLateUpdate.VFXUpdate) || step.type == typeof(PostLateUpdate.UpdateAllSkinnedMeshes);
        return [Beside(Begin), step, Beside(End)];

        static PlayerLoopSystem Beside(PlayerLoopSystem.UpdateFunction function) => new() { type = typeof(Clock), updateDelegate = function };

        void Begin()
        {
            CpuTimes.Begin(clock);
            if (onGpu)
                DebugTools.IssueNow(name);
        }

        void End()
        {
            if (onGpu)
                DebugTools.IssueNow(null);
            CpuTimes.End(clock);
        }
    }
}
