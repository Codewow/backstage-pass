using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime;
using BackstagePass.Library;
using SongAudio = RebirthClient.Common.Audio.SongAudio;
using RuntimeManager = FMODUnity.RuntimeManager;

namespace BackstagePass.Game;

/// <summary>
/// Plays a custom song through the game's own FMOD song event. The event's programmer
/// instruments (one per stem) are filled with streams opened from the Clone Hero files,
/// so the game's mixer, stem muting, whammy and speed control keep working.
/// </summary>
internal static class CustomAudio
{
    class Session
    {
        public readonly Dictionary<Library.Stem, IntPtr> Sounds = new();
        public string SongName;
    }

    static readonly ConcurrentDictionary<IntPtr, Session> Sessions = new();
    static readonly ConcurrentDictionary<string, Library.Stem?> NameToStem = new();
    static readonly Fmod.EventCallback CallbackDelegate = OnEvent; // keep alive
    static readonly IntPtr CallbackPtr = Marshal.GetFunctionPointerForDelegate(CallbackDelegate);
    [ThreadStatic] static bool _attached;

    public static string CacheDir;

    public static SongAudio Load(CustomSong song, float speed, ISet<Library.Stem> excluded)
    {
        var core = RuntimeManager.CoreSystem.handle;
        var session = new Session { SongName = song.Name };

        foreach (var (stem, files) in song.Stems)
        {
            if (excluded.Contains(stem)) continue;
            var path = files.Count == 1 ? files[0] : StemMixer.Mix(core, files, Path.Combine(CacheDir, $"{song.Id}_{stem}.wav"));
            if (path == null) continue;
            int r = Fmod.CreateSound(core, path, Fmod.MODE_CREATESTREAM | Fmod.MODE_2D | Fmod.MODE_LOOP_OFF | Fmod.MODE_ACCURATETIME, out var snd);
            if (r != 0 || snd == IntPtr.Zero) { Plugin.L.LogWarning($"[{song.Name}] could not open {Path.GetFileName(path)} for {stem} (FMOD error {r})"); continue; }
            session.Sounds[stem] = snd;
        }
        if (session.Sounds.Count == 0) throw new InvalidOperationException("no playable audio stems");

        var instance = RuntimeManager.CreateInstance(SongAudio._songEvent);
        Sessions[instance.handle] = session;
        int cr = Fmod.EventInstanceSetCallback(instance.handle, CallbackPtr,
            Fmod.CB_CREATE_PROGRAMMER_SOUND | Fmod.CB_DESTROY_PROGRAMMER_SOUND | Fmod.CB_DESTROYED);
        if (cr != 0) Plugin.L.LogWarning($"setCallback failed: FMOD error {cr}");

        Plugin.L.LogInfo($"[{song.Name}] audio: {string.Join(", ", session.Sounds.Keys)}");
        return new SongAudio(instance, song.Name, (int)Math.Min(int.MaxValue, song.LengthMs), speed);
    }

    // Runs on FMOD's studio thread.
    static int OnEvent(uint type, IntPtr instance, IntPtr parameters)
    {
        try
        {
            if (!Sessions.TryGetValue(instance, out var session)) return 0;
            switch (type)
            {
                case Fmod.CB_CREATE_PROGRAMMER_SOUND:
                {
                    var props = Marshal.PtrToStructure<Fmod.ProgrammerSoundProperties>(parameters);
                    var name = Marshal.PtrToStringUTF8(props.name) ?? "";
                    var stem = MapInstrument(name);
                    if (stem is Library.Stem s && session.Sounds.TryGetValue(s, out var snd))
                    {
                        props.sound = snd;
                        props.subsoundIndex = -1;
                        Marshal.StructureToPtr(props, parameters, false);
                    }
                    break;
                }
                case Fmod.CB_DESTROY_PROGRAMMER_SOUND:
                    // Sounds are owned by the session and reused if the instrument is re-triggered (seeking).
                    break;
                case Fmod.CB_DESTROYED:
                    if (Sessions.TryRemove(instance, out var done))
                        foreach (var snd in done.Sounds.Values) Fmod.SoundRelease(snd);
                    break;
            }
        }
        catch (Exception e) { Plugin.L.LogError("FMOD callback: " + e); }
        return 0;
    }

    static Library.Stem? MapInstrument(string name)
    {
        return NameToStem.GetOrAdd(name, n =>
        {
            Library.Stem? result = null;
            try
            {
                // Ask the game itself; this thread belongs to FMOD so attach it to the IL2CPP domain first.
                if (!_attached) { IL2CPP.il2cpp_thread_attach(IL2CPP.il2cpp_domain_get()); _attached = true; }
                var gameStem = (int)SongAudio.ProgrammerInstrumentToStem(n);
                if (gameStem >= 0 && gameStem <= 7) result = (Library.Stem)gameStem;
            }
            catch (Exception e) { Plugin.L.LogWarning($"ProgrammerInstrumentToStem({n}) failed: {e.Message}"); }

            result ??= Guess(n);
            Plugin.L.LogInfo($"FMOD programmer instrument '{n}' -> {(result?.ToString() ?? "(none)")}");
            return result;
        });
    }

    static Library.Stem? Guess(string n)
    {
        n = n.ToLowerInvariant();
        if (n.Contains("count")) return null;
        if (n.Contains("crowd")) return Library.Stem.Crowd;
        if (n.Contains("vocal") || n.Contains("vox")) return Library.Stem.Vocals;
        if (n.Contains("drum")) return Library.Stem.Drums;
        if (n.Contains("key")) return Library.Stem.Keys;
        if (n.Contains("bass")) return Library.Stem.Bass;
        if (n.Contains("rhythm")) return Library.Stem.Rhythm;
        if (n.Contains("guitar") || n.Contains("lead")) return Library.Stem.Guitar;
        if (n.Contains("back") || n.Contains("song") || n.Contains("track")) return Library.Stem.BackingTrack;
        return null;
    }
}

/// <summary>Mixes several stem files (drums_1..4, vocals_1/2) into one 16-bit WAV using FMOD's decoders.</summary>
internal static class StemMixer
{
    public static string Mix(IntPtr core, List<string> files, string outPath)
    {
        try
        {
            var newest = files.Max(f => File.GetLastWriteTimeUtc(f));
            if (File.Exists(outPath) && File.GetLastWriteTimeUtc(outPath) >= newest) return outPath;
            Directory.CreateDirectory(Path.GetDirectoryName(outPath));
            PruneCache(Path.GetDirectoryName(outPath), 12);

            var decoders = new List<(IntPtr Snd, int Channels, int Format)>();
            float rate = 0;
            foreach (var f in files)
            {
                if (Fmod.CreateSound(core, f, Fmod.MODE_CREATESTREAM | Fmod.MODE_OPENONLY | Fmod.MODE_ACCURATETIME, out var snd) != 0) continue;
                Fmod.SoundGetFormat(snd, out _, out int fmt, out int ch, out _);
                Fmod.SoundGetDefaults(snd, out float fr, out _);
                if ((fmt != Fmod.FORMAT_PCM16 && fmt != Fmod.FORMAT_PCMFLOAT) || ch < 1 || ch > 2 || (rate != 0 && Math.Abs(fr - rate) > 1))
                {
                    Plugin.L.LogWarning($"mix: skipping {Path.GetFileName(f)} (format {fmt}, {ch}ch, {fr}Hz)");
                    Fmod.SoundRelease(snd);
                    continue;
                }
                rate = fr;
                decoders.Add((snd, ch, fmt));
            }
            if (decoders.Count == 0) return files[0];

            const int Frames = 16384;
            var acc = new float[Frames * 2];
            var buf = new byte[Frames * 2 * 4];
            using (var fs = new FileStream(outPath + ".tmp", FileMode.Create, FileAccess.Write))
            using (var w = new BinaryWriter(fs))
            {
                WriteWavHeader(w, (int)rate, 0);
                long frames = 0;
                var handle = GCHandle.Alloc(buf, GCHandleType.Pinned);
                try
                {
                    while (true)
                    {
                        Array.Clear(acc);
                        int maxFrames = 0;
                        foreach (var (snd, ch, fmt) in decoders)
                        {
                            int bytesPerFrame = ch * (fmt == Fmod.FORMAT_PCMFLOAT ? 4 : 2);
                            Fmod.SoundReadData(snd, handle.AddrOfPinnedObject(), (uint)(Frames * bytesPerFrame), out uint read);
                            int n = (int)(read / bytesPerFrame);
                            maxFrames = Math.Max(maxFrames, n);
                            for (int i = 0; i < n; i++)
                                for (int c = 0; c < 2; c++)
                                {
                                    int sc = ch == 1 ? 0 : c;
                                    float v = fmt == Fmod.FORMAT_PCMFLOAT
                                        ? BitConverter.ToSingle(buf, (i * ch + sc) * 4)
                                        : BitConverter.ToInt16(buf, (i * ch + sc) * 2) / 32768f;
                                    acc[i * 2 + c] += v;
                                }
                        }
                        if (maxFrames == 0) break;
                        for (int i = 0; i < maxFrames * 2; i++)
                            w.Write((short)Math.Clamp((int)(acc[i] * 32767f), short.MinValue, short.MaxValue));
                        frames += maxFrames;
                    }
                }
                finally { handle.Free(); foreach (var d in decoders) Fmod.SoundRelease(d.Snd); }
                w.Seek(0, SeekOrigin.Begin);
                WriteWavHeader(w, (int)rate, frames);
            }
            File.Move(outPath + ".tmp", outPath, true);
            return outPath;
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning($"mix failed ({e.Message}); using {Path.GetFileName(files[0])} only");
            return files[0];
        }
    }

    static void WriteWavHeader(BinaryWriter w, int rate, long frames)
    {
        long data = frames * 4;
        w.Write("RIFF"u8); w.Write((int)Math.Min(int.MaxValue, 36 + data)); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)2); w.Write(rate); w.Write(rate * 4); w.Write((short)4); w.Write((short)16);
        w.Write("data"u8); w.Write((int)Math.Min(int.MaxValue, data));
    }

    static void PruneCache(string dir, int keep)
    {
        try
        {
            var files = new DirectoryInfo(dir).GetFiles("*.wav").OrderByDescending(f => f.LastAccessTimeUtc).Skip(keep);
            foreach (var f in files) f.Delete();
        }
        catch { }
    }
}
