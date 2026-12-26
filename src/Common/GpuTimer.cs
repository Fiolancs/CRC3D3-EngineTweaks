using System;
using System.Runtime.InteropServices;
using UnityEngine.Rendering;

namespace CRC3D_RenderOptimize.Common;

/// <summary>GPU time of the parts of a frame between two marks. The two clocks may overlap, the parts of one may not. Only while profiling.</summary>
internal sealed class GpuTimer
{
    private const int FirstEvent = 10000; // same as in mirror.cpp, two for each clock
    private const int Window = 30; // frames

    public static readonly GpuTimer Mirrors = new(0), MainCamera = new(1);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int TakeTimeFunction(int clock, out float ms);

    private static TakeTimeFunction takeTime;

    private readonly int clock;
    private float windowSum;
    private int windowFrames;

    /// <summary>Milliseconds per frame, over the last half second or so.</summary>
    public float Average { get; private set; }
    /// <summary>Milliseconds since the last Reset, of all frames together.</summary>
    public float Total { get; private set; }

    private GpuTimer(int clock) => this.clock = clock;

    public void Mark(CommandBuffer commands, bool begin)
    {
        if (DebugTools.On && Native.CreateObjects())
            commands.IssuePluginEvent(Native.RenderEvent, FirstEvent + (2 * clock) + (begin ? 0 : 1));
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
    public void Collect()
    {
        float ms = Take();
        Total += ms;
        windowSum += ms;
        if (++windowFrames < Window)
            return;
        Average = windowSum / windowFrames;
        windowSum = windowFrames = 0;
    }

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
