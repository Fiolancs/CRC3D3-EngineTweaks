using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace CRC3D_RenderOptimize.Common;

/// <summary>
/// CPU time of named parts of the main thread, for the log and as zones in Tracy. The time of a part includes those
/// inside it. Does nothing until it is switched on, which is only decided when the game starts.
/// </summary>
internal static class CpuTimes
{
    /// <summary>Step: of Unity's frame. Script: a method that Unity calls. Call: a method that
    /// a slow one of these calls. Part: anything else.</summary>
    public enum Kind { Step, Script, Call, Part }

    private struct Clock
    {
        public string Name;
        public Kind Kind;
        public long Started, Total;
        public int Depth, Calls; // depth: a method can call itself
        public bool Ignored;
    }

    private static readonly double toMs = 1000.0 / Stopwatch.Frequency;
    private static readonly Dictionary<string, int> parts = [];
    private static Clock[] clocks = new Clock[256];
    private static int count;

    // The game calls some of the measured methods on other threads too, and one clock can't measure several at once.
    [ThreadStatic] private static bool isMainThread;

    public static bool On { get; private set; }

    /// <summary>On the main thread.</summary>
    public static void Start() => On = isMainThread = true;

    /// <summary>Returns the handle for Begin and End.</summary>
    public static int Add(string name, Kind kind)
    {
        if (count == clocks.Length)
            Array.Resize(ref clocks, 2 * count);
        clocks[count] = new Clock { Name = name, Kind = kind };
        return count++;
    }

    public static int PartOf(string name)
    {
        if (!parts.TryGetValue(name, out int clock))
            parts[name] = clock = Add(name, Kind.Part);
        return clock;
    }

    // Also called by the game's methods, see ScriptTimes.
    public static void Begin(int index)
    {
        if (!isMainThread)
            return;
        ref Clock clock = ref clocks[index];
        if (clock.Ignored)
            return;
        DebugTools.BeginZone(clock.Name);
        clock.Calls++;
        if (clock.Depth++ == 0)
            clock.Started = Stopwatch.GetTimestamp();
    }

    public static void End(int index)
    {
        if (!isMainThread)
            return;
        ref Clock clock = ref clocks[index];
        // The steps are put into the frame while it runs, so the first one can be an end.
        if (clock.Depth == 0)
            return;
        if (--clock.Depth == 0)
            clock.Total += Stopwatch.GetTimestamp() - clock.Started;
        DebugTools.EndZone();
    }

    /// <summary>For good. Only while it does not run.</summary>
    public static void Ignore(int index) => clocks[index].Ignored = true;

    public static (string Name, double Ms, int Calls) Of(int index) => (clocks[index].Name, clocks[index].Total * toMs, clocks[index].Calls);

    /// <summary>What ran since the last Reset, the longest first.</summary>
    public static IEnumerable<(string Name, double Ms, int Calls)> Of(Kind kind) =>
        clocks.Take(count).Where(clock => clock.Kind == kind && clock.Calls > 0).OrderByDescending(clock => clock.Total)
            .Select(clock => (clock.Name, clock.Total * toMs, clock.Calls));

    /// <summary>What is running goes on, and counts from its beginning.</summary>
    public static void Reset()
    {
        for (int i = 0; i < count; i++)
        {
            clocks[i].Total = 0;
            clocks[i].Calls = 0;
        }
    }
}
