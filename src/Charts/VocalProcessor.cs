using System;
using System.Collections.Generic;
using System.Linq;

namespace BackstagePass.Charts;

/// <summary>
/// The game's vocal track format, as far as it matters to us (derived from the game code):
/// <list type="bullet">
/// <item>The note line is a spline of points { time, raw byte }. raw = pitch (low 7 bits) | 0x80 when the
///   point is "On". Every On point starts a segment that ends at the next point; its pitch glides from this
///   point's pitch to the next point's pitch. An Off point ends a note group (one syllable).</item>
/// <item>Pitch 0 = talkie (spoken), 1 = clappie (percussion), 36..84 = sung MIDI pitch.</item>
/// <item>A syllable of k notes (first note + k-1 '+' slide notes) is 2k-1 segments: each note is a flat
///   segment and each slide a gliding segment between them. The lyric display takes ceil(segments/2) = k
///   lyrics per group, so a group gets its syllable text plus k-1 empty lyrics (the game ignores empty
///   lyrics when it builds phrases). Clappies get no lyric.</item>
/// <item>Phrases must each contain at least one note and cover the notes in order: the game walks notes and
///   phrases together (a note starting at or after the current phrase end moves on to the next phrase).</item>
/// </list>
/// Tunables that could not be derived from code are constants here, in one place.
/// </summary>
public static class VocalFormat
{
    public const byte TalkiePitch = 0, ClappiePitch = 1, MinPitch = 36, MaxPitch = 84;
    public const byte OnBit = 0x80;
    public const int PhraseVocal = 0, PhrasePowered = 1, PhrasePercussion = 2;

    public static byte Raw(byte pitch, bool on) => (byte)((pitch & 0x7F) | (on ? OnBit : 0));
    public static byte PitchOf(byte raw) => (byte)(raw & 0x7F);
    public static bool IsOn(byte raw) => (raw & OnBit) != 0;

    // ---- tunables (needs in-game verification) ----
    /// <summary>Share of a '+' note spent gliding from the previous pitch (the rest is held at its own pitch).</summary>
    public const double SlideGlideFraction = 0.75;
    /// <summary>Smallest segment we write (no zero-length segments: the game interpolates pitch by dividing by the length).</summary>
    public const long MinSegmentUs = 1_000;
    /// <summary>Shortest sung / talkie note.</summary>
    public const long MinNoteUs = 30_000;
    /// <summary>Percussion (clappie) note length range.</summary>
    public const long MinClapUs = 40_000, MaxClapUs = 200_000;
    /// <summary>A '+' note further than this from the previous note starts a new syllable instead.</summary>
    public const long MaxSlideGapUs = 1_000_000;
    /// <summary>Notes outside every phrase marker are grouped into new phrases, split at gaps this long.</summary>
    public const long OrphanPhraseGapUs = 1_500_000;
    /// <summary>Gaps between phrases at least this long become star-power activation windows.</summary>
    public const long PowerWindowMinGapUs = 1_500_000;
    /// <summary>.chart lyrics (no pitches) become talkie notes at most this many beats long.</summary>
    public const double ChartTalkieMaxBeats = 1.0;
}

public struct OutSplinePoint
{
    public long Us;
    public byte Raw;
    public byte Pitch => VocalFormat.PitchOf(Raw);
    public bool On => VocalFormat.IsOn(Raw);
}

/// <summary>Game-ready (game-type-free) lead vocals.</summary>
public class OutVocals
{
    public readonly List<OutSplinePoint> Spline = new();
    public readonly List<(long Us, string Text)> Lyrics = new();
    public readonly List<(long StartUs, long EndUs, int Type)> Phrases = new();
    public readonly List<(long StartUs, long EndUs)> StarPower = new(), RangeShifts = new(), PowerWindows = new();
    public readonly List<long> LyricShifts = new(), PlayablePercussion = new(), SoundOnlyPercussion = new();
    // stats
    public int Notes, Syllables, Talkies, Slides, Claps, DroppedNotes, DroppedClaps, OrphanPhrases;
    public bool FromLyricsOnly;
    public long EndUs;
    public bool Any => Spline.Count > 0;
}

public static class VocalProcessor
{
    sealed class Note { public long S, E; public byte Pitch; public string Lyric; public VocalNoteFlags Flags; }
    sealed class Group { public readonly List<Note> Notes = new(); public bool Clap; public long S => Notes[0].S; public long E => Notes[^1].E; }

    public static OutVocals Build(ChartModel m, VocalPart part, bool lyricsAsTalkies)
    {
        var o = new OutVocals();
        var src = part.Notes;
        if (src.Count == 0 && part.Percussion.Count == 0)
        {
            if (!lyricsAsTalkies || part.Lyrics.Count == 0) return o;
            src = TalkiesFromLyrics(m, part);
            o.FromLyricsOnly = true;
        }

        // ---- notes in µs, overlaps removed ----
        var notes = new List<Note>();
        foreach (var n in src)
        {
            long s = m.TickToUs(n.Tick), e = Math.Max(m.TickToUs(n.End), s + VocalFormat.MinNoteUs);
            bool talkie = n.IsTalkie;
            byte pitch = talkie ? VocalFormat.TalkiePitch : (byte)Math.Clamp(n.Pitch, VocalFormat.MinPitch, VocalFormat.MaxPitch);
            if (notes.Count > 0 && s <= notes[^1].S) { o.DroppedNotes++; continue; }   // two notes at once
            if (notes.Count > 0 && notes[^1].E > s) notes[^1].E = s;
            notes.Add(new Note { S = s, E = e, Pitch = pitch, Lyric = n.Lyric ?? "", Flags = n.Flags });
        }
        // a note cut to almost nothing by the next one is dropped
        for (int i = notes.Count - 1; i >= 0; i--)
            if (notes[i].E - notes[i].S < 4 * VocalFormat.MinSegmentUs) { notes.RemoveAt(i); o.DroppedNotes++; }

        // ---- syllables: a '+' note continues the previous pitched note's syllable ----
        var groups = new List<Group>();
        foreach (var n in notes)
        {
            bool talkie = n.Pitch == VocalFormat.TalkiePitch;
            var last = groups.Count > 0 ? groups[^1] : null;
            bool slide = (n.Flags & VocalNoteFlags.Slide) != 0 && !talkie && last != null && !last.Clap
                         && last.Notes[^1].Pitch != VocalFormat.TalkiePitch && n.S - last.E <= VocalFormat.MaxSlideGapUs;
            if (slide) { last.Notes.Add(n); o.Slides++; }
            else { var g = new Group(); g.Notes.Add(n); groups.Add(g); }
            o.Notes++;
            if (talkie) o.Talkies++;
        }

        // ---- percussion (note 96) as clappies, where it doesn't collide with singing ----
        foreach (var (tick, len) in part.Percussion)
        {
            long s = m.TickToUs(tick);
            o.PlayablePercussion.Add(s);
            long e = s + Math.Clamp(m.TickToUs(tick + len) - s, VocalFormat.MinClapUs, VocalFormat.MaxClapUs);
            int at = groups.FindIndex(g => g.E > s);              // first group ending after s
            if (at >= 0 && groups[at].S < e)
            {
                if (groups[at].S <= s) { o.DroppedClaps++; continue; }
                e = groups[at].S;                                 // shorten to fit before the next note
                if (e - s < 4 * VocalFormat.MinSegmentUs) { o.DroppedClaps++; continue; }
            }
            var cg = new Group { Clap = true };
            cg.Notes.Add(new Note { S = s, E = e, Pitch = VocalFormat.ClappiePitch, Lyric = "" });
            groups.Insert(at < 0 ? groups.Count : at, cg);
            o.Claps++;
        }
        foreach (var (tick, _) in part.SoundOnlyPercussion) o.SoundOnlyPercussion.Add(m.TickToUs(tick));
        if (groups.Count == 0) return o;

        // ---- spline + lyrics ----
        foreach (var g in groups)
        {
            o.Syllables += g.Clap ? 0 : 1;
            var ns = g.Notes;
            if (!g.Clap)
            {
                var text = VocalLyrics.Display(ns[0].Lyric);
                o.Lyrics.Add((ns[0].S, text.Length > 0 ? text : " "));   // never empty: the game skips empty lyrics
            }
            Add(o, ns[0].S, ns[0].Pitch, true);
            for (int i = 0; i < ns.Count; i++)
            {
                var n = ns[i];
                if (i > 0)
                {
                    // glide from the previous note's end into this note, then hold this pitch
                    long from = ns[i - 1].E;
                    long glideEnd = n.S + (long)((n.E - n.S) * VocalFormat.SlideGlideFraction);
                    glideEnd = Math.Clamp(glideEnd, from + VocalFormat.MinSegmentUs, n.E - VocalFormat.MinSegmentUs);
                    Add(o, glideEnd, n.Pitch, true);
                    o.Lyrics.Add((n.S, ""));                              // slide: one (empty) lyric per extra note
                }
                Add(o, n.E, n.Pitch, i < ns.Count - 1);
            }
        }
        o.EndUs = groups[^1].E;

        // ---- phrases ----
        BuildPhrases(m, part, groups, o);
        o.StarPower.AddRange(ToUs(m, part.StarPower));
        o.RangeShifts.AddRange(ToUs(m, part.RangeShifts));
        foreach (var t in part.LyricShifts) o.LyricShifts.Add(m.TickToUs(t));
        for (int i = 1; i < o.Phrases.Count; i++)
        {
            long a = o.Phrases[i - 1].EndUs, b = o.Phrases[i].StartUs;
            if (b - a >= VocalFormat.PowerWindowMinGapUs) o.PowerWindows.Add((a, b));
        }
        return o;
    }

    static void Add(OutVocals o, long us, byte pitch, bool on) => o.Spline.Add(new OutSplinePoint { Us = us, Raw = VocalFormat.Raw(pitch, on) });

    static List<(long, long)> ToUs(ChartModel m, List<(long Start, long End)> r) =>
        r.Where(x => x.End > x.Start).Select(x => (m.TickToUs(x.Start), m.TickToUs(x.End))).OrderBy(x => x.Item1).ToList();

    /// <summary>
    /// Phrase markers -> game phrases. Every phrase keeps at least one syllable and covers its syllables;
    /// notes outside every marker get phrases of their own; phrases never overlap and a phrase ends strictly
    /// before the next one's first note (the game assigns a lyric at exactly a phrase's end to that phrase).
    /// </summary>
    static void BuildPhrases(ChartModel m, VocalPart part, List<Group> groups, OutVocals o)
    {
        var marks = ToUs(m, part.Phrases.Count > 0 ? part.Phrases : part.Phrases2);
        var owner = new int[groups.Count];
        for (int gi = 0; gi < groups.Count; gi++)
        {
            long s = groups[gi].S;
            owner[gi] = marks.FindIndex(p => s >= p.Item1 && s < p.Item2);
        }
        // (startUs, endUs, firstGroup, lastGroup)
        var list = new List<(long S, long E, int First, int Last)>();
        for (int gi = 0; gi < groups.Count; gi++)
        {
            if (owner[gi] >= 0)
            {
                if (list.Count > 0 && gi > 0 && owner[gi - 1] == owner[gi]) { var l = list[^1]; list[^1] = (l.S, l.E, l.First, gi); }
                else list.Add((marks[owner[gi]].Item1, marks[owner[gi]].Item2, gi, gi));
            }
            else
            {
                if (list.Count > 0 && gi > 0 && owner[gi - 1] < 0 && groups[gi].S - groups[gi - 1].E < VocalFormat.OrphanPhraseGapUs)
                { var l = list[^1]; list[^1] = (l.S, groups[gi].E, l.First, gi); }
                else { list.Add((groups[gi].S, groups[gi].E, gi, gi)); o.OrphanPhrases++; }
            }
        }
        for (int i = 0; i < list.Count; i++)
        {
            var p = list[i];
            long s = Math.Min(p.S, groups[p.First].S), e = Math.Max(p.E, groups[p.Last].E);
            if (i > 0) s = Math.Max(s, o.Phrases[^1].EndUs + 1);
            if (i + 1 < list.Count) e = Math.Min(e, groups[list[i + 1].First].S - 1);
            bool allClaps = true, powered = false;
            for (int g = p.First; g <= p.Last; g++) allClaps &= groups[g].Clap;
            foreach (var (a, b) in ToUs(m, part.StarPower)) if (a < e && b > s) powered = true;
            int type = allClaps ? VocalFormat.PhrasePercussion : powered ? VocalFormat.PhrasePowered : VocalFormat.PhraseVocal;
            o.Phrases.Add((s, e, type));
        }
    }

    /// <summary>
    /// .chart files carry lyrics but no pitches: each lyric becomes a talkie running until the next lyric,
    /// the end of its phrase or <see cref="VocalFormat.ChartTalkieMaxBeats"/>, whichever comes first.
    /// A lone "+" lyric has nothing to say and is skipped.
    /// </summary>
    static List<VocalNote> TalkiesFromLyrics(ChartModel m, VocalPart part)
    {
        var res = new List<VocalNote>();
        long maxLen = Math.Max(1, (long)(m.Resolution * VocalFormat.ChartTalkieMaxBeats));
        long gap = Math.Max(1, m.Resolution / 16);
        var ly = part.Lyrics;
        for (int i = 0; i < ly.Count; i++)
        {
            var (t, text) = ly[i];
            if (VocalLyrics.Display(text).Trim().Length == 0) continue;
            long end = t + maxLen;
            if (i + 1 < ly.Count) end = Math.Min(end, ly[i + 1].Tick - gap);
            foreach (var (ps, pe) in part.Phrases) if (t >= ps && t < pe) end = Math.Min(end, pe);
            if (end <= t) end = t + Math.Max(1, gap);
            var flags = (VocalLyrics.Parse(text) & ~VocalNoteFlags.Slide) | VocalNoteFlags.Talkie;
            res.Add(new VocalNote { Tick = t, Length = end - t, Pitch = 60, Lyric = text, Flags = flags });
        }
        return res;
    }
}
