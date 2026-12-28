using System;
using System.Runtime.InteropServices;
using UnityEngine.Rendering;

namespace CRC3D3_EngineTweaks.Common;

/// <summary>GPU time of the parts of a frame between two marks. The two clocks may overlap, the parts of one may not. Only while profiling.</summary>
internal sealed class GpuTimer
{
    private const int FirstEvent = 10000; // same as in mirror.cpp, two for each clock

    public static readonly GpuTimer Mirrors = new(0), MainCamera = new(1);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int TakeTimeFunction(int clock, out float ms);

    private static TakeTimeFunction takeTime;

    private readonly int clock;

    /// <summary>Milliseconds since the last Reset, of all frames together.</summary>
    public float Total { get; private set; }

    private GpuTimer(int clock) => this.clock = clock;

    public void Mark(CommandBuffer commands, bool begin)
    {
        if (!DebugTools.On || !Native.CreateObjects())
            return;
        // Not IssuePluginEvent: Unity resets its state around that, and the game's reflections lose their flipped triangles.
        commands.IssuePluginEventAndData(Native.RenderEvent, FirstEvent + (2 * clock) + (begin ? 0 : 1), IntPtr.Zero);
    }

    public void Mark(ScriptableRenderContext context, bool begin)
    {
        if (!DebugTools.On)
            return;
        CommandBuffer commands = CommandBufferPool.Get("GPU time");
        Mark(commands, begin);
        context.ExecuteCommandBuffer(commands);
        CommandBufferPool.Release(commands);
    }

    /// <summary>Once per frame.</summary>
    public void Collect() => Total += Take();

    public void Reset() => Total = 0;

    private float Take()
    {
        if (Native.RenderEvent == IntPtr.Zero)
            return 0;
        takeTime ??= Native.Load<TakeTimeFunction>("MirrorTakeTime");
        takeTime(clock, out float ms);
        return ms;
    }
}
