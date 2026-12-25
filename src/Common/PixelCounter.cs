using System;
using System.Runtime.InteropServices;

namespace CRC3D_RenderOptimize.Common;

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

    private readonly TakeFunction take = Native.Load<TakeFunction>("CounterTake");
    private readonly ForgetFunction forget = Native.Load<ForgetFunction>("CounterForget");

    /// <summary>For the native draws, which count what they draw under this and a key.</summary>
    public int Handle { get; } = Native.Load<Native.GetIntFunction>("CounterCreate")();

    /// <summary>There are only 16, so keep it. After Native.Open.</summary>
    public PixelCounter()
    {
        if (Handle < 0)
            throw new InvalidOperationException("no pixel counter left");
    }

    /// <summary>The oldest first. False if there is no other.</summary>
    public bool Take(out long key, out int pixels) => take(Handle, out key, out pixels) != 0;

    /// <summary>What was drawn until now means nothing any more, also what is still on its way.</summary>
    public void Forget() => forget(Handle);
}
