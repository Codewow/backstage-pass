using System;
using System.Collections.Generic;
using System.Reflection;
using BackstagePass.Charts;
using GChart = RebirthCommon.Parsing.Chart;
using GMicro = RebirthCommon.Parsing.Microseconds;
using GBeat = RebirthCommon.Parsing.BeatlineType;

namespace BackstagePass.Game;

/// <summary>
/// Writes a ProcessedChart into the game's own Chart object. Element layouts were taken
/// from a dump of a built-in chart (see BepInEx/probe):
///   tempo     (long tick, long usPerQuarter, long posUs)                 24 bytes
///   timesig   (long tick, u8 num, u8 denExp, u8 24, u8 8, pad, long mt)  24 bytes
///   range     (long startUs, long endUs)                                 16 bytes
///   drum      (long tick, long us, u8 lanes, u8 dyn, u8 flags, pad)      24 bytes
///   GuitarNote    u8 mask, u8 count, u8 style, u8 susCount, i32 susIndex  8 bytes
///   GuitarSustain u8 mask, u8 count, u8 leniency                          3 bytes (sustains store END time)
/// </summary>
internal static unsafe class GameChart
{
    /// <summary>Whether the last <see cref="Build"/> wrote real lead vocals (else the part needs a placeholder).</summary>
    public static bool VocalsFilled;

    public static GChart Build(ProcessedChart pc)
    {
        var m = pc.Model;
        var chart = new GChart(m.Resolution);

        // ---- sync track ----
        var sync = chart.SyncTrack;
        FillList(sync.TempoMarkers, 24, m.Tempos.Count, (p, i) =>
        {
            var l = (long*)p;
            l[0] = m.Tempos[i].Tick;
            l[1] = m.Tempos[i].UsPerQuarter;
            l[2] = m.TempoPositionUs(i);
        });
        FillList(sync.TimeSigs, 24, pc.TimeSigs.Count, (p, i) =>
        {
            var ts = pc.TimeSigs[i];
            var b = (byte*)p;
            *(long*)b = ts.Tick;
            b[8] = (byte)ts.Num; b[9] = (byte)ts.DenExp; b[10] = 24; b[11] = 8;
            *(long*)(b + 16) = ts.MeasureTicks;
        });

        // ---- beat lines ----
        var beats = chart.BeatMap;
        foreach (var (us, type) in pc.Beats)
        {
            var pos = new GMicro(us);
            var bt = (GBeat)type;
            beats.Add(ref pos, ref bt);
        }
        beats.RefreshCaches();

        // ---- instruments ----
        if (pc.Guitar.Any) FillGuitar(chart.FiveFretGuitar, pc.Guitar);
        if (pc.Bass.Any) FillGuitar(chart.FiveFretRhythm, pc.Bass);
        if (pc.Drums.Any) FillDrums(chart.FourLaneDrums, pc.Drums);
        if (pc.Pad5 != null && pc.Pad5.Any) FillPad(chart.FiveLanePad, pc.Pad5);
        if (pc.Pad4 != null && pc.Pad4.Any) FillPad(chart.FourLanePad, pc.Pad4);
        VocalsFilled = false;
        if (pc.Vocals != null && pc.Vocals.Any)
        {
            try { FillVocals(chart.LeadVocals, pc.Vocals); VocalsFilled = true; }
            catch (Exception e)
            {
                Plugin.L.LogError("Vocals could not be written (song plays without them): " + e);
                try { chart.LeadVocals.Clear(); } catch { }
            }
        }

        long endUs = Math.Max(pc.NoteEndUs + 2_000_000, pc.Beats.Count > 0 ? pc.Beats[^1].Us : 0);
        chart._noteEndTime = new GMicro(pc.NoteEndUs);
        chart._endTime = new GMicro(endUs);
        return chart;
    }

    static void FillGuitar(object track, OutGuitar g)
    {
        FillRanges(P(track, "Powers"), g.StarPower);
        FillRanges(P(track, "Solos"), g.Solos);
        string[] names = { "Easy", "Medium", "Hard", "Expert" };
        for (int d = 0; d < 4; d++)
        {
            var src = g.Diffs[d];
            var diff = P(track, names[d]);
            FillTimed(P(diff, "Notes"), 8, src.Notes.Count, (t, u, e, i) =>
            {
                var n = src.Notes[i];
                *t = n.Tick; *u = n.Us;
                e[0] = n.Mask; e[1] = n.Count; e[2] = n.Style; e[3] = n.SustainCount;
                *(int*)(e + 4) = n.SustainIndex;
            });
            FillTimed(P(diff, "Sustains"), 3, src.Sustains.Count, (t, u, e, i) =>
            {
                var s = src.Sustains[i];
                *t = s.EndTick; *u = s.EndUs;
                e[0] = s.Mask; e[1] = s.Count; e[2] = 0;
            });
        }
    }

    /// <summary>
    /// GamePadTrack difficulties: PadNote { i32 laneMask; u8 laneCount; u8 sustainCount; pad; i32 sustainIndex } (12 bytes),
    /// PadSustain { i32 laneMask } (4 bytes, stored at the sustain END time like guitar sustains).
    /// </summary>
    static void FillPad(object track, OutGuitar g)
    {
        FillRanges(P(track, "Powers"), g.StarPower);
        FillRanges(P(track, "Solos"), g.Solos);
        string[] names = { "Easy", "Medium", "Hard", "Expert" };
        for (int d = 0; d < 4; d++)
        {
            var src = g.Diffs[d];
            var diff = P(track, names[d]);
            FillTimed(P(diff, "Notes"), 12, src.Notes.Count, (t, u, e, i) =>
            {
                var n = src.Notes[i];
                *t = n.Tick; *u = n.Us;
                *(int*)e = n.Mask; e[4] = n.Count; e[5] = n.SustainCount; e[6] = 0; e[7] = 0;
                *(int*)(e + 8) = n.SustainIndex;
            });
            FillTimed(P(diff, "Sustains"), 4, src.Sustains.Count, (t, u, e, i) =>
            {
                var s = src.Sustains[i];
                *t = s.EndTick; *u = s.EndUs;
                *(int*)e = s.Mask;
            });
        }
    }

    static void FillDrums(object track, OutDrums dr)
    {
        FillRanges(P(track, "Powers"), dr.StarPower);
        FillRanges(P(track, "Solos"), dr.Solos);
        FillRanges(P(track, "Activations"), dr.Activations);
        string[] names = { "Easy", "Medium", "Hard", "Expert" };
        for (int d = 0; d < 4; d++)
        {
            var src = dr.Diffs[d];
            FillList(P(track, names[d]), 24, src.Count, (p, i) =>
            {
                var n = src[i];
                var b = (byte*)p;
                *(long*)b = n.Tick; *(long*)(b + 8) = n.Us;
                b[16] = n.Lanes; b[17] = n.Dynamics; b[18] = n.Flags;
            });
        }
    }

    /// <summary>
    /// Lead vocals (see Charts.VocalFormat for the format). VocalsTrack._parts[0] is the lead part:
    ///   VocalPart.NoteSpline  NativeList&lt;VocalSplinePoint { long us; u8 raw; pad }&gt;   16 bytes
    ///   VocalPart.Lyrics      ManagedList&lt;(Microseconds, NonNullString)&gt;           16 bytes
    ///   VocalPhrases_1/_2     NativeList&lt;VocalPhrase { long start; long end; i32 type; pad }&gt; 24 bytes
    ///   PowerPhrases / RangeShifts / PowerWindows  NativeList&lt;(Microseconds, Microseconds)&gt; 16 bytes
    ///   LyricShifts / PlayablePercussion / SoundOnlyPercussion  NativeList&lt;Microseconds&gt;  8 bytes
    /// </summary>
    static void FillVocals(RebirthCommon.Parsing.Vocals.VocalsTrack track, OutVocals v)
    {
        var part = track[0] ?? throw new InvalidOperationException("VocalsTrack has no lead part");

        FillList(part.NoteSpline, 16, v.Spline.Count, (p, i) =>
        {
            *(long*)p = v.Spline[i].Us;
            ((byte*)p)[8] = v.Spline[i].Raw;
        });
        GameVenue.FillTimedStrings(part.Lyrics, v.Lyrics);

        FillPhrases(track.VocalPhrases_1, v.Phrases);
        FillPhrases(track.VocalPhrases_2, v.Phrases);   // lead: player-2 phrases (note 106) mirror player 1
        FillRanges(track.PowerPhrases, v.StarPower);
        FillRanges(track.RangeShifts, v.RangeShifts);
        FillRanges(track.PowerWindows, v.PowerWindows);
        FillTimes(track.LyricShifts, v.LyricShifts);
        FillTimes(track.PlayablePercussion, v.PlayablePercussion);
        FillTimes(track.SoundOnlyPercussion, v.SoundOnlyPercussion);
    }

    static void FillPhrases(object list, List<(long StartUs, long EndUs, int Type)> phrases) =>
        FillList(list, 24, phrases.Count, (p, i) =>
        {
            ((long*)p)[0] = phrases[i].StartUs; ((long*)p)[1] = phrases[i].EndUs;
            *(int*)(p + 16) = phrases[i].Type;
        });

    static void FillTimes(object list, List<long> times) =>
        FillList(list, 8, times.Count, (p, i) => *(long*)p = times[i]);

    static void FillRanges(object list, List<(long StartUs, long EndUs)> ranges) =>
        FillList(list, 16, ranges.Count, (p, i) => { ((long*)p)[0] = ranges[i].StartUs; ((long*)p)[1] = ranges[i].EndUs; });

    // ---- raw native-buffer helpers (avoid Il2CppInterop generic struct marshalling) ----

    static object P(object o, string name) =>
        o.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(o)
        ?? throw new MissingMemberException(o.GetType().Name, name);

    static IntPtr Unbox(object ptr) => ptr switch
    {
        Pointer => (IntPtr)Pointer.Unbox(ptr),
        IntPtr ip => ip,
        _ => throw new InvalidCastException($"unexpected pointer type {ptr?.GetType()}"),
    };

    /// <summary>Replaces the contents of a game NativeList&lt;T&gt; with raw elements.</summary>
    internal static void FillList(object list, int elemSize, int count, Action<IntPtr, int> write)
    {
        var t = list.GetType();
        t.GetMethod("Clear").Invoke(list, null);
        if (count == 0) return;
        t.GetProperty("Capacity").SetValue(list, count);
        var data = Unbox(t.GetProperty("Data").GetValue(list));
        if (data == IntPtr.Zero) throw new InvalidOperationException("NativeList allocation failed");
        new Span<byte>((void*)data, elemSize * count).Clear();
        for (int i = 0; i < count; i++) write(data + i * elemSize, i);
        t.GetProperty("Count").SetValue(list, count);
        int bytes = (int)t.GetProperty("CountInBytes").GetValue(list);
        if (bytes != elemSize * count) throw new InvalidOperationException($"{t.Name}: element size mismatch ({bytes / count} != {elemSize})");
    }

    delegate void TimedWriter(long* ticks, long* us, byte* elem, int i);

    /// <summary>Fills a game TimedCollection&lt;T&gt; (parallel ticks / µs / element arrays).</summary>
    static void FillTimed(object coll, int elemSize, int count, TimedWriter write)
    {
        var t = coll.GetType();
        t.GetMethod("Resize").Invoke(coll, new object[] { count });
        if (count == 0) return;
        int total = (int)t.GetProperty("TotalBytes").GetValue(coll);
        if (total / count - 16 != elemSize) throw new InvalidOperationException($"TimedCollection element size mismatch ({total / count - 16} != {elemSize})");
        var ticks = (long*)Unbox(t.GetProperty("Ticks").GetValue(coll));
        var us = (long*)Unbox(t.GetProperty("Microseconds").GetValue(coll));
        var el = (byte*)Unbox(t.GetProperty("Elements").GetValue(coll));
        for (int i = 0; i < count; i++) write(ticks + i, us + i, el + (long)i * elemSize, i);
    }
}
