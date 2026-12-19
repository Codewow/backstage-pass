using System;
using System.Collections.Generic;
using System.Linq;

namespace BackstagePass.Charts;

// Game-ready (but still game-type-free) note data produced from a ChartModel.

public struct OutSustain
{
    public byte Mask, Count;
    public long EndTick, EndUs;
}

public struct OutGuitarNote
{
    public long Tick, Us;
    public byte Mask, Count, Style; // Style: 0 strum, 1 hopo, 2 tap
    public int SustainIndex;
    public byte SustainCount;
}

public class OutGuitarDiff
{
    public readonly List<OutGuitarNote> Notes = new();
    public readonly List<OutSustain> Sustains = new();
}

public class OutGuitar
{
    public readonly OutGuitarDiff[] Diffs = { new(), new(), new(), new() };
    public readonly List<(long StartUs, long EndUs)> StarPower = new(), Solos = new();
    public bool Any => Diffs.Any(d => d.Notes.Count > 0);
}

public struct OutDrumNote
{
    public long Tick, Us;
    public byte Lanes, Dynamics, Flags;
}

public class OutDrums
{
    public readonly List<OutDrumNote>[] Diffs = { new(), new(), new(), new() };
    public readonly List<(long StartUs, long EndUs)> StarPower = new(), Solos = new(), Activations = new();
    public bool Any => Diffs.Any(d => d.Count > 0);
}

public class ProcessedChart
{
    public ChartModel Model;
    public OutGuitar Guitar, Bass;
    public OutGuitar Pad5;          // 5-lane gamepad chart derived from a guitar part (lanes 1-5 = G R Y B O)
    public OutDrums Drums;
    public readonly List<(long Us, int Type)> Beats = new(); // 0 measure, 1 strong, 2 weak
    public readonly List<(long Tick, int Num, int DenExp, long MeasureTicks)> TimeSigs = new();
    public long NoteEndUs;
}

public class ChartOptions
{
    public long HopoThresholdTicks = -1;   // song.ini hopo_frequency (ticks), -1 = default
    public bool EighthNoteHopo;
    public long SustainCutoffTicks = -1;   // song.ini sustain_cutoff_threshold
    public bool? ProDrums;                 // song.ini pro_drums
    public bool FiveLaneDrums;             // song.ini five_lane_drums
    // Which song part feeds each 5-fret slot (decided by Library.PartChoice; a missing part falls back to the slot's own).
    public PartSource Lead = PartSource.Guitar, BassSlot = PartSource.Bass, Pad = PartSource.Guitar;
}

/// <summary>A 5-fret song part. Off = no chart (gamepad only).</summary>
public enum PartSource { Guitar, Bass, Keys, Off }

public static class ChartProcessor
{
    public static ProcessedChart Process(ChartModel m, ChartOptions opt)
    {
        m.BuildTempoMap();
        var pc = new ProcessedChart { Model = m };
        long res = m.Resolution;

        long hopo = opt.HopoThresholdTicks > 0
            ? opt.HopoThresholdTicks * res / 480
            : opt.EighthNoteHopo ? res / 2 + 1
            : m.IsMidi ? res / 3 + 1 : 65 * res / 192;
        long susCut = opt.SustainCutoffTicks >= 0 ? opt.SustainCutoffTicks * res / 480 : (m.IsMidi ? res / 3 : 0);

        GuitarPart bassPart = m.Bass.HasNotes ? m.Bass : m.Rhythm;
        GuitarPart Part(PartSource p, GuitarPart natural)
        {
            var g = p switch { PartSource.Guitar => m.Guitar, PartSource.Bass => bassPart, PartSource.Keys => m.Keys, _ => null };
            return g != null && g.HasNotes ? g : natural;
        }
        pc.Guitar = BuildGuitar(m, Part(opt.Lead, m.Guitar), hopo, susCut);
        pc.Bass = BuildGuitar(m, Part(opt.BassSlot, bassPart), hopo, susCut);
        pc.Drums = BuildDrums(m, m.Drums, opt);
        if (opt.Pad == PartSource.Off) pc.Pad5 = new OutGuitar();
        else
        {
            var padPart = Part(opt.Pad, null) ?? new[] { m.Guitar, bassPart, m.Keys }.FirstOrDefault(g => g.HasNotes);
            pc.Pad5 = padPart == null ? new OutGuitar() : ToPad(BuildGuitar(m, padPart, hopo, susCut));
        }

        BuildTimeSigs(m, pc);
        BuildBeats(m, pc);

        long end = 0;
        foreach (var g in new[] { pc.Guitar, pc.Bass })
            foreach (var d in g.Diffs)
            {
                if (d.Notes.Count > 0) end = Math.Max(end, d.Notes[^1].Us);
                foreach (var s in d.Sustains) end = Math.Max(end, s.EndUs);
            }
        foreach (var d in pc.Drums.Diffs) if (d.Count > 0) end = Math.Max(end, d[^1].Us);
        pc.NoteEndUs = end;
        return pc;
    }

    static List<(long, long)> ToUs(ChartModel m, List<(long Start, long End)> ranges)
    {
        var r = new List<(long, long)>();
        foreach (var (s, e) in ranges)
        {
            long ee = e == long.MaxValue ? m.LastTick : e;
            if (ee <= s) continue;
            r.Add((m.TickToUs(s), m.TickToUs(ee)));
        }
        r.Sort();
        return r;
    }

    /// <summary>
    /// 5-lane gamepad chart from a processed guitar part. The game maps pad lanes to guitar frets as
    /// guitarMask = padMask &lt;&lt; 1 (lanes 1-5 = G R Y B O), so the pad mask is the fret mask without the
    /// open bit. The pad has no open lane and no strum/HOPO/tap, so open notes are dropped and styles ignored.
    /// </summary>
    public static OutGuitar ToPad(OutGuitar src)
    {
        var pad = new OutGuitar();
        pad.StarPower.AddRange(src.StarPower);
        pad.Solos.AddRange(src.Solos);
        for (int d = 0; d < 4; d++)
        {
            var from = src.Diffs[d]; var to = pad.Diffs[d];
            foreach (var n in from.Notes)
            {
                byte mask = (byte)(n.Mask >> 1);
                if (mask == 0) continue;                       // open note
                var note = new OutGuitarNote { Tick = n.Tick, Us = n.Us, Mask = mask, Count = (byte)BitCount(mask), SustainIndex = to.Sustains.Count };
                for (int k = 0; k < n.SustainCount; k++)
                {
                    var s = from.Sustains[n.SustainIndex + k];
                    byte sm = (byte)(s.Mask >> 1);
                    if (sm == 0) continue;
                    to.Sustains.Add(new OutSustain { Mask = sm, Count = (byte)BitCount(sm), EndTick = s.EndTick, EndUs = s.EndUs });
                    note.SustainCount++;
                }
                to.Notes.Add(note);
            }
        }
        return pad;
    }

    static OutGuitar BuildGuitar(ChartModel m, GuitarPart part, long hopoThreshold, long susCut)
    {
        var og = new OutGuitar();
        og.StarPower.AddRange(ToUs(m, part.StarPower));
        og.Solos.AddRange(ToUs(m, part.Solos));

        for (int d = 0; d < 4; d++)
        {
            var od = og.Diffs[d];
            var frets = part.Frets[d];
            int i = 0;
            byte prevMask = 0; long prevTick = long.MinValue;
            while (i < frets.Count)
            {
                long tick = frets[i].Tick;
                var lanes = new List<RawFret>();
                while (i < frets.Count && frets[i].Tick == tick) { lanes.Add(frets[i]); i++; }

                // MIDI open-note sysex converts green to open.
                if (part.Open[d].Contains(tick))
                    for (int k = 0; k < lanes.Count; k++) if (lanes[k].Lane == 1) { var f = lanes[k]; f.Lane = 0; lanes[k] = f; }

                // An open note combined with frets: drop the open (not playable as a chord).
                if (lanes.Count > 1 && lanes.Any(l => l.Lane == 0)) lanes.RemoveAll(l => l.Lane == 0);

                byte mask = 0;
                foreach (var l in lanes) mask |= (byte)(1 << l.Lane);
                int count = BitCount(mask);

                // Natural HOPO
                // Single note, close to the previous note, on a different fret, and not a
                // note that was part of the preceding chord.
                bool natural = count == 1
                               && prevTick != long.MinValue
                               && tick - prevTick <= hopoThreshold
                               && mask != prevMask
                               && !(BitCount(prevMask) > 1 && (prevMask & mask) != 0);

                byte style = natural ? (byte)1 : (byte)0;
                if (m.IsMidi)
                {
                    if (part.ForceHopo[d].Contains(tick)) style = 1;
                    if (part.ForceStrum[d].Contains(tick)) style = 0;
                }
                else if (part.FlipAt[d].Contains(tick)) style = style == 1 ? (byte)0 : (byte)1;
                if (part.Tap[d].Contains(tick) || part.TapAt[d].Contains(tick)) style = 2;

                // Sustains grouped by end tick (disjoint chord sustains).
                var note = new OutGuitarNote
                {
                    Tick = tick, Us = m.TickToUs(tick), Mask = mask, Count = (byte)count, Style = style,
                    SustainIndex = od.Sustains.Count,
                };
                var byEnd = new SortedDictionary<long, byte>();
                foreach (var l in lanes)
                {
                    if (l.Length <= susCut || l.Length <= 0) continue;
                    long endTick = tick + l.Length;
                    byEnd.TryGetValue(endTick, out var bm);
                    byEnd[endTick] = (byte)(bm | (1 << l.Lane));
                }
                foreach (var (endTick, bm) in byEnd)
                    od.Sustains.Add(new OutSustain { Mask = bm, Count = (byte)BitCount(bm), EndTick = endTick, EndUs = m.TickToUs(endTick) });
                note.SustainCount = (byte)byEnd.Count;
                od.Notes.Add(note);

                prevMask = mask; prevTick = tick;
            }
        }
        return og;
    }

    static OutDrums BuildDrums(ChartModel m, DrumPart dp, ChartOptions opt)
    {
        var od = new OutDrums();
        od.StarPower.AddRange(ToUs(m, dp.StarPower));
        od.Solos.AddRange(ToUs(m, dp.Solos));
        od.Activations.AddRange(ToUs(m, dp.Fills));

        bool fiveLane = dp.FiveLane || opt.FiveLaneDrums;
        bool hasTomMarkers = dp.TomYellow.Count + dp.TomBlue.Count + dp.TomGreen.Count > 0;
        bool hasCymMarkers = dp.CymY.Any(s => s.Count > 0) || dp.CymB.Any(s => s.Count > 0) || dp.CymG.Any(s => s.Count > 0);
        bool pro = opt.ProDrums ?? (dp.FromChartFile ? hasCymMarkers : hasTomMarkers);

        for (int d = 0; d < 4; d++)
        {
            var hits = dp.Hits[d];
            int i = 0;
            while (i < hits.Count)
            {
                long tick = hits[i].Tick;
                DrumHit lanes = 0; bool kick = false, dbl = false;
                for (; i < hits.Count && hits[i].Tick == tick; i++)
                {
                    var h = hits[i];
                    switch (h.Pad)
                    {
                        case 0: if (h.DoubleKick) dbl = true; else kick = true; break;
                        case 1: lanes |= DrumHit.Snare; break;
                        case 2:
                            lanes |= fiveLane ? DrumHit.YellowCymbal
                                : IsCymbal(pro, dp.FromChartFile, dp.CymY[d], dp.TomYellow, tick) ? DrumHit.YellowCymbal : DrumHit.YellowPad;
                            break;
                        case 3:
                            lanes |= fiveLane ? DrumHit.BluePad
                                : IsCymbal(pro, dp.FromChartFile, dp.CymB[d], dp.TomBlue, tick) ? DrumHit.BlueCymbal : DrumHit.BluePad;
                            break;
                        case 4:
                            lanes |= fiveLane ? DrumHit.GreenCymbal
                                : IsCymbal(pro, dp.FromChartFile, dp.CymG[d], dp.TomGreen, tick) ? DrumHit.GreenCymbal : DrumHit.GreenPad;
                            break;
                        case 5: lanes |= DrumHit.GreenPad; break;
                    }
                }
                byte flags = 0;
                if (kick || dbl) lanes |= DrumHit.Kick;
                if (dbl && !kick) flags |= 1; // PlusKickOnly
                if (dp.Flams.Contains(tick) && (lanes & ~DrumHit.Kick) != 0) flags |= 4;
                if (lanes == 0) continue;
                od.Diffs[d].Add(new OutDrumNote { Tick = tick, Us = m.TickToUs(tick), Lanes = (byte)lanes, Flags = flags });
            }
        }
        return od;
    }

    static bool IsCymbal(bool pro, bool chartFile, HashSet<long> cymAt, List<(long, long)> tomRanges, long tick)
    {
        if (!pro) return false;
        return chartFile ? cymAt.Contains(tick) : !tomRanges.Contains(tick);
    }

    static void BuildTimeSigs(ChartModel m, ProcessedChart pc)
    {
        long res = m.Resolution;
        long measurePos = 0;
        for (int i = 0; i < m.TimeSigs.Count; i++)
        {
            var (tick, num, den) = m.TimeSigs[i];
            if (i > 0)
            {
                var (pt, pn, pd) = m.TimeSigs[i - 1];
                double quarterPerMeasure = pn * res * 4.0 / (1 << pd);
                measurePos += (long)Math.Round((tick - pt) / quarterPerMeasure * res * 4);
            }
            pc.TimeSigs.Add((tick, num, den, measurePos));
        }
    }

    static void BuildBeats(ChartModel m, ProcessedChart pc)
    {
        long res = m.Resolution;
        long endTick = m.LastTick + res * 4;
        for (int i = 0; i < m.TimeSigs.Count; i++)
        {
            var (tick, num, den) = m.TimeSigs[i];
            long next = i + 1 < m.TimeSigs.Count ? m.TimeSigs[i + 1].Tick : endTick;
            long beatLen = Math.Max(1, res * 4 / (1L << den));
            int beatInMeasure = 0;
            for (long t = tick; t < next; t += beatLen)
            {
                pc.Beats.Add((m.TickToUs(t), beatInMeasure == 0 ? 0 : 1));
                beatInMeasure = (beatInMeasure + 1) % Math.Max(1, num);
            }
        }
    }

    static int BitCount(int v) { int c = 0; while (v != 0) { c += v & 1; v >>= 1; } return c; }
}
