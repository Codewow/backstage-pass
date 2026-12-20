using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using BackstagePass.Charts;
using BackstagePass.Library;
using V = BackstagePass.Charts.VisemeKind;

/// <summary>Lip-sync generator: grapheme unit cases plus library-wide structural checks.</summary>
public static class LipSyncChecks
{
    public static void Run(List<CustomSong> songs)
    {
        UnitCases();

        var sw = Stopwatch.StartNew();
        int vocalSongs = 0, generated = 0, empty = 0, fail = 0, nonMono = 0, badStart = 0, badEnd = 0, pastEnd = 0, uncoveredSongs = 0, fromHarm = 0;
        long keys = 0, rests = 0, notes = 0, uncovered = 0;
        var problems = new List<string>();
        foreach (var s in songs)
        {
            if (!s.HasVocals) continue;
            vocalSongs++;
            try
            {
                var m = SongLibrary.ReadChart(s);   // song.ini delay applied, as in the game
                m.BuildTempoMap();
                var part = m.LeadVocalPart;
                if (!ReferenceEquals(part, m.Vocals)) fromHarm++;
                var k = LipSyncGenerator.Generate(m, part);
                if (k.Count == 0) { empty++; continue; }
                generated++;
                keys += k.Count; rests += k.Count(x => x.Viseme == null);
                if (k[0].Us != 0 || k[0].Viseme != null) badStart++;
                if (k[^1].Viseme != null) badEnd++;
                for (int i = 1; i < k.Count; i++)
                    if (k[i].Us <= k[i - 1].Us) { nonMono++; problems.Add($"non-monotonic at {i} ({k[i - 1].Us} -> {k[i].Us}): {s.Name}"); break; }
                foreach (var x in k)
                {
                    if (x.Viseme is int v && (v < 0 || v > 15)) throw new Exception("viseme out of range");
                    if (x.Weight < 0 || x.Weight > 1) throw new Exception("weight out of range");
                }
                long lastNoteEnd = part.Notes.Count > 0 ? part.Notes.Max(n => m.TickToUs(n.End)) : m.TickToUs(part.Lyrics[^1].Tick) + 1_000_000;
                if (k[^1].Us > Math.Max(s.LengthMs * 1000, lastNoteEnd) + 1_000_000) { pastEnd++; problems.Add($"keys past song end ({k[^1].Us / 1000} ms > {s.LengthMs}): {s.Name}"); }

                // every sung note: the key in force at its midpoint is a mouth shape, not a rest
                long prevS = long.MinValue; int miss = 0;
                foreach (var n in part.Notes)
                {
                    long ns = m.TickToUs(n.Tick), ne = m.TickToUs(n.End);
                    if (ns <= prevS) continue;
                    prevS = ns;
                    if (ne - ns < 40_000) continue;   // very short notes may be merged into a neighbour
                    notes++;
                    long mid = (ns + ne) / 2;
                    int idx = LastAtOrBefore(k, mid);
                    if (idx < 0 || k[idx].Viseme == null) { miss++; uncovered++; }
                }
                if (miss > 0) { uncoveredSongs++; if (uncoveredSongs <= 5) problems.Add($"{miss} sung notes not covered: {s.Name}"); }
            }
            catch (Exception e) { fail++; problems.Add($"FAIL {s.Name}: {e.Message}"); }
        }
        Console.WriteLine($"\nLIPSYNC: vocal songs={vocalSongs}, generated={generated} (from HARM1={fromHarm}), empty={empty}, fail={fail} in {sw.ElapsedMilliseconds} ms");
        Console.WriteLine($"  keys={keys} rests={rests}, non-monotonic={nonMono}, bad first key={badStart}, not ending at rest={badEnd}, past song end={pastEnd}, sung notes checked={notes}, uncovered={uncovered} in {uncoveredSongs} songs");
        foreach (var p in problems.Take(15)) Console.WriteLine("  " + p);

        var sample = songs.FirstOrDefault(x => x.HasVocals && x.IsMidi);
        if (sample != null)
        {
            var m = MidiReader.Read(sample.ChartPath); m.BuildTempoMap();
            var k = LipSyncGenerator.Generate(m, m.Vocals);
            Console.WriteLine($"  sample {sample.Name}: " + string.Join(" | ", k.Skip(1).Take(14)));
        }
    }

    static int LastAtOrBefore(List<LipSyncKey> k, long t)
    {
        int lo = 0, hi = k.Count - 1, r = -1;
        while (lo <= hi) { int mid = (lo + hi) / 2; if (k[mid].Us <= t) { r = mid; lo = mid + 1; } else hi = mid - 1; }
        return r;
    }

    static void Expect(string word, params V[] want)
    {
        var got = LipSyncGenerator.Tokens(LipSyncGenerator.Clean(word));
        if (!got.SequenceEqual(want)) throw new Exception($"lip sync tokens for '{word}': got {string.Join(",", got)}, want {string.Join(",", want)}");
    }

    static void UnitCases()
    {
        Expect("the", V.Tth, V.Eh);
        Expect("love", V.Lntd, V.Ohh, V.Fff);
        Expect("night", V.Lntd, V.Ahh, V.Iee, V.Lntd);
        Expect("She#", V.Ssh, V.Eh);
        Expect("phone", V.Fff, V.Ohh, V.Lntd);
        Expect("Hel-", V.Eh, V.Lntd);   // h has no mouth shape of its own
        Expect("all", V.Aaa, V.Lntd);
        Expect("moon", V.Mbp, V.Uuu, V.Lntd);
        Expect("rock", V.Rrr, V.Ohh, V.Gk);
        Expect("sing", V.Sss, V.Iee, V.Gk);
        Expect("you", V.Iee, V.Uuu);
        Expect("+");
        if (LipSyncGenerator.Clean("$Don't_stop=") != "dont stop") throw new Exception("Clean: " + LipSyncGenerator.Clean("$Don't_stop="));
        var (on, nu, co) = LipSyncGenerator.Split(LipSyncGenerator.Tokens("strength"));
        if (on.Count != 3 || nu.Count != 1 || nu[0] != V.Eh || co.Count != 2) throw new Exception($"Split strength: {on.Count}/{nu.Count}/{co.Count}");
        var (_, hum, _) = LipSyncGenerator.Split(LipSyncGenerator.Tokens("mm"));
        if (hum.Count != 1 || hum[0] != V.Mbp) throw new Exception("Split mm");

        // timing on a tiny synthetic chart: 120 BPM, res 192 -> 1 tick = 2604 µs
        var m = new ChartModel { Resolution = 192 };
        m.Tempos.Add((0, 500_000)); m.TimeSigs.Add((0, 4, 2));
        var p = m.Vocals;
        p.Notes.Add(new VocalNote { Tick = 768, Length = 192, Pitch = 60, Lyric = "stop" });          // 2.0 s - 2.5 s
        p.Notes.Add(new VocalNote { Tick = 960, Length = 96, Pitch = 62, Lyric = "+", Flags = VocalNoteFlags.Slide });
        p.Notes.Add(new VocalNote { Tick = 1536, Length = 192, Pitch = 60, Lyric = "now#", Flags = VocalNoteFlags.Talkie });
        p.Phrases.Add((700, 1100)); p.Phrases.Add((1500, 1800));
        m.BuildTempoMap();
        var k = LipSyncGenerator.Generate(m, p);
        string Dump() => string.Join(" | ", k);
        if (k[0].Us != 0 || k[0].Viseme != null) throw new Exception("first key must be rest at 0: " + Dump());
        var vowel = k.First(x => x.Viseme == (int)V.Ohh);
        if (vowel.Us != 2_000_000) throw new Exception("vowel must start on the note: " + Dump());
        var onset = k.First(x => x.Viseme == (int)V.Sss);
        if (onset.Us >= 2_000_000 || onset.Us < 2_000_000 - 2 * LipSyncGenerator.OnsetUs) throw new Exception("onset must lead the note: " + Dump());
        if (k.Count(x => x.Viseme == (int)V.Ohh && x.Us < 3_000_000) != 1) throw new Exception("slide must keep the vowel: " + Dump());
        var restAfter = k.First(x => x.Viseme == null && x.Us > 2_000_000);
        if (restAfter.Us < 2_750_000 || restAfter.Us > 2_800_000) throw new Exception("rest must follow the phrase end: " + Dump());
        var talk = k.First(x => x.Us >= 4_000_000 && x.Viseme == (int)V.Ohh);
        if (talk.Weight >= 0.9f) throw new Exception("talkie must be lighter: " + Dump());
        if (k[^1].Viseme != null) throw new Exception("must end at rest: " + Dump());
        Console.WriteLine("LIPSYNC unit cases: ok  (" + Dump() + ")");
    }
}
