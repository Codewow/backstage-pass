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

/// <summary>
/// Per-note markers taken from a Rock Band / Clone Hero lyric (the text keeps its markers in
/// <see cref="VocalNote.Lyric"/>; <see cref="VocalLyrics.Parse"/> derives these flags from it).
/// </summary>
[Flags]
public enum VocalNoteFlags : byte
{
    None = 0,
    /// <summary>Unpitched / spoken note ('#' suffix, or '*').</summary>
    Talkie = 1,
    /// <summary>Unpitched note with lenient scoring ('^' suffix). Treated like <see cref="Talkie"/>.</summary>
    TalkieLenient = 2,
    /// <summary>Lyric "+": slide from the previous note's pitch; continues the previous syllable.</summary>
    Slide = 4,
    /// <summary>'-' or '=' suffix: the syllable joins the next one (no space in between).</summary>
    JoinNext = 8,
    /// <summary>'$' marker: hidden lyric (harmony parts).</summary>
    Hidden = 16,
}

/// <summary>One vocal note. Ticks are in the chart's resolution.</summary>
public struct VocalNote
{
    public long Tick;
    public long Length;
    /// <summary>MIDI pitch 36..84 as charted (also set for talkies, where it is ignored).</summary>
    public int Pitch;
    /// <summary>The raw lyric text at the note start, markers included ("" when the note has none).</summary>
    public string Lyric;
    public VocalNoteFlags Flags;

    public bool IsTalkie => (Flags & (VocalNoteFlags.Talkie | VocalNoteFlags.TalkieLenient)) != 0;
    public bool IsSlide => (Flags & VocalNoteFlags.Slide) != 0;
    public long End => Tick + Length;
}

/// <summary>
/// A vocal part (PART VOCALS, HARM1..3, or the lyrics of a .chart file) in ticks.
/// MIDI layout (Rock Band / Clone Hero): notes 36..84 = sung notes, 96 = percussion (displayed / playable),
/// 97 = percussion (sound only), 105 / 106 = phrase markers (player 1 / player 2), 116 = star power,
/// 0 = range shift, 1 = lyric shift; lyrics are text / lyric meta events at the note starts.
/// </summary>
public class VocalPart
{
    /// <summary>Sung / spoken notes, sorted by tick, lyric attached.</summary>
    public readonly List<VocalNote> Notes = new();
    /// <summary>Every lyric event of the part (bracketed text commands excluded), sorted. .chart files only have these.</summary>
    public readonly List<(long Tick, string Text)> Lyrics = new();
    /// <summary>Phrase markers (note 105, or .chart phrase_start / phrase_end).</summary>
    public readonly List<(long Start, long End)> Phrases = new();
    /// <summary>Second-player phrase markers (note 106).</summary>
    public readonly List<(long Start, long End)> Phrases2 = new();
    public readonly List<(long Start, long End)> StarPower = new();
    /// <summary>Note 0: the pitch display range may change over this span.</summary>
    public readonly List<(long Start, long End)> RangeShifts = new();
    /// <summary>Note 1: force the lyric display to move to the next line here.</summary>
    public readonly List<long> LyricShifts = new();
    /// <summary>Note 96: percussion hits the singer plays (tap / clap).</summary>
    public readonly List<(long Tick, long Length)> Percussion = new();
    /// <summary>Note 97: percussion that is only heard, not played.</summary>
    public readonly List<(long Tick, long Length)> SoundOnlyPercussion = new();

    public bool HasNotes => Notes.Count > 0 || Percussion.Count > 0;
    public bool IsEmpty => !HasNotes && Lyrics.Count == 0;

    /// <summary>
    /// Gives each note the lyric at its start tick (or, failing that, the first unused lyric inside the
    /// note), and derives the note flags from the lyric markers.
    /// </summary>
    public void AttachLyrics()
    {
        var used = new bool[Lyrics.Count];
        int li = 0;
        for (int i = 0; i < Notes.Count; i++)
        {
            var n = Notes[i];
            while (li < Lyrics.Count && Lyrics[li].Tick < n.Tick) li++;
            int pick = -1;
            for (int k = li; k < Lyrics.Count && Lyrics[k].Tick <= Math.Max(n.Tick, n.End - 1); k++)
                if (!used[k]) { pick = k; break; }
            if (pick >= 0 && (Lyrics[pick].Tick == n.Tick || i + 1 >= Notes.Count || Lyrics[pick].Tick < Notes[i + 1].Tick))
            {
                used[pick] = true;
                n.Lyric = Lyrics[pick].Text;
            }
            n.Flags = VocalLyrics.Parse(n.Lyric);
            Notes[i] = n;
        }
    }

    public void Normalize()
    {
        Notes.Sort((a, b) => a.Tick.CompareTo(b.Tick));
        Lyrics.Sort((a, b) => a.Tick.CompareTo(b.Tick));
        Phrases.Sort(); Phrases2.Sort(); StarPower.Sort(); RangeShifts.Sort();
        LyricShifts.Sort(); Percussion.Sort(); SoundOnlyPercussion.Sort();
    }
}

/// <summary>Rock Band / Clone Hero lyric conventions.</summary>
public static class VocalLyrics
{
    /// <summary>Flags encoded in a lyric's markers.</summary>
    public static VocalNoteFlags Parse(string lyric)
    {
        var f = VocalNoteFlags.None;
        if (string.IsNullOrEmpty(lyric)) return f;
        var t = lyric.Trim();
        if (t.StartsWith("+")) f |= VocalNoteFlags.Slide;
        if (t.IndexOf('$') >= 0) f |= VocalNoteFlags.Hidden;
        // Markers are suffixes and may be stacked ("word-#", "word#-").
        for (int i = t.Length - 1; i >= 0; i--)
        {
            char c = t[i];
            if (c == '#' || c == '*') f |= VocalNoteFlags.Talkie;
            else if (c == '^') f |= VocalNoteFlags.TalkieLenient;
            else if (c == '-' || c == '=') f |= VocalNoteFlags.JoinNext;
            else if (c == '$' || c == '%' || c == '/' || c == '+') { }
            else break;
        }
        return f;
    }

    /// <summary>
    /// The lyric as the game displays it: RB markers that only steer gameplay are removed
    /// ('#', '^', '*', '$', '%', '/', a leading '+'), '_' becomes a space. A trailing '-' (join) and
    /// '=' (literal hyphen + join) and '§' (undertie) are kept because the game interprets those itself.
    /// </summary>
    public static string Display(string lyric)
    {
        if (string.IsNullOrEmpty(lyric)) return "";
        var s = lyric.Trim().Replace("$", "").Replace('_', ' ');
        if (s.StartsWith("+")) s = s.TrimStart('+');
        // Strip the trailing marker run, keeping '-' / '=' (in their original order).
        int end = s.Length;
        while (end > 0 && "#^*%/-=".IndexOf(s[end - 1]) >= 0) end--;
        var tail = new System.Text.StringBuilder();
        for (int i = end; i < s.Length; i++) if (s[i] == '-' || s[i] == '=') tail.Append(s[i]);
        return s.Substring(0, end) + tail;
    }

    /// <summary>True for text events that are commands, not lyrics ("[play]", "[idle]", ...).</summary>
    public static bool IsCommand(string text) => text.StartsWith("[") || text.EndsWith("]");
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
    /// <summary>Lead vocals (MIDI PART VOCALS, or the lyrics of a .chart file).</summary>
    public VocalPart Vocals = new();
    /// <summary>Harmony parts HARM1..HARM3. The game has no harmony mode; HARM1 stands in for a missing lead part.</summary>
    public readonly VocalPart[] Harmonies = { new(), new(), new() };

    /// <summary>The part sung as lead vocals: PART VOCALS, or HARM1 when the song has no lead vocal notes.</summary>
    public VocalPart LeadVocalPart => !Vocals.HasNotes && Harmonies[0].HasNotes ? Harmonies[0] : Vocals;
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
        Vocals.Normalize();
        foreach (var h in Harmonies) h.Normalize();
    }

    // ---- song.ini delay ----

    /// <summary>
    /// Applies a song.ini <c>delay</c> (Clone Hero semantics: a positive delay plays the chart later relative
    /// to the audio) by editing the tempo map, so ticks and microseconds stay consistent everywhere:
    /// <list type="bullet">
    /// <item>positive: whole measures (of the first time signature) are inserted at tick 0 with a tempo chosen so
    /// they last exactly <paramref name="delayUs"/>; every event moves later by that many ticks.</item>
    /// <item>negative: the empty stretch before the first event is played faster so it is <paramref name="delayUs"/>
    /// shorter. Only possible when that stretch is long enough.</item>
    /// </list>
    /// Call after <see cref="Normalize"/> and before <see cref="BuildTempoMap"/>. Returns the ticks inserted at the
    /// start (0 for a negative delay), or -1 when the delay could not be applied.
    /// </summary>
    public long ApplyDelay(long delayUs)
    {
        if (delayUs == 0) return 0;
        if (Tempos.Count == 0 || TimeSigs.Count == 0) Normalize();
        if (delayUs > 0)
        {
            var (_, num, den) = TimeSigs[0];
            long measureTicks = Math.Max(1, num * Resolution * 4 / (1L << den));
            double measureUs = (double)measureTicks * Tempos[0].UsPerQuarter / Resolution;
            long measures = Math.Max(1, (long)Math.Round(delayUs / measureUs));
            long k = measures * measureTicks;
            long upq = Math.Max(1, (long)Math.Round((double)delayUs * Resolution / k));
            ShiftTicks(k);
            Tempos.Insert(0, (0, upq));
            TimeSigs.Insert(0, (0, num, den));
            return k;
        }
        else
        {
            long cut = -delayUs;
            long first = FirstEventTick();
            long x = Tempos.Count > 1 ? Math.Min(first, Tempos[1].Tick) : first;
            if (x <= 0 || x == long.MaxValue) return -1;
            double spanUs = (double)x * Tempos[0].UsPerQuarter / Resolution;
            // keep at least a short lead-in (and a sane tempo) before the first event
            if (spanUs - cut < Math.Min(250_000, spanUs * 0.1)) return -1;
            long upq = Math.Max(1, (long)Math.Round((spanUs - cut) * Resolution / x));
            if (Tempos.Count < 2 || Tempos[1].Tick != x) Tempos.Insert(1, (x, Tempos[0].UsPerQuarter));
            Tempos[0] = (0, upq);
            return 0;
        }
    }

    /// <summary>Earliest tick of any note, marker, lyric, section or venue event (tempo / time signatures excluded).</summary>
    public long FirstEventTick()
    {
        long min = long.MaxValue;
        foreach (var t in EventTicks()) if (t < min) min = t;
        return min;
    }

    /// <summary>Every event tick in the chart except tempo / time signatures (range ends included).</summary>
    public IEnumerable<long> EventTicks()
    {
        foreach (var x in Sections) yield return x.Tick;
        foreach (var x in VenueText) yield return x.Tick;
        foreach (var p in new[] { Guitar, Bass, Rhythm, Keys })
        {
            for (int d = 0; d < 4; d++)
            {
                foreach (var f in p.Frets[d]) yield return f.Tick;
                foreach (var r in new[] { p.ForceHopo[d], p.ForceStrum[d], p.Tap[d], p.Open[d] }) foreach (var x in r) yield return x.Start;
                foreach (var x in p.FlipAt[d]) yield return x;
                foreach (var x in p.TapAt[d]) yield return x;
            }
            foreach (var x in p.StarPower) yield return x.Start;
            foreach (var x in p.Solos) yield return x.Start;
        }
        var dr = Drums;
        for (int d = 0; d < 4; d++)
        {
            foreach (var h in dr.Hits[d]) yield return h.Tick;
            foreach (var x in dr.CymY[d]) yield return x;
            foreach (var x in dr.CymB[d]) yield return x;
            foreach (var x in dr.CymG[d]) yield return x;
        }
        foreach (var r in new[] { dr.TomYellow, dr.TomBlue, dr.TomGreen, dr.Flams, dr.StarPower, dr.Solos, dr.Fills }) foreach (var x in r) yield return x.Start;
        foreach (var v in new[] { Vocals }.Concat(Harmonies))
        {
            foreach (var n in v.Notes) yield return n.Tick;
            foreach (var l in v.Lyrics) yield return l.Tick;
            foreach (var r in new[] { v.Phrases, v.Phrases2, v.StarPower, v.RangeShifts }) foreach (var x in r) yield return x.Start;
            foreach (var x in v.LyricShifts) yield return x;
            foreach (var x in v.Percussion) yield return x.Tick;
            foreach (var x in v.SoundOnlyPercussion) yield return x.Tick;
        }
    }

    /// <summary>Moves every tick-positioned item (tempo and time signatures included) later by <paramref name="k"/> ticks.</summary>
    void ShiftTicks(long k)
    {
        static long S(long t, long k) => t == long.MaxValue ? t : t + k;
        static void R(List<(long Start, long End)> l, long k) { for (int i = 0; i < l.Count; i++) l[i] = (S(l[i].Start, k), S(l[i].End, k)); }
        static void H(HashSet<long> h, long k) { var a = h.ToArray(); h.Clear(); foreach (var t in a) h.Add(S(t, k)); }

        for (int i = 0; i < Tempos.Count; i++) Tempos[i] = (Tempos[i].Tick + k, Tempos[i].UsPerQuarter);
        for (int i = 0; i < TimeSigs.Count; i++) TimeSigs[i] = (TimeSigs[i].Tick + k, TimeSigs[i].Num, TimeSigs[i].DenExp);
        for (int i = 0; i < Sections.Count; i++) Sections[i] = (Sections[i].Tick + k, Sections[i].Name);
        for (int i = 0; i < VenueText.Count; i++) VenueText[i] = (VenueText[i].Tick + k, VenueText[i].Text);
        foreach (var p in new[] { Guitar, Bass, Rhythm, Keys })
        {
            for (int d = 0; d < 4; d++)
            {
                var f = p.Frets[d];
                for (int i = 0; i < f.Count; i++) { var x = f[i]; x.Tick += k; f[i] = x; }
                R(p.ForceHopo[d], k); R(p.ForceStrum[d], k); R(p.Tap[d], k); R(p.Open[d], k);
                H(p.FlipAt[d], k); H(p.TapAt[d], k);
            }
            R(p.StarPower, k); R(p.Solos, k);
        }
        var dr = Drums;
        for (int d = 0; d < 4; d++)
        {
            var h = dr.Hits[d];
            for (int i = 0; i < h.Count; i++) { var x = h[i]; x.Tick += k; h[i] = x; }
            H(dr.CymY[d], k); H(dr.CymB[d], k); H(dr.CymG[d], k);
        }
        R(dr.TomYellow, k); R(dr.TomBlue, k); R(dr.TomGreen, k); R(dr.Flams, k); R(dr.StarPower, k); R(dr.Solos, k); R(dr.Fills, k);
        foreach (var v in new[] { Vocals }.Concat(Harmonies))
        {
            for (int i = 0; i < v.Notes.Count; i++) { var n = v.Notes[i]; n.Tick += k; v.Notes[i] = n; }
            for (int i = 0; i < v.Lyrics.Count; i++) v.Lyrics[i] = (v.Lyrics[i].Tick + k, v.Lyrics[i].Text);
            R(v.Phrases, k); R(v.Phrases2, k); R(v.StarPower, k); R(v.RangeShifts, k);
            for (int i = 0; i < v.LyricShifts.Count; i++) v.LyricShifts[i] += k;
            for (int i = 0; i < v.Percussion.Count; i++) v.Percussion[i] = (v.Percussion[i].Tick + k, v.Percussion[i].Length);
            for (int i = 0; i < v.SoundOnlyPercussion.Count; i++) v.SoundOnlyPercussion[i] = (v.SoundOnlyPercussion[i].Tick + k, v.SoundOnlyPercussion[i].Length);
        }
        LastTick += k;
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
