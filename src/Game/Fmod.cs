using System;
using System.Runtime.InteropServices;
using System.Text;

namespace BackstagePass.Game;

/// <summary>Minimal direct bindings to the game's own fmodstudio.dll (core + studio APIs).</summary>
internal static class Fmod
{
    const string Lib = "fmodstudio";

    public const uint MODE_LOOP_OFF = 0x1, MODE_2D = 0x8, MODE_CREATESTREAM = 0x80, MODE_OPENONLY = 0x2000, MODE_ACCURATETIME = 0x4000;
    public const uint TIMEUNIT_MS = 1, TIMEUNIT_PCM = 2, TIMEUNIT_PCMBYTES = 4;
    public const int FORMAT_PCM16 = 2, FORMAT_PCMFLOAT = 5;

    public const uint CB_DESTROYED = 0x2, CB_CREATE_PROGRAMMER_SOUND = 0x80, CB_DESTROY_PROGRAMMER_SOUND = 0x100;

    [StructLayout(LayoutKind.Sequential)]
    public struct ProgrammerSoundProperties
    {
        public IntPtr name;
        public IntPtr sound;
        public int subsoundIndex;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate int EventCallback(uint type, IntPtr instance, IntPtr parameters);

    [DllImport(Lib, EntryPoint = "FMOD_System_CreateSound")]
    static extern int CreateSoundRaw(IntPtr system, byte[] nameUtf8, uint mode, IntPtr exinfo, out IntPtr sound);

    public static int CreateSound(IntPtr system, string path, uint mode, out IntPtr sound)
    {
        var bytes = Encoding.UTF8.GetBytes(path + "\0");
        return CreateSoundRaw(system, bytes, mode, IntPtr.Zero, out sound);
    }

    [DllImport(Lib, EntryPoint = "FMOD_Sound_Release")] public static extern int SoundRelease(IntPtr sound);
    [DllImport(Lib, EntryPoint = "FMOD_Sound_GetFormat")] public static extern int SoundGetFormat(IntPtr sound, out int type, out int format, out int channels, out int bits);
    [DllImport(Lib, EntryPoint = "FMOD_Sound_GetDefaults")] public static extern int SoundGetDefaults(IntPtr sound, out float frequency, out int priority);
    [DllImport(Lib, EntryPoint = "FMOD_Sound_GetLength")] public static extern int SoundGetLength(IntPtr sound, out uint length, uint unit);
    [DllImport(Lib, EntryPoint = "FMOD_Sound_Lock")] public static extern int SoundLock(IntPtr sound, uint offset, uint length, out IntPtr ptr1, out IntPtr ptr2, out uint len1, out uint len2);
    [DllImport(Lib, EntryPoint = "FMOD_Sound_Unlock")] public static extern int SoundUnlock(IntPtr sound, IntPtr ptr1, IntPtr ptr2, uint len1, uint len2);

    [DllImport(Lib, EntryPoint = "FMOD_Studio_EventInstance_SetCallback")]
    public static extern int EventInstanceSetCallback(IntPtr instance, IntPtr callback, uint mask);
}
