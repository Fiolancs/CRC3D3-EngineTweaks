using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

namespace CRC3D_RenderOptimize.Common;

/// <summary>The DLL that draws the mirror masks with Direct3D. See native/.</summary>
internal static class Native
{
    private const string FileName = "CRC3D_Mirrors.dll";
    private const int Version = 17;
    private static IntPtr library;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr GetPointerFunction();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int GetIntFunction();

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string path);

    [DllImport("kernel32", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern IntPtr GetProcAddress(IntPtr library, string name);

    public static void Open(string folder)
    {
        if (library != IntPtr.Zero)
            return;
        // The DLL would take the pointers of any other for those of Direct3D 11.
        if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11)
            throw new NotSupportedException($"needs Direct3D 11, not {SystemInfo.graphicsDeviceType}");
        string path = Path.Combine(folder, FileName);
        if (!File.Exists(path))
            throw new FileNotFoundException($"{FileName} has to be next to the plugin, in {folder}");
        IntPtr opened = LoadLibraryW(path);
        if (opened == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        // Earlier versions had the same file name with other parameters.
        IntPtr version = GetProcAddress(opened, "MirrorGetVersion");
        if (version == IntPtr.Zero || Marshal.GetDelegateForFunctionPointer<GetIntFunction>(version)() != Version)
            throw new InvalidOperationException($"{FileName} is from another version, copy both files");
        library = opened;
    }

    public static T Load<T>(string name) where T : Delegate
    {
        IntPtr address = GetProcAddress(library, name);
        return address != IntPtr.Zero ? Marshal.GetDelegateForFunctionPointer<T>(address) : throw new MissingMethodException(FileName, name);
    }
}
