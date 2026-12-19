using System;
using System.Collections.Generic;
using System.Linq;

namespace BackstagePass.Charts;

// Format-neutral intermediate representation of a Clone Hero chart.
// Everything is in ticks; ChartModel.TempoMap converts to microseconds.

public enum Diff { Easy = 0, Medium = 1, Hard = 2, Expert = 3 }

public enum Force { None, Hopo, Strum, Flip }

/// <summary>A single fret press (one lane) as written in the source file.</summary>
public struct RawFret
{
    public long Tick;
    public long Length;
    public int Lane; // 0 = open, 1..5 = green..orange
}

public class GuitarPart
{
    public readonly List<RawFret>[] Frets = { new(), new(), new(), new() };
    // Marker ranges (ticks, end exclusive). Per-difficulty for MIDI, shared for .chart.
    public readonly List<(long Start, long End)>[] ForceHopo = { new(), new(), new(), new() };
    public readonly List<(long Start, long End)>[] ForceStrum = { new(), new(), new(), new() };
    public readonly List<(long Start, long End)>[] Tap = { new(), new(), new(), new() };
    public readonly List<(long Start, long End)>[] Open = { new(), new(), new(), new() };
    // .chart only: per-note flip/tap flags at exact ticks.
    public readonly HashSet<long>[] FlipAt = { new(), new(), new(), new() };
    public readonly HashSet<long>[] TapAt = { new(), new(), new(), new() };
    public readonly List<(long Start, long End)> StarPower = new();
    public readonly List<(long Start, long End)> Solos = new();

    public bool HasNotes => Frets.Any(f => f.Count > 0);
}

[Flags]
public enum DrumHit : byte
{
    None = 0,
    Kick = 1, Snare = 2,
    YellowPad = 4, BluePad = 8, GreenPad = 16,
    YellowCymbal = 32, BlueCymbal = 64, GreenCymbal = 128,
}

public struct RawDrum
{
    public long Tick;
    public int Pad;      // 0 kick, 1 red, 2 yellow, 3 blue, 4 green(4-lane)/orange(5-lane), 5 green(5-lane)
    public bool DoubleKick;
}

public class DrumPart
{
    public readonly List<RawDrum>[] Hits = { new(), new(), new(), new() };
    public readonly List<(long Start, long End)> TomYellow = new(), TomBlue = new(), TomGreen = new();
    // .chart cymbal markers (exact ticks, per difficulty)
    public readonly HashSet<long>[] CymY = { new(), new(), new(), new() };
    public readonly HashSet<long>[] CymB = { new(), new(), new(), new() };
    public readonly HashSet<long>[] CymG = { new(), new(), new(), new() };
    public readonly List<(long Start, long End)> Flams = new();
    public readonly List<(long Start, long End)> StarPower = new();
    public readonly List<(long Start, long End)> Solos = new();
    public readonly List<(long Start, long End)> Fills = new();
    public bool FiveLane;
    public bool FromChartFile; // .chart: pads by default, cymbal markers make cymbals

    public bool HasNotes => Hits.Any(h => h.Count > 0);
}

public class ChartModel
{
    public long Resolution = 192;
    public readonly List<(long Tick, long UsPerQuarter)> Tempos = new();
    public readonly List<(long Tick, int Num, int DenExp)> TimeSigs = new();
    public readonly List<(long Tick, string Name)> Sections = new();
    /// <summary>Venue/lighting text events (brackets stripped), e.g. "lighting (chorus)", "coop_g_near".</summary>
    public readonly List<(long Tick, string Text)> VenueText = new();
    public GuitarPart Guitar = new(), Bass = new(), Rhythm = new(), Keys = new();
    public DrumPart Drums = new();
    public bool IsMidi;
    public long LastTick;

    public void Normalize()
    {
        Tempos.Sort((a, b) => a.Tick.CompareTo(b.Tick));
        if (Tempos.Count == 0 || Tempos[0].Tick != 0) Tempos.Insert(0, (0, 500000));
        TimeSigs.Sort((a, b) => a.Tick.CompareTo(b.Tick));
        if (TimeSigs.Count == 0 || TimeSigs[0].Tick != 0) TimeSigs.Insert(0, (0, 4, 2));
        foreach (var p in new[] { Guitar, Bass, Rhythm, Keys })
            foreach (var f in p.Frets) f.Sort((a, b) => a.Tick != b.Tick ? a.Tick.CompareTo(b.Tick) : a.Lane.CompareTo(b.Lane));
        foreach (var h in Drums.Hits) h.Sort((a, b) => a.Tick.CompareTo(b.Tick));
        Sections.Sort((a, b) => a.Tick.CompareTo(b.Tick));
        VenueText.Sort((a, b) => a.Tick.CompareTo(b.Tick));
    }

    // ---- tick -> microseconds ----
    long[] _tempoUs;

    public void BuildTempoMap()
    {
        _tempoUs = new long[Tempos.Count];
        for (int i = 1; i < Tempos.Count; i++)
        {
            var (pt, pu) = Tempos[i - 1];
            _tempoUs[i] = _tempoUs[i - 1] + (long)Math.Round((double)(Tempos[i].Tick - pt) * pu / Resolution);
        }
    }

    public long TempoPositionUs(int index) => _tempoUs[index];

    public long TickToUs(long tick)
    {
        int lo = 0, hi = Tempos.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (Tempos[mid].Tick <= tick) lo = mid; else hi = mid - 1;
        }
        var (t, u) = Tempos[lo];
        return _tempoUs[lo] + (long)Math.Round((double)(tick - t) * u / Resolution);
    }
}

internal static class RangeExt
{
    public static bool Contains(this List<(long Start, long End)> ranges, long tick)
    {
        foreach (var (s, e) in ranges)
            if (tick >= s && tick < Math.Max(e, s + 1)) return true;
        return false;
    }
}
