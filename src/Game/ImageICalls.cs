using System;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime;
using UnityEngine;

namespace BackstagePass.Game;

/// <summary>
/// ImageConversion.LoadImage is stripped from this build's managed ImageConversionModule (the interop stub fails
/// with "Method not found: ReadOnlySpan.GetPinnableReference"), but the engine still registers its internal call.
/// Unity 6 "_Injected" icalls take the native object pointer (UnityEngine.Object.m_CachedPtr, managed object + 0x10)
/// and spans as a ManagedSpanWrapper { void* begin; int length; }.
/// </summary>
internal static class ImageICalls
{
    [StructLayout(LayoutKind.Sequential)]
    struct ManagedSpanWrapper { public IntPtr Begin; public int Length; }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    delegate bool LoadImageFn(IntPtr nativeTex, ref ManagedSpanWrapper data, [MarshalAs(UnmanagedType.U1)] bool markNonReadable);

    static LoadImageFn _loadImage;
    static bool _tried;

    static bool Resolve()
    {
        if (_tried) return _loadImage != null;
        _tried = true;
        try { _loadImage = IL2CPP.ResolveICall<LoadImageFn>("UnityEngine.ImageConversion::LoadImage_Injected"); }
        catch (Exception e) { Plugin.L.LogWarning("Album art: LoadImage icall unavailable: " + e.Message); }
        return _loadImage != null;
    }

    /// <summary>Decodes PNG/JPEG bytes into <paramref name="tex"/> (resized to the image). False when it can't.</summary>
    public static bool LoadImage(Texture2D tex, byte[] data)
    {
        if (tex == null || data == null || data.Length == 0) return false;
        if (!Resolve()) throw new NotSupportedException("LoadImage icall unavailable");
        var managed = tex.Pointer;
        var native = managed == IntPtr.Zero ? IntPtr.Zero : Marshal.ReadIntPtr(managed + 0x10);
        if (native == IntPtr.Zero) return false;
        var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            var span = new ManagedSpanWrapper { Begin = pin.AddrOfPinnedObject(), Length = data.Length };
            return _loadImage(native, ref span, false);
        }
        finally { pin.Free(); }
    }
}
