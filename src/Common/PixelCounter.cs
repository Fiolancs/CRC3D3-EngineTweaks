using System;
using System.Runtime.InteropServices;
using UnityEngine.Rendering;

namespace CRC3D3_EngineTweaks.Common;

/// <summary>
/// Counts on the GPU how many pixels of something can be seen, without waiting for it: the results come a few frames
/// later. Everyone who counts has one of these, and knows nothing of the others. The keys are the user's own.
/// </summary>
internal sealed class PixelCounter
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int TakeFunction(int counter, out long key, out int pixels);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ForgetFunction(int counter);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int PrepareFunction(int counter, long key, int samples);

    private readonly PrepareFunction prepare = Native.Load<PrepareFunction>("CounterPrepare");
    private readonly TakeFunction take = Native.Load<TakeFunction>("CounterTake");
    private readonly ForgetFunction forget = Native.Load<ForgetFunction>("CounterForget");

    private readonly int handle = Native.Load<Native.GetIntFunction>("CounterCreate")();

    /// <summary>There are only 16, so keep it. After Native.Open.</summary>
    public PixelCounter()
    {
        if (handle < 0)
            throw new InvalidOperationException("no pixel counter left");
    }

    /// <summary>Counts everything that is drawn until End. Samples: per pixel of the target.</summary>
    public void Begin(CommandBuffer commands, long key, int samples) => Issue(commands, PluginEvent.BEGIN_COUNT, prepare(handle, key, samples));

    public static void End(CommandBuffer commands) => Issue(commands, PluginEvent.END_COUNT);

    /// <summary>Once per frame, for all counters: what the GPU has finished by then can be taken in the next frame.</summary>
    public static void Collect(CommandBuffer commands) => Issue(commands, PluginEvent.COLLECT_COUNTS);

    // Not IssuePluginEvent: Unity resets its state around that, and none of these change any.
    private static void Issue(CommandBuffer commands, PluginEvent id, int data = 0) => commands.IssuePluginEventAndData(Native.RenderEvent, (int)id, (IntPtr)data);

    /// <summary>The oldest first. False if there is no other.</summary>
    public bool Take(out long key, out int pixels) => take(handle, out key, out pixels) != 0;

    /// <summary>What was drawn until now means nothing any more, also what is still on its way.</summary>
    public void Forget() => forget(handle);
}
