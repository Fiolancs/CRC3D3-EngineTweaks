using System;
using System.Runtime.InteropServices;
using UnityEngine.Rendering;

namespace CRC3D3_EngineTweaks.Common;

/// <summary>GPU time of the parts of a frame between two marks. The two clocks may overlap, the parts of one may not. Only while profiling.</summary>
internal sealed class GpuTimer
{
    public static readonly GpuTimer Mirrors = new(GpuClock.MIRRORS_CLOCK, PluginEvent.BEGIN_MIRRORS_TIME, PluginEvent.END_MIRRORS_TIME);
    public static readonly GpuTimer MainCamera = new(GpuClock.MAIN_CAMERA_CLOCK, PluginEvent.BEGIN_MAIN_CAMERA_TIME, PluginEvent.END_MAIN_CAMERA_TIME);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int TakeTimeFunction(GpuClock clock, out float ms);

    private static TakeTimeFunction takeTime;

    private readonly GpuClock clock;
    private readonly PluginEvent beginEvent, endEvent;

    /// <summary>Milliseconds since the last Reset, of all frames together.</summary>
    public float Total { get; private set; }

    private GpuTimer(GpuClock clock, PluginEvent beginEvent, PluginEvent endEvent)
    {
        this.clock = clock;
        this.beginEvent = beginEvent;
        this.endEvent = endEvent;
    }

    public void Mark(CommandBuffer commands, bool begin)
    {
        if (!DebugTools.On || !Native.CreateObjects())
            return;
        // Not IssuePluginEvent: Unity resets its state around that, and the game's reflections lose their flipped triangles.
        commands.IssuePluginEventAndData(Native.RenderEvent, (int)(begin ? beginEvent : endEvent), IntPtr.Zero);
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
