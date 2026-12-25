using System.Collections.Generic;
using System.Linq;
using CRC3D_RenderOptimize.Common;
using Unity.Profiling;

namespace CRC3D_RenderOptimize.Profiling;

/// <summary>Unity's own counters, such as draw calls. Which of them a released game has is only known when it runs.</summary>
internal static class EngineCounters
{
    private sealed class Counter(string name, ProfilerRecorder recorder, double scale, string unit)
    {
        public readonly string Name = name, Unit = unit;
        public readonly double Scale = scale;
        public ProfilerRecorder Recorder = recorder; // not readonly: a struct
        public double Sum;
        public int Frames;
    }

    private static readonly List<Counter> counters = [];

    public static void Install()
    {
        List<string> missing = [];
        Add(ProfilerCategory.Render, 1e-6, " ms", "CPU Total Frame Time", "CPU Main Thread Frame Time", "CPU Render Thread Frame Time", "GPU Frame Time");
        Add(ProfilerCategory.Render, 1, "", "SetPass Calls Count", "Draw Calls Count", "Total Batches Count", "Shadow Casters Count", "Visible Skinned Meshes Count");
        Add(ProfilerCategory.Render, 1e-3, "k", "Triangles Count", "Vertices Count");
        Add(ProfilerCategory.Memory, 1.0 / 1024, " KB", "GC Allocated In Frame");
        Add(ProfilerCategory.Memory, 1.0 / (1024 * 1024), " MB", "GC Used Memory", "Gfx Used Memory", "Total Used Memory");
        if (missing.Count > 0)
            Feature.Log.LogInfo($"Profile: this game has no {string.Join(", ", missing)}");

        void Add(ProfilerCategory category, double scale, string unit, params string[] names)
        {
            foreach (string name in names)
            {
                ProfilerRecorder recorder = ProfilerRecorder.StartNew(category, name);
                if (recorder.Valid)
                    counters.Add(new Counter(name, recorder, scale, unit));
                else
                {
                    recorder.Dispose();
                    missing.Add(name);
                }
            }
        }
    }

    /// <summary>Once per frame.</summary>
    public static void Collect()
    {
        foreach (Counter counter in counters)
        {
            double value = counter.Recorder.LastValue * counter.Scale;
            counter.Sum += value;
            counter.Frames++;
            DebugTools.Plot(counter.Name, value);
        }
    }

    /// <summary>The average frame.</summary>
    public static string Describe() =>
        string.Join(", ", counters.Where(counter => counter.Frames > 0).Select(counter => $"{counter.Name} {counter.Sum / counter.Frames:0.##}{counter.Unit}"));

    public static void Reset()
    {
        foreach (Counter counter in counters)
            (counter.Sum, counter.Frames) = (0, 0);
    }
}
