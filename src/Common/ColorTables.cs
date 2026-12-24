using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace CRC3D_RenderOptimize.Common;

/// <summary>
/// Keeps the game from crashing with -force-d3d12. Its device_hook.dll writes the color tables of clothes and hair, and
/// takes every texture for one of Direct3D 11: the larger description of a Direct3D 12 texture overwrites its stack.
/// Here it gets a Direct3D 11 texture to write to, and Unity's texture gets the result.
/// Not a <see cref="Feature"/>, because the kill switch would bring the crash back. Only runs if the setting is on, which it is not by default.
/// </summary>
internal static unsafe class ColorTables
{
    private const int Warp = 5, SdkVersion = 7; // Warp: in software. Nothing is drawn, only copied.
    private const int Rgba8 = 28, Staging = 3, CpuRead = 0x20000, MapRead = 1, RendererD3D11 = 2;
    private const int CreateTexture2D = 5, Map = 14, Unmap = 15, CopyResource = 47, Release = 2; // places in the vtables

    [StructLayout(LayoutKind.Sequential)]
    private struct TextureDesc
    {
        public int Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CpuAccess, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Data
    {
        public void* Pixels;
        public int RowPitch, DepthPitch;
    }

    private static IntPtr device, context, target;

    [DllImport("d3d11", ExactSpelling = true)]
    private static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags, IntPtr levels, uint levelCount,
        uint sdkVersion, out IntPtr device, IntPtr level, out IntPtr context);

    // Unity calls it too, but with a device that device_hook.dll does not know.
    [DllImport("device_hook", ExactSpelling = true)]
    private static extern void UnitySetGraphicsDevice(IntPtr device, int renderer, int eventType);

    public static void Install(string id, ManualLogSource log)
    {
        if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12)
            return;
        try
        {
            Marshal.ThrowExceptionForHR(D3D11CreateDevice(IntPtr.Zero, Warp, IntPtr.Zero, 0, IntPtr.Zero, 0, SdkVersion, out device, IntPtr.Zero, out context));
            new Harmony($"{id}-d3d12").Patch(AccessTools.Method(typeof(ColorPalette), nameof(ColorPalette.WriteColorTableTexture)),
                prefix: new HarmonyMethod(typeof(ColorTables), nameof(BeforeWrite)),
                transpiler: new HarmonyMethod(typeof(ColorTables), nameof(ReplaceTexture)),
                finalizer: new HarmonyMethod(typeof(ColorTables), nameof(AfterWrite)));
            log.LogInfo("Direct3D 12: the game's color tables are written with Direct3D 11, it would crash otherwise");
        }
        catch (Exception exception)
        {
            log.LogError($"Direct3D 12: the game will crash when it colors clothes: {exception}");
        }
    }

    private static void BeforeWrite() => UnitySetGraphicsDevice(device, RendererD3D11, 0);

    private static IEnumerable<CodeInstruction> ReplaceTexture(IEnumerable<CodeInstruction> code) => new CodeMatcher(code)
        .MatchForward(false, new CodeMatch(instruction => instruction.Calls(AccessTools.Method(typeof(Texture), nameof(Texture.GetNativeTexturePtr)))))
        .ThrowIfInvalid("GetNativeTexturePtr is not called")
        .SetInstruction(CodeInstruction.Call(typeof(ColorTables), nameof(CreateTarget)))
        .InstructionEnumeration();

    private static IntPtr CreateTarget(Texture texture)
    {
        // Rows of the table that are not written keep what they have.
        fixed (byte* pixels = ((Texture2D)texture).GetRawTextureData())
        {
            Data data = new() { Pixels = pixels, RowPitch = 4 * texture.width };
            return target = CreateTexture(texture, usage: 0, cpuAccess: 0, &data);
        }
    }

    private static IntPtr CreateTexture(Texture size, int usage, int cpuAccess, Data* data)
    {
        TextureDesc desc = new()
        {
            Width = size.width,
            Height = size.height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Rgba8,
            SampleCount = 1,
            Usage = usage,
            CpuAccess = cpuAccess,
        };
        IntPtr texture;
        Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<IntPtr, TextureDesc*, Data*, IntPtr*, int>)Method(device, CreateTexture2D))(device, &desc, data, &texture));
        return texture;
    }

    private static void AfterWrite(Texture2D dest_tex, Exception __exception)
    {
        if (target == IntPtr.Zero)
            return;
        IntPtr copy = IntPtr.Zero;
        try
        {
            if (__exception != null)
                return;
            copy = CreateTexture(dest_tex, Staging, CpuRead, null);
            ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, void>)Method(context, CopyResource))(context, copy, target);
            Data data;
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int, uint, Data*, int>)Method(context, Map))(context, copy, 0, MapRead, 0, &data));
            try
            {
                int row = 4 * dest_tex.width;
                byte[] pixels = new byte[row * dest_tex.height];
                for (int y = 0; y < dest_tex.height; y++)
                    Marshal.Copy((IntPtr)((byte*)data.Pixels + ((long)y * data.RowPitch)), pixels, y * row, row);
                dest_tex.LoadRawTextureData(pixels);
                dest_tex.Apply(updateMipmaps: false);
            }
            finally
            {
                ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)Method(context, Unmap))(context, copy, 0);
            }
        }
        finally
        {
            Free(copy);
            Free(target);
            target = IntPtr.Zero;
        }
    }

    private static void Free(IntPtr unknown)
    {
        if (unknown != IntPtr.Zero)
            ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Method(unknown, Release))(unknown);
    }

    private static void* Method(IntPtr unknown, int index) => (*(void***)unknown)[index];
}
