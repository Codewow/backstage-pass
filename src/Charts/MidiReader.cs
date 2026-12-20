using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace BackstagePass.Charts;

/// <summary>Reads Rock Band / Clone Hero style notes.mid files.</summary>
public static class MidiReader
{
    struct Ev
    {
        public long Tick;
        public byte Status;   // 0x80/0x90 note, 0xFF meta, 0xF0 sysex
        public byte A, B;     // note, velocity  | meta type
        public byte[] Data;   // meta / sysex payload
    }

    public static ChartModel Read(string path)
    {
        var bytes = File.ReadAllBytes(path);
        int p = 0;
        if (ReadStr(bytes, ref p, 4) != "MThd") throw new InvalidDataException("not a MIDI file");
        int hdrLen = ReadBE32(bytes, ref p);
        int format = ReadBE16(bytes, ref p);
        int ntracks = ReadBE16(bytes, ref p);
        int division = ReadBE16(bytes, ref p);
        p = 8 + hdrLen;
        if ((division & 0x8000) != 0) throw new InvalidDataException("SMPTE timing not supported");

        var m = new ChartModel { Resolution = division, IsMidi = true };

        for (int t = 0; t < ntracks && p + 8 <= bytes.Length; t++)
        {
            string id = ReadStr(bytes, ref p, 4);
            int len = ReadBE32(bytes, ref p);
            int end = Math.Min(p + len, bytes.Length);
            if (id != "MTrk") { p = end; continue; }
            var evs = ParseTrack(bytes, p, end);
            p = end;

            string name = null;
            foreach (var e in evs) if (e.Status == 0xFF && e.A == 0x03) { name = Encoding.UTF8.GetString(e.Data).Trim(); break; }

            if (t == 0) ReadTempoTrack(m, evs);
            foreach (var e in evs) if (e.Tick > m.LastTick) m.LastTick = e.Tick;

            switch (name?.ToUpperInvariant())
            {
                case "PART GUITAR": case "T1 GEMS": ReadGuitar(m.Guitar, evs); break;
                case "PART BASS": ReadGuitar(m.Bass, evs); break;
                case "PART RHYTHM": ReadGuitar(m.Rhythm, evs); break;
                case "PART KEYS": ReadGuitar(m.Keys, evs); break;
                case "PART DRUMS": ReadDrums(m.Drums, evs); break;
                case "PART VOCALS": ReadVocals(m.Vocals, evs); break;
                case "HARM1": case "PART HARM1": ReadVocals(m.Harmonies[0], evs); break;
                case "HARM2": case "PART HARM2": ReadVocals(m.Harmonies[1], evs); break;
                case "HARM3": case "PART HARM3": ReadVocals(m.Harmonies[2], evs); break;
                case "EVENTS": ReadEvents(m, evs); break;
                case "VENUE": ReadVenue(m, evs); break;
            }
        }
        m.Normalize();
        return m;
    }

    static void ReadTempoTrack(ChartModel m, List<Ev> evs)
    {
        foreach (var e in evs)
        {
            if (e.Status != 0xFF) continue;
            if (e.A == 0x51 && e.Data.Length >= 3)
                m.Tempos.Add((e.Tick, (e.Data[0] << 16) | (e.Data[1] << 8) | e.Data[2]));
            else if (e.A == 0x58 && e.Data.Length >= 2)
                m.TimeSigs.Add((e.Tick, e.Data[0], e.Data[1]));
        }
    }

    static void ReadEvents(ChartModel m, List<Ev> evs)
    {
        foreach (var e in evs)
        {
            if (e.Status != 0xFF || (e.A != 0x01 && e.A != 0x06)) continue;
            var s = Encoding.UTF8.GetString(e.Data).Trim().TrimStart('[').TrimEnd(']');
            if (s.StartsWith("section ", StringComparison.OrdinalIgnoreCase)) m.Sections.Add((e.Tick, s.Substring(8).Trim()));
            else if (s.StartsWith("prc_", StringComparison.OrdinalIgnoreCase)) m.Sections.Add((e.Tick, s.Substring(4).Replace('_', ' ')));
            else if (s.StartsWith("lighting", StringComparison.OrdinalIgnoreCase)) m.VenueText.Add((e.Tick, s));
        }
    }

    static void ReadVenue(ChartModel m, List<Ev> evs)
    {
        foreach (var e in evs)
        {
            if (e.Status != 0xFF || (e.A != 0x01 && e.A != 0x06 && e.A != 0x05)) continue;
            var s = Encoding.UTF8.GetString(e.Data).Trim().TrimStart('[').TrimEnd(']').Trim();
            if (s.Length > 0) m.VenueText.Add((e.Tick, s));
        }
    }

    // Pairs note-on/off into (note, start, end, velocity) spans.
    static List<(int Note, long Start, long End, int Vel)> Spans(List<Ev> evs)
    {
        var open = new Dictionary<int, (long, int)>();
        var res = new List<(int, long, long, int)>();
        foreach (var e in evs)
        {
            if (e.Status != 0x80 && e.Status != 0x90) continue;
            bool on = e.Status == 0x90 && e.B > 0;
            if (on)
            {
                if (open.TryGetValue(e.A, out var prev)) res.Add((e.A, prev.Item1, e.Tick, prev.Item2));
                open[e.A] = (e.Tick, e.B);
            }
            else if (open.TryGetValue(e.A, out var st))
            {
                res.Add((e.A, st.Item1, e.Tick, st.Item2));
                open.Remove(e.A);
            }
        }
        foreach (var kv in open) res.Add((kv.Key, kv.Value.Item1, kv.Value.Item1 + 1, kv.Value.Item2));
        res.Sort((a, b) => a.Item2.CompareTo(b.Item2));
        return res;
    }

    static readonly int[] Bases = { 60, 72, 84, 96 };

    static void ReadGuitar(GuitarPart g, List<Ev> evs)
    {
        bool enhancedOpens = false;
        foreach (var e in evs)
            if (e.Status == 0xFF && (e.A == 0x01 || e.A == 0x06) && Encoding.ASCII.GetString(e.Data).Contains("ENHANCED_OPENS")) enhancedOpens = true;

        foreach (var (note, start, end, _) in Spans(evs))
        {
            for (int d = 0; d < 4; d++)
            {
                int rel = note - Bases[d];
                if (enhancedOpens && rel == -1) { g.Frets[d].Add(new RawFret { Tick = start, Length = end - start, Lane = 0 }); continue; }
                if (rel >= 0 && rel <= 4) g.Frets[d].Add(new RawFret { Tick = start, Length = end - start, Lane = rel + 1 });
                else if (rel == 5) g.ForceHopo[d].Add((start, end));
                else if (rel == 6) g.ForceStrum[d].Add((start, end));
            }
            if (note == 104) for (int d = 0; d < 4; d++) g.Tap[d].Add((start, end));
            else if (note == 116) g.StarPower.Add((start, end));
            else if (note == 103) g.Solos.Add((start, end));
        }

        // Phase Shift sysex: 50 53 00 00 <diff|FF> <type> <on/off>
        var pending = new Dictionary<(int, int), long>();
        foreach (var e in evs)
        {
            if (e.Status != 0xF0 || e.Data.Length < 7) continue;
            var d = e.Data;
            if (d[0] != 0x50 || d[1] != 0x53 || d[2] != 0x00 || d[3] != 0x00) continue;
            int diff = d[4], type = d[5]; bool on = d[6] != 0;
            if (type != 1 && type != 4) continue; // 1 = open, 4 = tap
            for (int k = 0; k < 4; k++)
            {
                if (diff != 0xFF && diff != k) continue;
                var key = (k, type);
                if (on) pending[key] = e.Tick;
                else if (pending.TryGetValue(key, out var s))
                {
                    (type == 1 ? g.Open[k] : g.Tap[k]).Add((s, e.Tick));
                    pending.Remove(key);
                }
            }
        }
    }

    static void ReadDrums(DrumPart dp, List<Ev> evs)
    {
        foreach (var (note, start, end, _) in Spans(evs))
        {
            if (note == 95) { dp.Hits[3].Add(new RawDrum { Tick = start, Pad = 0, DoubleKick = true }); continue; }
            for (int d = 0; d < 4; d++)
            {
                int rel = note - Bases[d];
                if (rel >= 0 && rel <= 5)
                {
                    if (rel == 5) dp.FiveLane = true;
                    dp.Hits[d].Add(new RawDrum { Tick = start, Pad = rel });
                }
            }
            switch (note)
            {
                case 110: dp.TomYellow.Add((start, end)); break;
                case 111: dp.TomBlue.Add((start, end)); break;
                case 112: dp.TomGreen.Add((start, end)); break;
                case 109: dp.Flams.Add((start, end)); break;
                case 116: dp.StarPower.Add((start, end)); break;
                case 103: dp.Solos.Add((start, end)); break;
                case 120: dp.Fills.Add((start, end)); break;
            }
        }
    }

    /// <summary>PART VOCALS / HARMn: see <see cref="VocalPart"/> for the note layout.</summary>
    static void ReadVocals(VocalPart vp, List<Ev> evs)
    {
        foreach (var e in evs)
        {
            if (e.Status != 0xFF || (e.A != 0x05 && e.A != 0x01)) continue;
            var s = Encoding.UTF8.GetString(e.Data).Trim();
            if (s.Length == 0 || VocalLyrics.IsCommand(s)) continue;
            vp.Lyrics.Add((e.Tick, s));
        }
        vp.Lyrics.Sort((a, b) => a.Tick.CompareTo(b.Tick));

        foreach (var (note, start, end, _) in Spans(evs))
        {
            if (note >= 36 && note <= 84) vp.Notes.Add(new VocalNote { Tick = start, Length = Math.Max(0, end - start), Pitch = note, Lyric = "" });
            else switch (note)
            {
                case 0: vp.RangeShifts.Add((start, end)); break;
                case 1: vp.LyricShifts.Add(start); break;
                case 96: vp.Percussion.Add((start, Math.Max(0, end - start))); break;
                case 97: vp.SoundOnlyPercussion.Add((start, Math.Max(0, end - start))); break;
                case 105: vp.Phrases.Add((start, end)); break;
                case 106: vp.Phrases2.Add((start, end)); break;
                case 116: vp.StarPower.Add((start, end)); break;
            }
        }
        vp.Notes.Sort((a, b) => a.Tick.CompareTo(b.Tick));
        vp.AttachLyrics();
    }

    static List<Ev> ParseTrack(byte[] b, int p, int end)
    {
        var list = new List<Ev>();
        long tick = 0;
        byte running = 0;
        while (p < end)
        {
            tick += ReadVar(b, ref p);
            if (p >= end) break;
            byte st = b[p];
            if (st == 0xFF)
            {
                p++;
                byte type = b[p++];
                int len = (int)ReadVar(b, ref p);
                var data = new byte[Math.Max(0, Math.Min(len, end - p))];
                Array.Copy(b, p, data, 0, data.Length);
                p += len;
                list.Add(new Ev { Tick = tick, Status = 0xFF, A = type, Data = data });
                if (type == 0x2F) break;
                continue;
            }
            if (st == 0xF0 || st == 0xF7)
            {
                p++;
                int len = (int)ReadVar(b, ref p);
                var data = new byte[Math.Max(0, Math.Min(len, end - p))];
                Array.Copy(b, p, data, 0, data.Length);
                p += len;
                list.Add(new Ev { Tick = tick, Status = 0xF0, Data = data });
                continue;
            }
            if ((st & 0x80) != 0) { running = st; p++; }
            else if (running == 0) { p++; continue; }
            int kind = running & 0xF0;
            int dataLen = (kind == 0xC0 || kind == 0xD0) ? 1 : 2;
            byte a = b[p];
            byte v = dataLen == 2 && p + 1 < end ? b[p + 1] : (byte)0;
            p += dataLen;
            if (kind == 0x80 || kind == 0x90)
                list.Add(new Ev { Tick = tick, Status = (byte)kind, A = a, B = v });
        }
        return list;
    }

    static long ReadVar(byte[] b, ref int p)
    {
        long v = 0;
        for (int i = 0; i < 4 && p < b.Length; i++)
        {
            byte c = b[p++];
            v = (v << 7) | (uint)(c & 0x7F);
            if ((c & 0x80) == 0) break;
        }
        return v;
    }

    static int ReadBE32(byte[] b, ref int p) { int v = (b[p] << 24) | (b[p + 1] << 16) | (b[p + 2] << 8) | b[p + 3]; p += 4; return v; }
    static int ReadBE16(byte[] b, ref int p) { int v = (b[p] << 8) | b[p + 1]; p += 2; return v; }
    static string ReadStr(byte[] b, ref int p, int n) { var s = Encoding.ASCII.GetString(b, p, n); p += n; return s; }
}
