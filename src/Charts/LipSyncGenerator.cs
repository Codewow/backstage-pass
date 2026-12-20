using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace BackstagePass.Charts;

/// <summary>Mouth shapes, numbered like the game's viseme enum.</summary>
public enum VisemeKind
{
    Aaa = 0, Eh = 1, Ahh = 2, Ohh = 3, Uuu = 4, Iee = 5, Rrr = 6, Www = 7,
    Sss = 8, Fff = 9, Tth = 10, Mbp = 11, Ssh = 12, Schwa = 13, Gk = 14, Lntd = 15,
}

/// <summary>One lip-sync key: from <see cref="Us"/> on, the mouth moves towards <see cref="Viseme"/> (null = rest / closed).</summary>
public struct LipSyncKey
{
    public long Us;
    public int? Viseme;
    public float Weight;
    public string Word;
    public override string ToString() => $"{Us / 1000.0:F0}ms {(Viseme is int v ? ((VisemeKind)v).ToString() : "rest")} {Weight:F2} {Word}";
}

/// <summary>
/// Generates lip sync from a vocal part. The game holds one viseme at a time (the last key at or before
/// the song time, looked up ~150 ms ahead and smoothed), so keys are a step function: onset consonants
/// just before the note, the vowel from the note start through the sustain, coda consonants in the
/// note's tail, and a rest (null) in gaps and at phrase ends.
/// </summary>
public static class LipSyncGenerator
{
    public const long OnsetUs = 55_000;       // each onset consonant leads the note by this much
    public const long CodaUs = 50_000;        // each coda consonant lasts this long at the note's end
    public const long RestGapUs = 250_000;    // gaps longer than this close the mouth
    public const long MinStepUs = 8_000;      // keys closer than this to the previous key are merged
    public const float SungWeight = 1f, ConsonantWeight = 0.85f, TalkieScale = 0.6f;

    sealed class Syllable
    {
        public long S, E;           // µs
        public string Text = "";    // display lyric (markers stripped)
        public bool Talkie;
        public bool PhraseEnd;
    }

    /// <summary>
    /// Lip-sync keys for <paramref name="part"/> (the lead vocals, or HARM1 when there is no lead).
    /// The model's tempo map must be built. Returns an empty list when the part has nothing to sing.
    /// Keys are strictly increasing in time; the first key is a rest at 0.
    /// </summary>
    public static List<LipSyncKey> Generate(ChartModel m, VocalPart part)
    {
        var syl = Syllables(m, part);
        var keys = new List<LipSyncKey>();
        if (syl.Count == 0) return keys;
        keys.Add(new LipSyncKey { Us = 0, Viseme = null, Weight = 0 });

        for (int i = 0; i < syl.Count; i++)
        {
            var s = syl[i];
            long prevEnd = keys[^1].Us;
            var (onset, nucleus, coda) = Split(Tokens(s.Text));
            float scale = s.Talkie ? TalkieScale : 1f;
            string word = s.Text;

            // onset consonants lead the note, never earlier than the previous key
            long lead = Math.Min(OnsetUs * onset.Count, Math.Max(0, s.S - prevEnd - MinStepUs));
            for (int k = 0; k < onset.Count; k++)
            {
                long t = s.S - lead + lead * k / Math.Max(1, onset.Count);
                Add(keys, t, (int)onset[k], ConsonantWeight * scale, word);
            }

            // vowel(s) from the note start; extra vowels / inner consonants spread over the first part of the hold
            long dur = s.E - s.S;
            long codaLen = coda.Count == 0 ? 0 : Math.Min(CodaUs * coda.Count, dur * 2 / 5);
            long holdEnd = s.E - codaLen;
            for (int k = 0; k < nucleus.Count; k++)
            {
                long t = s.S + (holdEnd - s.S) * k / Math.Max(1, nucleus.Count) * 3 / 5;
                bool vowel = IsVowel(nucleus[k]);
                Add(keys, t, (int)nucleus[k], (vowel ? SungWeight : ConsonantWeight) * scale, word);
            }
            for (int k = 0; k < coda.Count; k++)
                Add(keys, holdEnd + codaLen * k / coda.Count, (int)coda[k], ConsonantWeight * scale, word);

            // rest in long gaps and at phrase ends
            long next = i + 1 < syl.Count ? syl[i + 1].S : long.MaxValue;
            if (s.PhraseEnd || next - s.E > RestGapUs)
                Add(keys, s.E, null, 0, null);
        }
        if (keys[^1].Viseme != null) Add(keys, keys[^1].Us + CodaUs, null, 0, null);
        return keys;
    }

    static void Add(List<LipSyncKey> keys, long t, int? viseme, float weight, string word)
    {
        var last = keys[^1];
        if (viseme == null && t < last.Us + MinStepUs) t = last.Us + MinStepUs;   // a rest never moves earlier
        if (t < last.Us + MinStepUs)
        {
            // too close: a vowel is never replaced by a consonant (the consonant is dropped instead);
            // otherwise the newer key replaces the previous one (unless that is the initial rest at 0)
            if (viseme is int nv && !IsVowel((VisemeKind)nv) && last.Viseme is int lv && IsVowel((VisemeKind)lv)) return;
            if (keys.Count > 1 && t >= keys[^2].Us + MinStepUs) { keys[^1] = new LipSyncKey { Us = last.Us, Viseme = viseme, Weight = weight, Word = word }; return; }
            t = last.Us + MinStepUs;
        }
        if (last.Viseme == viseme && Math.Abs(last.Weight - weight) < 0.01f && keys.Count > 1) return;   // no change
        keys.Add(new LipSyncKey { Us = t, Viseme = viseme, Weight = weight, Word = word });
    }

    // ---------------- syllables ----------------

    static List<Syllable> Syllables(ChartModel m, VocalPart part)
    {
        var res = new List<Syllable>();
        var notes = part.Notes;
        bool fromLyrics = false;
        if (notes.Count == 0)
        {
            notes = TalkiesFromLyrics(m, part);
            fromLyrics = true;
        }
        foreach (var n in notes)
        {
            long s = m.TickToUs(n.Tick), e = Math.Max(m.TickToUs(n.End), s + 30_000);
            if (res.Count > 0 && s <= res[^1].S) continue;             // two notes at once: keep the first
            if (res.Count > 0 && res[^1].E > s) res[^1].E = s;
            var text = Clean(n.Lyric);
            bool cont = n.IsSlide || (text.Length == 0 && res.Count > 0 && s - res[^1].E < 60_000 && !fromLyrics);
            if (cont && res.Count > 0 && res[^1].Talkie == n.IsTalkie) { res[^1].E = Math.Max(res[^1].E, e); continue; }
            res.Add(new Syllable { S = s, E = e, Text = text, Talkie = n.IsTalkie });
        }
        // phrase ends: the last syllable starting inside each phrase
        var phrases = part.Phrases.Select(p => (m.TickToUs(p.Start), m.TickToUs(p.End))).ToList();
        foreach (var (ps, pe) in phrases)
        {
            int last = -1;
            for (int i = 0; i < res.Count; i++) if (res[i].S >= ps && res[i].S < pe) last = i;
            if (last >= 0) res[last].PhraseEnd = true;
        }
        return res;
    }

    static List<VocalNote> TalkiesFromLyrics(ChartModel m, VocalPart part)
    {
        var res = new List<VocalNote>();
        long maxLen = Math.Max(1, m.Resolution), gap = Math.Max(1, m.Resolution / 16);
        var ly = part.Lyrics;
        for (int i = 0; i < ly.Count; i++)
        {
            var (t, text) = ly[i];
            if (VocalLyrics.Display(text).Trim().Length == 0) continue;
            long end = t + maxLen;
            if (i + 1 < ly.Count) end = Math.Min(end, ly[i + 1].Tick - gap);
            foreach (var (ps, pe) in part.Phrases) if (t >= ps && t < pe) end = Math.Min(end, pe);
            if (end <= t) end = t + gap;
            res.Add(new VocalNote { Tick = t, Length = end - t, Pitch = 60, Lyric = text, Flags = VocalNoteFlags.Talkie });
        }
        return res;
    }

    /// <summary>The lyric's letters, lower case: markers, joins, punctuation and digits removed.</summary>
    public static string Clean(string lyric)
    {
        var d = VocalLyrics.Display(lyric ?? "");
        var sb = new StringBuilder();
        foreach (var c0 in d.Normalize(NormalizationForm.FormD))
        {
            char ch = c0 switch { 'ł' or 'Ł' => 'l', 'ø' or 'Ø' => 'o', 'ß' => 's', 'æ' or 'Æ' => 'a', 'đ' or 'Đ' => 'd', _ => c0 };
            if (char.IsLetter(ch) && ch < 128) sb.Append(char.ToLowerInvariant(ch));
            else if (ch == ' ' && sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
        }
        return sb.ToString().Trim();
    }

    // ---------------- graphemes -> visemes ----------------

    static bool IsVowel(VisemeKind v) => v <= VisemeKind.Iee || v == VisemeKind.Schwa;

    /// <summary>Splits tokens into onset consonants, the nucleus (first vowel up to the last vowel) and coda consonants.</summary>
    public static (List<VisemeKind> Onset, List<VisemeKind> Nucleus, List<VisemeKind> Coda) Split(List<VisemeKind> tokens)
    {
        int first = tokens.FindIndex(IsVowel), last = tokens.FindLastIndex(IsVowel);
        if (first < 0)
        {
            // no vowel ("mm", "sh", "") : hum on the consonant, or an open schwa
            return (new(), tokens.Count > 0 ? new List<VisemeKind> { tokens[0] } : new List<VisemeKind> { VisemeKind.Schwa },
                    tokens.Skip(1).ToList());
        }
        return (tokens.Take(first).ToList(), tokens.Skip(first).Take(last - first + 1).ToList(), tokens.Skip(last + 1).ToList());
    }

    static readonly (string G, VisemeKind[] V)[] Graphemes = new (string, VisemeKind[])[]
    {
        ("tch", new[] { VisemeKind.Ssh }), ("igh", new[] { VisemeKind.Ahh, VisemeKind.Iee }),
        ("th", new[] { VisemeKind.Tth }), ("sh", new[] { VisemeKind.Ssh }), ("ch", new[] { VisemeKind.Ssh }),
        ("ph", new[] { VisemeKind.Fff }), ("wh", new[] { VisemeKind.Www }), ("ck", new[] { VisemeKind.Gk }),
        ("ng", new[] { VisemeKind.Gk }), ("qu", new[] { VisemeKind.Gk, VisemeKind.Www }), ("gh", Array.Empty<VisemeKind>()),
        ("ee", new[] { VisemeKind.Iee }), ("ea", new[] { VisemeKind.Iee }), ("ie", new[] { VisemeKind.Iee }), ("ey", new[] { VisemeKind.Eh }),
        ("oo", new[] { VisemeKind.Uuu }), ("ou", new[] { VisemeKind.Ahh, VisemeKind.Uuu }), ("ow", new[] { VisemeKind.Ohh, VisemeKind.Uuu }),
        ("ai", new[] { VisemeKind.Eh }), ("ay", new[] { VisemeKind.Eh }), ("ei", new[] { VisemeKind.Eh }),
        ("oa", new[] { VisemeKind.Ohh }), ("oe", new[] { VisemeKind.Ohh }), ("oi", new[] { VisemeKind.Ohh, VisemeKind.Iee }), ("oy", new[] { VisemeKind.Ohh, VisemeKind.Iee }),
        ("au", new[] { VisemeKind.Ahh }), ("aw", new[] { VisemeKind.Ahh }), ("ue", new[] { VisemeKind.Uuu }), ("ew", new[] { VisemeKind.Uuu }),
    };

    /// <summary>Viseme tokens for a cleaned lyric (one or more words). Repeated consonants collapse.</summary>
    public static List<VisemeKind> Tokens(string text)
    {
        var res = new List<VisemeKind>();
        foreach (var word in (text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var w = word.ToLowerInvariant();
            // "you" / "ou" at a word end reads as oo; "-ough" handled by "gh" silence
            int i = 0;
            while (i < w.Length)
            {
                if (w == "you" || w == "your" || w == "you're") { Push(res, VisemeKind.Iee); Push(res, VisemeKind.Uuu); if (w.Length > 3) Push(res, VisemeKind.Rrr); break; }
                bool matched = false;
                foreach (var (g, v) in Graphemes)
                {
                    if (string.CompareOrdinal(w, i, g, 0, g.Length) != 0) continue;
                    if (g == "gh" && i == 0) { Push(res, VisemeKind.Gk); i += 2; matched = true; break; }
                    foreach (var x in v) Push(res, x);
                    i += g.Length; matched = true; break;
                }
                if (matched) continue;
                char c = w[i];
                char next = i + 1 < w.Length ? w[i + 1] : '\0';
                switch (c)
                {
                    case 'a': Push(res, VisemeKind.Aaa); break;
                    case 'e':
                        // silent final e after a consonant ("love", "time"), but not in one-letter-vowel words ("the", "me")
                        if (i == w.Length - 1 && i > 0 && !"aeiouy".Contains(w[i - 1]) && w.Take(i).Any(ch => "aeiouy".Contains(ch))) break;
                        Push(res, VisemeKind.Eh); break;
                    case 'i': Push(res, VisemeKind.Iee); break;
                    case 'o': Push(res, VisemeKind.Ohh); break;
                    case 'u': Push(res, VisemeKind.Schwa); break;
                    case 'y': Push(res, VisemeKind.Iee); break;
                    case 'm': case 'b': case 'p': Push(res, VisemeKind.Mbp); break;
                    case 'f': case 'v': Push(res, VisemeKind.Fff); break;
                    case 's': case 'z': Push(res, VisemeKind.Sss); break;
                    case 'c': Push(res, next == 'e' || next == 'i' || next == 'y' ? VisemeKind.Sss : VisemeKind.Gk); break;
                    case 'x': Push(res, VisemeKind.Gk); Push(res, VisemeKind.Sss); break;
                    case 'j': Push(res, VisemeKind.Ssh); break;
                    case 'k': case 'q': case 'g': Push(res, VisemeKind.Gk); break;
                    case 'l': case 'n': case 't': case 'd': Push(res, VisemeKind.Lntd); break;
                    case 'r': Push(res, VisemeKind.Rrr); break;
                    case 'w': Push(res, VisemeKind.Www); break;
                    case 'h': break;   // breath: no shape of its own
                }
                i++;
            }
        }
        return res;
    }

    static void Push(List<VisemeKind> res, VisemeKind v)
    {
        if (res.Count > 0 && res[^1] == v && !IsVowel(v)) return;   // "ll", "tt", "ck"
        res.Add(v);
    }
}
