using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

namespace CRC3D3_EngineTweaks.Common;

/// <summary>The DLL that draws the mirror masks, counts pixels and measures time with Direct3D. See native/.</summary>
internal static class Native
{
    private const string FileName = "CRC3D_Mirrors.dll";
    private const int Version = 3;
    private static IntPtr library;
    private static CreateFunction create;
    private static bool created;

    /// <summary>For CommandBuffer.IssuePluginEvent, or IssuePluginEventAndData for events that change no state of Direct3D.</summary>
    public static IntPtr RenderEvent { get; private set; }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr GetPointerFunction();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int GetIntFunction();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CreateFunction(IntPtr texture);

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
        create = Load<CreateFunction>("MirrorCreate");
        RenderEvent = Load<GetPointerFunction>("MirrorGetRenderEvent")();
    }

    /// <summary>What the DLL needs of Direct3D. Until this returns true, its events do nothing.</summary>
    public static bool CreateObjects() =>
        created || (create != null && (created = create(Texture2D.blackTexture.GetNativeTexturePtr()) != 0));

    public static T Load<T>(string name) where T : Delegate
    {
        IntPtr address = GetProcAddress(library, name);
        return address != IntPtr.Zero ? Marshal.GetDelegateForFunctionPointer<T>(address) : throw new MissingMethodException(FileName, name);
    }
}
