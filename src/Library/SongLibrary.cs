using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace BackstagePass.Library;

public enum Stem { BackingTrack = 0, Guitar = 1, Bass = 2, Rhythm = 3, Keys = 4, Drums = 5, Vocals = 6, Crowd = 7,
    /// <summary>Count-in clicks (synthesized; never a song file).</summary>
    CountIn = 8 }

public class CustomSong
{
    public string Id;
    public string Folder;
    public string ChartPath;
    public bool IsMidi;
    public Dictionary<string, string> Ini = new(StringComparer.OrdinalIgnoreCase);
    public string Name, Artist, Album, Genre, Charter;
    public int Year, AlbumTrack;
    public long LengthMs;
    public long PreviewStartMs;
    public long DelayMs;
    public bool HasGuitar, HasBass, HasDrums, HasKeys, HasVocals;
    /// <summary>Highest HARMn track present (0-3). Harmonies are not playable in the game; HARM1 backs up a missing lead.</summary>
    public int HarmonyParts;
    public int DiffGuitar = -1, DiffBass = -1, DiffDrums = -1, DiffKeys = -1, DiffVocals = -1;
    public readonly Dictionary<Stem, List<string>> Stems = new();
    public string AlbumArt;

    public string IniValue(string key) => Ini.TryGetValue(key, out var v) ? v : null;
    public bool? IniBool(string key) => IniValue(key) is string v ? v.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) || v.Trim() == "1" : null;
    public long IniLong(string key, long def) => long.TryParse(IniValue(key)?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : def;
}

public static class SongLibrary
{
    /// <summary>.chart lyrics (no pitches) are played as talkies; when false, .chart songs have no vocals.</summary>
    public static bool ChartLyricsAsTalkies = true;

    static readonly string[] AudioExts = { ".ogg", ".opus", ".mp3", ".wav" };

    /// <param name="idPrefix">Extra scan roots get a prefix so their song ids cannot collide with the main library.</param>
    public static List<CustomSong> Scan(string root, Action<string> log, string idPrefix = "")
    {
        var songs = new List<CustomSong>();
        if (!Directory.Exists(root)) { log($"Songs folder not found: {root}"); return songs; }

        foreach (var ini in Directory.EnumerateFiles(root, "song.ini", new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive, IgnoreInaccessible = true }))
        {
            try
            {
                var s = Load(root, Path.GetDirectoryName(ini), idPrefix);
                if (s != null) songs.Add(s);
            }
            catch (Exception e) { log($"Skipping {ini}: {e.Message}"); }
        }
        // Stable order + unique IDs.
        songs.Sort((a, b) => string.Compare(a.Folder, b.Folder, StringComparison.OrdinalIgnoreCase));
        return songs;
    }

    static CustomSong Load(string root, string folder, string idPrefix = "")
    {
        string mid = FindFile(folder, "notes.mid"), chart = FindFile(folder, "notes.chart");
        if (mid == null && chart == null) return null;

        var s = new CustomSong { Folder = folder, ChartPath = mid ?? chart, IsMidi = mid != null };
        ReadIni(Path.Combine(folder, "song.ini"), s.Ini);
        DropPlaceholderDifficulties(s.Ini);

        var rel = Path.GetRelativePath(root, folder).Replace('\\', '/').ToLowerInvariant();
        s.Id = "cs_" + Fnv64(idPrefix + rel).ToString("x16");

        s.Name = Clean(s.IniValue("name")) ?? Path.GetFileName(folder);
        s.Artist = Clean(s.IniValue("artist")) ?? "Unknown Artist";
        s.Album = Clean(s.IniValue("album")) ?? "";
        s.Genre = Clean(s.IniValue("genre")) ?? "Other";
        s.Charter = Clean(s.IniValue("charter") ?? s.IniValue("frets")) ?? "Unknown Charter";
        s.Year = ParseYear(s.IniValue("year"));
        s.AlbumTrack = (int)s.IniLong("album_track", s.IniLong("track", 0));
        s.PreviewStartMs = Math.Max(0, s.IniLong("preview_start_time", -1));
        s.DelayMs = s.IniLong("delay", 0);
        s.DiffGuitar = (int)s.IniLong("diff_guitar", -1);
        s.DiffBass = (int)Math.Max(s.IniLong("diff_bass", -1), s.IniLong("diff_rhythm", -1));
        s.DiffDrums = (int)s.IniLong("diff_drums", -1);
        s.DiffKeys = (int)s.IniLong("diff_keys", -1);
        s.DiffVocals = (int)s.IniLong("diff_vocals", -1);

        DetectInstruments(s);
        if (!s.HasGuitar && !s.HasBass && !s.HasDrums && !s.HasKeys) return null;

        FindStems(s);
        if (s.Stems.Count == 0) return null;

        // Prefer the real audio length; song.ini song_length is often stale.
        foreach (var f in s.Stems.Values.SelectMany(x => x))
            s.LengthMs = Math.Max(s.LengthMs, AudioInfo.DurationMs(f));
        if (s.LengthMs <= 0) s.LengthMs = s.IniLong("song_length", 0);
        if (s.LengthMs <= 0) s.LengthMs = 180_000;
        if (s.PreviewStartMs <= 0) s.PreviewStartMs = s.LengthMs * 35 / 100;

        foreach (var n in new[] { "album.png", "album.jpg", "album.jpeg" })
            if (FindFile(folder, n) is string art) { s.AlbumArt = art; break; }
        return s;
    }

    /// <summary>
    /// Reads a song's chart and applies its song.ini <c>delay</c> (see <see cref="Charts.ChartModel.ApplyDelay"/>).
    /// <paramref name="log"/> receives a warning when the delay could not be applied.
    /// </summary>
    public static Charts.ChartModel ReadChart(CustomSong s, Action<string> log = null)
    {
        var m = s.IsMidi ? Charts.MidiReader.Read(s.ChartPath) : Charts.ChartFileReader.Read(s.ChartPath);
        if (s.DelayMs != 0 && m.ApplyDelay(s.DelayMs * 1000) < 0)
            log?.Invoke($"[{s.Name}] song.ini delay={s.DelayMs}ms could not be applied (notes start too early to move them earlier)");
        return m;
    }

    static void DetectInstruments(CustomSong s)
    {
        if (s.IsMidi)
        {
            foreach (var (name, length) in MidiTracks(s.ChartPath))
            {
                switch (name.ToUpperInvariant())
                {
                    case "PART GUITAR": case "T1 GEMS": s.HasGuitar = true; break;
                    case "PART BASS": case "PART RHYTHM": s.HasBass = true; break;
                    case "PART DRUMS": s.HasDrums = true; break;
                    case "PART KEYS": s.HasKeys = true; break;
                    case "PART VOCALS": if (length > 64) s.HasVocals = true; break;   // many charts carry an empty one
                    case "HARM1": case "PART HARM1": if (length > 64) { s.HasVocals = true; s.HarmonyParts = Math.Max(s.HarmonyParts, 1); } break;
                    case "HARM2": case "PART HARM2": if (length > 64) s.HarmonyParts = Math.Max(s.HarmonyParts, 2); break;
                    case "HARM3": case "PART HARM3": if (length > 64) s.HarmonyParts = Math.Max(s.HarmonyParts, 3); break;
                }
            }
        }
        else
        {
            foreach (var line in File.ReadLines(s.ChartPath))
            {
                var l = line.Trim();
                if (ChartLyricsAsTalkies && !s.HasVocals && l.Contains("\"lyric ", StringComparison.OrdinalIgnoreCase)) s.HasVocals = true;
                if (!l.StartsWith("[")) continue;
                if (l.EndsWith("Single]")) s.HasGuitar = true;
                else if (l.EndsWith("DoubleBass]") || l.EndsWith("DoubleRhythm]")) s.HasBass = true;
                else if (l.EndsWith("Drums]")) s.HasDrums = true;
                else if (l.EndsWith("Keyboard]")) s.HasKeys = true;
            }
        }
        // An explicit -1 in song.ini means the part is not charted / not meant to be played.
        if (s.Ini.ContainsKey("diff_guitar") && s.DiffGuitar < 0) s.HasGuitar = false;
        if ((s.Ini.ContainsKey("diff_bass") || s.Ini.ContainsKey("diff_rhythm")) && s.DiffBass < 0) s.HasBass = false;
        if (s.Ini.ContainsKey("diff_drums") && s.DiffDrums < 0) s.HasDrums = false;
        if (s.Ini.ContainsKey("diff_keys") && s.DiffKeys < 0) s.HasKeys = false;
        if (s.Ini.ContainsKey("diff_vocals") && s.DiffVocals < 0) s.HasVocals = false;
    }

    static IEnumerable<(string Name, int Length)> MidiTracks(string path)
    {
        using var f = File.OpenRead(path);
        var hdr = new byte[14];
        if (f.Read(hdr, 0, 14) != 14) yield break;
        int ntracks = (hdr[10] << 8) | hdr[11];
        var buf = new byte[8];
        for (int t = 0; t < ntracks; t++)
        {
            if (f.Read(buf, 0, 8) != 8) yield break;
            int len = (buf[4] << 24) | (buf[5] << 16) | (buf[6] << 8) | buf[7];
            long next = f.Position + len;
            var head = new byte[Math.Min(len, 256)];
            f.Read(head, 0, head.Length);
            // Look for a track-name meta event (FF 03 len name) near the start.
            for (int i = 0; i + 3 < head.Length; i++)
            {
                if (head[i] == 0xFF && head[i + 1] == 0x03)
                {
                    int n = head[i + 2];
                    if (i + 3 + n <= head.Length) yield return (Encoding.UTF8.GetString(head, i + 3, n).Trim(), len);
                    break;
                }
            }
            f.Position = next;
        }
    }

    static void FindStems(CustomSong s)
    {
        var files = Directory.GetFiles(s.Folder);
        string Base(string f) => Path.GetFileNameWithoutExtension(f).ToLowerInvariant();
        var audio = files.Where(f => AudioExts.Contains(Path.GetExtension(f).ToLowerInvariant())).ToList();

        void Add(Stem stem, string f) { if (!s.Stems.TryGetValue(stem, out var l)) s.Stems[stem] = l = new(); if (!l.Contains(f)) l.Add(f); }

        bool hasBassFile = audio.Any(f => Base(f) == "bass");
        foreach (var f in audio)
        {
            switch (Base(f))
            {
                case "song": Add(Stem.BackingTrack, f); break;
                case "guitar": Add(Stem.Guitar, f); break;
                case "bass": Add(Stem.Bass, f); break;
                case "rhythm": Add(hasBassFile ? Stem.Rhythm : Stem.Bass, f); break;
                case "keys": Add(Stem.Keys, f); break;
                case "drums": case "drums_1": case "drums_2": case "drums_3": case "drums_4": Add(Stem.Drums, f); break;
                case "vocals": case "vocals_1": case "vocals_2": Add(Stem.Vocals, f); break;
                case "crowd": Add(Stem.Crowd, f); break;
            }
        }
        // Prefer a single file per stem when one format is duplicated (e.g. song.ogg + song.mp3).
        foreach (var k in s.Stems.Keys.ToList())
        {
            var byBase = s.Stems[k].GroupBy(Base).Select(g => g.OrderBy(f => Array.IndexOf(AudioExts, Path.GetExtension(f).ToLowerInvariant())).First()).ToList();
            s.Stems[k] = byBase;
        }
        // Songs shipped as a single mixed file sometimes name it guitar.ogg only.
        if (!s.Stems.ContainsKey(Stem.BackingTrack) && s.Stems.Count == 1 && s.Stems.ContainsKey(Stem.Guitar))
        {
            s.Stems[Stem.BackingTrack] = s.Stems[Stem.Guitar];
            s.Stems.Remove(Stem.Guitar);
        }
    }

    /// <summary>
    /// Some tools write diff_X = -1 for every part, even ones that are charted. When every diff_ value is -1 they say
    /// nothing, so drop them and let the chart decide which parts exist (a -1 next to real values still hides that part).
    /// </summary>
    internal static void DropPlaceholderDifficulties(Dictionary<string, string> ini)
    {
        var keys = ini.Keys.Where(k => k.StartsWith("diff_", StringComparison.OrdinalIgnoreCase)).ToList();
        if (keys.Count == 0) return;
        foreach (var k in keys)
            if (!long.TryParse(ini[k].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) || v >= 0) return;
        foreach (var k in keys) ini.Remove(k);
    }

    static void ReadIni(string path, Dictionary<string, string> into)
    {
        bool inSong = false;
        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Trim();
            if (line.StartsWith("[")) { inSong = line.Equals("[song]", StringComparison.OrdinalIgnoreCase); continue; }
            if (!inSong) continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            into[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
        }
    }

    static readonly Regex Tags = new("<[^>]*>", RegexOptions.Compiled);
    static string Clean(string s) { if (string.IsNullOrWhiteSpace(s)) return null; s = Tags.Replace(s, "").Trim(); return s.Length == 0 ? null : s; }

    static int ParseYear(string y)
    {
        if (y == null) return 0;
        var m = Regex.Match(y, @"\d{4}");
        return m.Success ? int.Parse(m.Value) : 0;
    }

    static string FindFile(string folder, string name)
    {
        var p = Path.Combine(folder, name);
        if (File.Exists(p)) return p;
        return Directory.GetFiles(folder).FirstOrDefault(f => Path.GetFileName(f).Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    static ulong Fnv64(string s)
    {
        ulong h = 14695981039346656037UL;
        foreach (var b in Encoding.UTF8.GetBytes(s)) { h ^= b; h *= 1099511628211UL; }
        return h;
    }

    public static byte[] Md5(string s) => MD5.HashData(Encoding.UTF8.GetBytes(s));
}
