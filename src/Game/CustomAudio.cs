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
    public static bool CountInEnabled = true;
    static bool _countInFailed;

    /// <summary>
    /// Feeds the song event's CountIn instrument (built-in songs carry a recorded count-in stem there) with
    /// synthesized stick clicks on the beats of the bar before the first note. Any failure: no count-in.
    /// </summary>
    static void AddCountIn(IntPtr core, CustomSong song, Session session)
    {
        try
        {
            var clicks = Patches.ClicksFor(song);
            if (clicks.Count == 0) { Plugin.L.LogInfo($"[{song.Name}] no count-in (first note too early)"); return; }
            var key = string.Join(",", clicks.Select(c => c.Us / 1000 + (c.Accent ? "a" : "")));
            var path = Path.Combine(CacheDir, "countin", $"{song.Id}_{Convert.ToHexString(SongLibrary.Md5(key)).Substring(0, 12)}.wav");
            if (!File.Exists(path))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                StemMixer.PruneCache(Path.GetDirectoryName(path), 30);
                File.WriteAllBytes(path + ".tmp", Charts.CountIn.RenderWav(clicks));
                File.Move(path + ".tmp", path, true);
            }
            int r = Fmod.CreateSound(core, path, Fmod.MODE_CREATESTREAM | Fmod.MODE_2D | Fmod.MODE_LOOP_OFF | Fmod.MODE_ACCURATETIME, out var snd);
            if (r != 0 || snd == IntPtr.Zero) throw new InvalidOperationException($"FMOD error {r}");
            session.Sounds[Library.Stem.CountIn] = snd;
            Plugin.L.LogInfo($"[{song.Name}] count-in: {clicks.Count} clicks, {clicks[0].Us / 1000}..{clicks[^1].Us / 1000} ms");
        }
        catch (Exception e)
        {
            if (!_countInFailed) Plugin.L.LogWarning($"[{song.Name}] count-in skipped: {e.Message}");
            _countInFailed = true;
        }
    }

    public static SongAudio Load(CustomSong song, float speed, ISet<Library.Stem> excluded)
    {
        var core = RuntimeManager.CoreSystem.handle;
        var session = new Session { SongName = song.Name };

        var slots = Library.PartChoice.For(song);
        var stems = Library.PartChoice.RouteStems(song, slots);
        if (!ReferenceEquals(stems, song.Stems))
            Plugin.L.LogInfo($"[{song.Name}] audio routed for lead={slots.Lead}, bass={slots.Bass}: " + string.Join(", ", stems.Select(kv => $"{kv.Key}<-{string.Join("+", kv.Value.Select(Path.GetFileNameWithoutExtension))}")));
        // The game's FMOD has no Opus codec (FMOD_ERR_FORMAT): .opus stems are decoded to cached WAVs first.
        var opus = OpusCache.GetAll(stems.Where(kv => !excluded.Contains(kv.Key)).SelectMany(kv => kv.Value).Where(OpusCache.IsOpus),
            m => Plugin.L.LogInfo($"[{song.Name}] {m}"), m => Plugin.L.LogWarning($"[{song.Name}] {m}"));
        foreach (var (stem, originals) in stems)
        {
            if (excluded.Contains(stem)) continue;
            var files = originals.Select(f => opus.TryGetValue(f, out var wav) && wav != null ? wav : f).ToList();
            var path = files.Count == 1 ? files[0] : StemMixer.Mix(core, files, Path.Combine(CacheDir, $"{song.Id}_{string.Join("_", originals.Select(Path.GetFileNameWithoutExtension))}.wav"));
            if (path == null) continue;
            int r = Fmod.CreateSound(core, path, Fmod.MODE_CREATESTREAM | Fmod.MODE_2D | Fmod.MODE_LOOP_OFF | Fmod.MODE_ACCURATETIME, out var snd);
            if (r != 0 || snd == IntPtr.Zero) { Plugin.L.LogWarning($"[{song.Name}] could not open {Path.GetFileName(path)} for {stem} (FMOD error {r})"); continue; }
            session.Sounds[stem] = snd;
        }
        if (session.Sounds.Count == 0) throw new InvalidOperationException("no playable audio stems");
        // Menu playback (library preview, music player) excludes the crowd stem; gameplay excludes nothing.
        // Skip the count-in there: it is never heard and costs a chart parse per preview.
        if (CountInEnabled && !excluded.Contains(Library.Stem.CountIn) && !excluded.Contains(Library.Stem.Crowd)) AddCountIn(core, song, session);

        var instance = RuntimeManager.CreateInstance(SongAudio._songEvent);
        Sessions[instance.handle] = session;
        int cr = Fmod.EventInstanceSetCallback(instance.handle, CallbackPtr,
            Fmod.CB_CREATE_PROGRAMMER_SOUND | Fmod.CB_DESTROY_PROGRAMMER_SOUND | Fmod.CB_DESTROYED);
        if (cr != 0) Plugin.L.LogWarning($"setCallback failed: FMOD error {cr}");

        // Same sequence as SongAudio.CreateEventInstance: the game only pauses/unpauses the event
        // (SetPlaying) and treats "playing" as ready, so it must be started paused here.
        instance.setPaused(true);
        var sr = instance.start();
        instance.release();
        RuntimeManager.StudioSystem.flushCommands();
        if ((int)sr != 0) Plugin.L.LogWarning($"[{song.Name}] event start failed: FMOD {sr}");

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
                if (gameStem >= 0 && gameStem <= 8) result = (Library.Stem)gameStem;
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
        if (n.Contains("count")) return Library.Stem.CountIn;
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

            // The game's fmodstudio.dll does not export Sound_ReadData, so decode each file fully into an
            // FMOD sample (PCM in memory) and read it through Sound_Lock.
            var srcs = new List<(IntPtr Snd, int Channels, bool Float, IntPtr Ptr, IntPtr Ptr2, uint Len, uint Len2, long Frames)>();
            float rate = 0;
            try
            {
                foreach (var f in files)
                {
                    if (Fmod.CreateSound(core, f, Fmod.MODE_2D | Fmod.MODE_LOOP_OFF, out var snd) != 0) continue;
                    Fmod.SoundGetFormat(snd, out _, out int fmt, out int ch, out _);
                    Fmod.SoundGetDefaults(snd, out float fr, out _);
                    bool isFloat = fmt == Fmod.FORMAT_PCMFLOAT;
                    if ((fmt != Fmod.FORMAT_PCM16 && !isFloat) || ch < 1 || ch > 2 || (rate != 0 && Math.Abs(fr - rate) > 1))
                    {
                        Plugin.L.LogWarning($"mix: skipping {Path.GetFileName(f)} (format {fmt}, {ch}ch, {fr}Hz)");
                        Fmod.SoundRelease(snd);
                        continue;
                    }
                    Fmod.SoundGetLength(snd, out uint bytes, Fmod.TIMEUNIT_PCMBYTES);
                    if (Fmod.SoundLock(snd, 0, bytes, out var p1, out var p2, out uint l1, out uint l2) != 0)
                    {
                        Plugin.L.LogWarning($"mix: could not lock {Path.GetFileName(f)}");
                        Fmod.SoundRelease(snd);
                        continue;
                    }
                    rate = fr;
                    int bpf = ch * (isFloat ? 4 : 2);
                    srcs.Add((snd, ch, isFloat, p1, p2, l1, l2, (l1 + (long)l2) / bpf));
                }
                if (srcs.Count == 0) return files[0];

                long total = srcs.Max(x => x.Frames);
                using var fs = new FileStream(outPath + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
                using var w = new BinaryWriter(fs);
                WriteWavHeader(w, (int)rate, total);
                const int Chunk = 16384;
                var outBuf = new short[Chunk * 2];
                var outBytes = new byte[Chunk * 4];
                unsafe
                {
                    for (long start = 0; start < total; start += Chunk)
                    {
                        int n = (int)Math.Min(Chunk, total - start);
                        for (int i = 0; i < n; i++)
                        {
                            float l = 0, r = 0;
                            foreach (var x in srcs)
                            {
                                long fi = start + i;
                                if (fi >= x.Frames) continue;
                                l += Sample(x, fi, 0);
                                r += Sample(x, fi, x.Channels == 1 ? 0 : 1);
                            }
                            outBuf[i * 2] = (short)Math.Clamp((int)(l * 32767f), short.MinValue, short.MaxValue);
                            outBuf[i * 2 + 1] = (short)Math.Clamp((int)(r * 32767f), short.MinValue, short.MaxValue);
                        }
                        Buffer.BlockCopy(outBuf, 0, outBytes, 0, n * 4);
                        w.Write(outBytes, 0, n * 4);
                    }
                }
            }
            finally
            {
                foreach (var x in srcs) { Fmod.SoundUnlock(x.Snd, x.Ptr, x.Ptr2, x.Len, x.Len2); Fmod.SoundRelease(x.Snd); }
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

    static unsafe float Sample((IntPtr Snd, int Channels, bool Float, IntPtr Ptr, IntPtr Ptr2, uint Len, uint Len2, long Frames) x, long frame, int channel)
    {
        int size = x.Float ? 4 : 2;
        long off = (frame * x.Channels + channel) * size;
        byte* p = off < x.Len ? (byte*)x.Ptr + off : (byte*)x.Ptr2 + (off - x.Len);
        return x.Float ? *(float*)p : *(short*)p / 32768f;
    }

    static void WriteWavHeader(BinaryWriter w, int rate, long frames)
    {
        long data = frames * 4;
        w.Write("RIFF"u8); w.Write((int)Math.Min(int.MaxValue, 36 + data)); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)2); w.Write(rate); w.Write(rate * 4); w.Write((short)4); w.Write((short)16);
        w.Write("data"u8); w.Write((int)Math.Min(int.MaxValue, data));
    }

    internal static void PruneCache(string dir, int keep)
    {
        try
        {
            var files = new DirectoryInfo(dir).GetFiles("*.wav").OrderByDescending(f => f.LastAccessTimeUtc).Skip(keep);
            foreach (var f in files) f.Delete();
        }
        catch { }
    }
}
