using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using BackstagePass.Charts;
using BackstagePass.Library;

var root = args.Length > 0 ? args[0] : (Environment.GetEnvironmentVariable("SONGS_DIR") ?? throw new ArgumentException("Pass the songs folder as the first argument or set SONGS_DIR"));
var sw = Stopwatch.StartNew();
var songs = SongLibrary.Scan(root, Console.WriteLine);
Console.WriteLine($"Scanned {songs.Count} songs in {sw.ElapsedMilliseconds} ms");
Console.WriteLine($"  midi={songs.Count(s => s.IsMidi)} chart={songs.Count(s => !s.IsMidi)} guitar={songs.Count(s => s.HasGuitar)} bass={songs.Count(s => s.HasBass)} drums={songs.Count(s => s.HasDrums)}");
Console.WriteLine($"  duplicate ids: {songs.Count - songs.Select(s => s.Id).Distinct().Count()}");
var stemCounts = songs.SelectMany(s => s.Stems.Keys).GroupBy(k => k).Select(g => $"{g.Key}={g.Count()}");
Console.WriteLine("  stems: " + string.Join(" ", stemCounts));
Console.WriteLine($"  multi-file stems: {songs.Count(s => s.Stems.Values.Any(l => l.Count > 1))}");

sw.Restart();
var manifest = ManifestBuilder.Build(songs, new HashSet<string> { "Rock", "Pop", "Metal" });
Console.WriteLine($"Manifest {manifest.Length} bytes in {sw.ElapsedMilliseconds} ms");

int ok = 0, fail = 0, empty = 0; long totalNotes = 0;
long p4Notes = 0, p4ChordSizeKept = 0, p4Pairs = 0, p4ContourKept = 0, p4SameKept = 0, p4Same = 0;
long padSongs = 0, padNotes = 0, padSrcNotes = 0, padOpensDropped = 0, padSus = 0; int padNoSource = 0;
var problems = new List<string>();
sw.Restart();
foreach (var s in songs)
{
    try
    {
        var m = s.IsMidi ? MidiReader.Read(s.ChartPath) : ChartFileReader.Read(s.ChartPath);
        var pc = ChartProcessor.Process(m, new ChartOptions { ProDrums = s.IniBool("pro_drums"), EighthNoteHopo = s.IniBool("eighthnote_hopo") == true, HopoThresholdTicks = s.IniLong("hopo_frequency", -1), SustainCutoffTicks = s.IniLong("sustain_cutoff_threshold", -1) });
        int n = pc.Guitar.Diffs[3].Notes.Count + pc.Bass.Diffs[3].Notes.Count + pc.Drums.Diffs[3].Count;
        totalNotes += n;
        if (n == 0) { empty++; problems.Add($"EMPTY expert: {s.Folder}"); }
        // sanity: monotonic time, sustain links
        // gamepad chart (derived from guitar, falling back to bass)
        if (pc.Pad5.Any) padSongs++; else padNoSource++;
        var padSrc = pc.Guitar.Any ? pc.Guitar : pc.Bass;
        padSrcNotes += padSrc.Diffs[3].Notes.Count; padNotes += pc.Pad5.Diffs[3].Notes.Count;
        padOpensDropped += padSrc.Diffs[3].Notes.Count(x => x.Mask == 1);
        for (int dd = 0; dd < 4; dd++)
        {
            var d5 = pc.Pad5.Diffs[dd]; var d4 = pc.Pad4.Diffs[dd];
            if (d4.Notes.Count != d5.Notes.Count) throw new Exception("4-lane note count differs");
            int exp4 = 0;
            for (int k = 0; k < d4.Notes.Count; k++)
            {
                var a = d4.Notes[k]; var b = d5.Notes[k];
                if (a.Mask == 0 || a.Mask > 15) throw new Exception("bad 4-lane mask");
                if (a.Tick != b.Tick) throw new Exception("4-lane tick differs");
                if (a.SustainIndex != exp4) throw new Exception("4-lane sustain index");
                exp4 += a.SustainCount;
                if (dd == 3)
                {
                    p4Notes++;
                    if (a.Count == b.Count || (b.Mask == 31 && a.Count == 4)) p4ChordSizeKept++;
                    if (k > 0 && a.Count == 1 && b.Count == 1 && d5.Notes[k - 1].Count == 1)
                    {
                        int f0 = System.Numerics.BitOperations.Log2(d5.Notes[k - 1].Mask), f1 = System.Numerics.BitOperations.Log2(b.Mask);
                        int l0 = System.Numerics.BitOperations.Log2(d4.Notes[k - 1].Mask), l1 = System.Numerics.BitOperations.Log2(a.Mask);
                        if (f0 == f1) { p4Same++; if (l0 == l1) p4SameKept++; }
                        else { p4Pairs++; if (Math.Sign(f1 - f0) == Math.Sign(l1 - l0)) p4ContourKept++; }
                    }
                }
            }
            if (exp4 != d4.Sustains.Count) throw new Exception("4-lane sustain count");
        }
        foreach (var d in pc.Pad5.Diffs)
        {
            padSus += d.Sustains.Count;
            int expect = 0;
            foreach (var nt in d.Notes)
            {
                if (nt.Mask == 0 || nt.Mask > 31) throw new Exception("bad pad mask");
                if (nt.SustainIndex != expect) throw new Exception("pad sustain index not contiguous");
                expect += nt.SustainCount;
            }
            if (expect != d.Sustains.Count) throw new Exception("pad sustain count mismatch");
            foreach (var su in d.Sustains) if (su.Mask == 0 || su.Mask > 31) throw new Exception("bad pad sustain mask");
        }
        foreach (var g in new[] { pc.Guitar, pc.Bass })
            foreach (var d in g.Diffs)
            {
                for (int i = 1; i < d.Notes.Count; i++) if (d.Notes[i].Us < d.Notes[i - 1].Us) throw new Exception("non-monotonic guitar");
                foreach (var nt in d.Notes) if (nt.SustainIndex + nt.SustainCount > d.Sustains.Count) throw new Exception("bad sustain link");
            }
        if (pc.NoteEndUs / 1000 > s.LengthMs + 30000) problems.Add($"notes past audio end ({pc.NoteEndUs / 1000} > {s.LengthMs}): {s.Folder}");
        ok++;
    }
    catch (Exception e) { fail++; problems.Add($"FAIL {s.Folder}: {e.Message}"); }
}
Console.WriteLine($"Charts: ok={ok} fail={fail} emptyExpert={empty} notes={totalNotes} in {sw.ElapsedMilliseconds} ms");
Console.WriteLine($"PAD4: expert notes={p4Notes}, chord size kept={100.0 * p4ChordSizeKept / Math.Max(1, p4Notes):F2}%, direction kept on fret changes={100.0 * p4ContourKept / Math.Max(1, p4Pairs):F2}% of {p4Pairs}, repeats kept={100.0 * p4SameKept / Math.Max(1, p4Same):F2}% of {p4Same}");
Console.WriteLine($"PAD: songs with 5-lane pad={padSongs}, no guitar/bass={padNoSource}, expert pad notes={padNotes} of {padSrcNotes} source notes, open notes dropped={padOpensDropped}, pad sustains={padSus}");
foreach (var p in problems.Take(25)) Console.WriteLine("  " + p);

// Detailed look at one MIDI song for eyeballing.
var one = songs.FirstOrDefault(x => x.Folder.Contains("Hold On Loosely"));
if (one != null)
{
    var m = MidiReader.Read(one.ChartPath);
    var pc = ChartProcessor.Process(m, new ChartOptions());
    Console.WriteLine($"\n{one.Name}: res={m.Resolution} tempos={m.Tempos.Count} ts={m.TimeSigs.Count} sections={m.Sections.Count} beats={pc.Beats.Count}");
    Console.WriteLine("stems: " + string.Join(", ", one.Stems.Select(kv => kv.Key + ":" + string.Join("+", kv.Value.Select(System.IO.Path.GetFileName)))));
    var ex = pc.Guitar.Diffs[3];
    Console.WriteLine($"guitar expert notes={ex.Notes.Count} sustains={ex.Sustains.Count} hopo={ex.Notes.Count(n => n.Style == 1)} tap={ex.Notes.Count(n => n.Style == 2)} sp={pc.Guitar.StarPower.Count}");
    foreach (var n in ex.Notes.Take(12)) Console.WriteLine($"  t={n.Tick} us={n.Us} mask={n.Mask:X2} cnt={n.Count} style={n.Style} sus={n.SustainIndex}/{n.SustainCount}");
    var dr = pc.Drums.Diffs[3];
    Console.WriteLine($"drums expert notes={dr.Count} cymbalHits={dr.Count(d => (d.Lanes & 0xE0) != 0)} fills={pc.Drums.Activations.Count}");
    foreach (var d in dr.Take(8)) Console.WriteLine($"  t={d.Tick} us={d.Us} lanes={d.Lanes:X2} flags={d.Flags}");
}

// ---- venue mapping survey ----
{
    var lib2 = SongLibrary.Scan(root, _ => { });
    var srcCount = new Dictionary<string, int>();
    var unknown = new Dictionary<string, int>();
    var cues = new Dictionary<string, int>();
    int withVenue = 0, vfail = 0;
    long totalCuts = 0; int noCuts = 0, closeCuts = 0;
    foreach (var s in lib2)
    {
        try
        {
            var m = s.IsMidi ? MidiReader.Read(s.ChartPath) : ChartFileReader.Read(s.ChartPath);
            m.BuildTempoMap();
            if (m.VenueText.Count > 0) withVenue++;
            foreach (var (_, t) in m.VenueText)
            {
                var l = t.ToLowerInvariant();
                if (!l.StartsWith("lighting")) continue;
                int a = l.IndexOf('('), b = l.LastIndexOf(')');
                var key = a >= 0 && b > a ? l.Substring(a + 1, b - a - 1).Trim() : "";
                if (VenueMapper.MapLighting(key, "neutral") == null) unknown[key] = unknown.GetValueOrDefault(key) + 1;
            }
            var show = VenueMapper.Build(m, s);
            srcCount[show.Source] = srcCount.GetValueOrDefault(show.Source) + 1;
            foreach (var (_, c) in show.Lighting) cues[c[0]] = cues.GetValueOrDefault(c[0]) + 1;
            totalCuts += show.CameraCuts.Count; if (show.CameraCuts.Count == 0) noCuts++;
            for (int k = 1; k < show.CameraCuts.Count; k++) if (show.CameraCuts[k].Us - show.CameraCuts[k - 1].Us < 1_000_000 && show.Source != "chart venue + sections") closeCuts++;
        }
        catch (Exception e) { if (vfail++ < 5) Console.WriteLine($"venue fail {s.Name}: {e.Message}"); }
    }
    Console.WriteLine($"\nVENUE: songs={lib2.Count} withVenueText={withVenue} fail={vfail}");
    Console.WriteLine($"  camera cuts: total={totalCuts}, songs without cuts={noCuts}, generated cuts closer than 1 s={closeCuts}");
    foreach (var kv in srcCount) Console.WriteLine($"  source {kv.Key}: {kv.Value}");
    Console.WriteLine("  palettes used: " + string.Join(", ", cues.OrderByDescending(k => k.Value).Select(k => $"{k.Key}={k.Value}")));
    Console.WriteLine("  unmapped lighting keys: " + string.Join(", ", unknown.OrderByDescending(k => k.Value).Select(k => $"'{k.Key}'={k.Value}")));
}

// ---- keys as a source for the 5-fret slots ----
{
    var lib3 = SongLibrary.Scan(root, _ => { });
    int keysSongs = 0, keysOnLead = 0, keysOnPad = 0, bad = 0; var routeSamples = new List<string>();
    PartChoice.LeadSetting = PartSource.Keys; PartChoice.BassSetting = PartSource.Keys; PartChoice.PadSetting = PartSource.Keys;
    foreach (var s in lib3)
    {
        if (!s.HasKeys) continue;
        keysSongs++;
        var slots = PartChoice.For(s);
        var m = s.IsMidi ? MidiReader.Read(s.ChartPath) : ChartFileReader.Read(s.ChartPath);
        var pc = ChartProcessor.Process(m, new ChartOptions { Lead = slots.Lead, BassSlot = slots.Bass, Pad = slots.Pad });
        int keysExpert = m.Keys.Frets[3].Select(f => f.Tick).Distinct().Count();
        if (slots.Lead == PartSource.Keys && pc.Guitar.Diffs[3].Notes.Count == keysExpert && keysExpert > 0) keysOnLead++;
        else if (keysExpert > 0) { bad++; Console.WriteLine($"  KEYS MISMATCH {s.Name}: lead={slots.Lead} chart={pc.Guitar.Diffs[3].Notes.Count} keys={keysExpert}"); }
        if (slots.Bass == PartSource.Keys) { bad++; Console.WriteLine($"  KEYS ON BOTH SLOTS {s.Name}"); }
        if (pc.Pad5.Diffs[3].Notes.Count > 0) keysOnPad++;
        var r = PartChoice.RouteStems(s, slots);
        if (routeSamples.Count < 3) routeSamples.Add($"{s.Name}: " + string.Join(", ", r.Select(kv => $"{kv.Key}<-{string.Join("+", kv.Value.Select(System.IO.Path.GetFileNameWithoutExtension))}")));
        // every original stem file must still be routed somewhere exactly once
        var before = s.Stems.Values.SelectMany(x => x).OrderBy(x => x).ToList();
        var after = r.Values.SelectMany(x => x).OrderBy(x => x).ToList();
        if (!before.SequenceEqual(after)) { bad++; Console.WriteLine($"  ROUTE LOST/DUPED STEMS {s.Name}"); }
    }
    PartChoice.LeadSetting = PartSource.Guitar; PartChoice.BassSetting = PartSource.Bass; PartChoice.PadSetting = PartSource.Guitar;
    Console.WriteLine($"\nKEYS: songs with keys={keysSongs}, lead slot plays keys={keysOnLead}, pad has notes={keysOnPad}, problems={bad}");
    foreach (var x in routeSamples) Console.WriteLine("  route " + x);
    // default settings route nothing
    int moved = lib3.Count(s => !ReferenceEquals(PartChoice.RouteStems(s, PartChoice.For(s)), s.Stems));
    Console.WriteLine($"  default settings: songs with re-routed audio={moved} (keys filling a missing guitar/bass part)");
}

// ---- lead vocals ----
{
    var lib4 = SongLibrary.Scan(root, _ => { });
    int withVocals = 0, converted = 0, fromLyrics = 0, vfail = 0, structural = 0, noOutput = 0, midiVocals = 0;
    long notes = 0, syl = 0, talk = 0, slides = 0, claps = 0, phrases = 0, lyrics = 0, orphans = 0, droppedN = 0, droppedC = 0, windows = 0, powered = 0, percPhrases = 0;
    var vproblems = new List<string>();
    CustomSong sample = null; OutVocals sampleOut = null; ChartModel sampleModel = null; int sampleScore = -1;
    sw.Restart();
    foreach (var s in lib4)
    {
        if (!s.HasVocals) continue;
        withVocals++;
        if (s.IsMidi) midiVocals++;
        try
        {
            var m = s.IsMidi ? MidiReader.Read(s.ChartPath) : ChartFileReader.Read(s.ChartPath);
            var pc = ChartProcessor.Process(m, new ChartOptions());
            var v = pc.Vocals;
            if (!v.Any) { noOutput++; if (noOutput <= 5) vproblems.Add($"no vocals produced: {s.Folder}"); continue; }
            converted++;
            if (v.FromLyricsOnly) fromLyrics++;
            notes += v.Notes; syl += v.Syllables; talk += v.Talkies; slides += v.Slides; claps += v.Claps;
            phrases += v.Phrases.Count; lyrics += v.Lyrics.Count; orphans += v.OrphanPhrases; droppedN += v.DroppedNotes; droppedC += v.DroppedClaps;
            windows += v.PowerWindows.Count; powered += v.Phrases.Count(p => p.Type == 1); percPhrases += v.Phrases.Count(p => p.Type == 2);
            var err = CheckVocals(v);
            if (err != null) { structural++; if (structural <= 15) vproblems.Add($"STRUCT {s.Name}: {err}"); }
            int score = (v.Slides > 0 ? 2 : 0) + (v.Claps > 0 ? 1 : 0) + (v.Talkies > 0 ? 1 : 0);
            if (!v.FromLyricsOnly && score > sampleScore) { sample = s; sampleOut = v; sampleModel = m; sampleScore = score; }
        }
        catch (Exception e) { vfail++; vproblems.Add($"FAIL {s.Folder}: {e.Message}"); }
    }
    Console.WriteLine($"\nVOCALS: songs with vocals={withVocals} (midi={midiVocals}, chart={withVocals - midiVocals}), converted={converted} (talkies from .chart lyrics={fromLyrics}), nothing produced={noOutput}, fail={vfail}, structural errors={structural} in {sw.ElapsedMilliseconds} ms");
    Console.WriteLine($"  notes={notes} syllables={syl} talkies={talk} slides={slides} percussion={claps} phrases={phrases} (star power={powered}, percussion={percPhrases}, made for notes outside markers={orphans}) lyrics={lyrics} power windows={windows}; dropped notes={droppedN} claps={droppedC}");
    foreach (var p in vproblems.Take(25)) Console.WriteLine("  " + p);

    if (sampleOut != null)
    {
        Console.WriteLine($"  sample: {sample.Name} - {sample.Artist}");
        PrintPhrases(sampleOut, 3, sampleOut.Phrases.FindIndex(p => p.Type != 2 && PhraseHasSlide(sampleOut, p)));
    }
    var chartSong = lib4.FirstOrDefault(x => x.HasVocals && !x.IsMidi);
    if (chartSong != null)
    {
        var pc = ChartProcessor.Process(ChartFileReader.Read(chartSong.ChartPath), new ChartOptions());
        Console.WriteLine($"  .chart sample: {chartSong.Name} - {chartSong.Artist}");
        PrintPhrases(pc.Vocals, 1, 0);
    }
}

static string NoteName(byte p) => p == VocalFormat.TalkiePitch ? "talk" : p == VocalFormat.ClappiePitch ? "clap"
    : new[] { "C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B" }[p % 12] + (p / 12 - 1);

static bool PhraseHasSlide(OutVocals v, (long StartUs, long EndUs, int Type) p)
{
    int on = 0;
    foreach (var pt in v.Spline)
    {
        if (pt.Us < p.StartUs || pt.Us > p.EndUs) continue;
        if (pt.On) on++; else { if (on > 1) return true; on = 0; }
    }
    return false;
}

static void PrintPhrases(OutVocals v, int count, int from)
{
    from = Math.Max(0, from);
    for (int pi = from; pi < Math.Min(v.Phrases.Count, from + count); pi++)
    {
        var ph = v.Phrases[pi];
        var sb = new System.Text.StringBuilder();
        int li = v.Lyrics.FindIndex(l => l.Us >= ph.StartUs);
        var pitches = new List<string>();
        for (int i = 0; i < v.Spline.Count; i++)
        {
            var pt = v.Spline[i];
            if (pt.Us < ph.StartUs || pt.Us > ph.EndUs) continue;
            if (i > 0 && !v.Spline[i - 1].On || i == 0) pitches.Clear();
            if (pt.On && (pitches.Count == 0 || pitches[^1] != NoteName(pt.Pitch))) pitches.Add(NoteName(pt.Pitch));
            if (!pt.On)
            {
                string text = "";
                while (li >= 0 && li < v.Lyrics.Count && v.Lyrics[li].Us < pt.Us) { text += v.Lyrics[li].Text; li++; }
                if (pitches.Count == 1 && pitches[0] == "clap") { sb.Append("[clap] "); continue; }
                sb.Append($"{text.Trim()}({string.Join(">", pitches)}) ");
            }
        }
        Console.WriteLine($"    phrase {pi} {ph.StartUs / 1e6:F2}-{ph.EndUs / 1e6:F2}s type={ph.Type}: {sb}");
    }
}

// Replays how the game reads a lead vocal track (engine phrase assembly + lyric display grouping).
static string CheckVocals(OutVocals v)
{
    var sp = v.Spline;
    if (!sp[0].On) return "spline starts with Off";
    if (sp[^1].On) return "spline ends with On";
    for (int i = 1; i < sp.Count; i++)
    {
        if (sp[i].Us < sp[i - 1].Us) return $"spline time goes back at {i}";
        if (sp[i - 1].On && sp[i].Us <= sp[i - 1].Us) return $"zero-length segment at {i}";
        if (!sp[i - 1].On && !sp[i].On) return $"Off followed by Off at {i}";
        if (sp[i - 1].On && sp[i - 1].Pitch != sp[i].Pitch && (sp[i - 1].Pitch < 2 || sp[i].Pitch < 2)) return $"talkie/clap mixed with pitch at {i}";
    }
    for (int i = 1; i < v.Lyrics.Count; i++) if (v.Lyrics[i].Us < v.Lyrics[i - 1].Us) return "lyrics not sorted";
    var ph = v.Phrases;
    for (int i = 0; i < ph.Count; i++)
    {
        if (ph[i].EndUs <= ph[i].StartUs) return $"empty phrase {i}";
        if (i > 0 && ph[i].StartUs <= ph[i - 1].EndUs) return $"phrases {i - 1}/{i} overlap";
    }
    // engine notes = segments
    var segs = new List<(long S, long E, byte P0, byte P1, bool Last)>();
    for (int i = 0; i + 1 < sp.Count; i++)
        if (sp[i].On) segs.Add((sp[i].Us, sp[i + 1].Us, sp[i].Pitch, sp[i + 1].Pitch, !sp[i + 1].On));
    // engine: AssemblePhrases walks notes and phrases together
    int p = 0; var used = new int[ph.Count];
    var segPhrase = new int[segs.Count];
    for (int i = 0; i < segs.Count; i++)
    {
        if (segs[i].S >= ph[p].EndUs) { p++; if (p >= ph.Count) return "ran out of phrases"; }
        if (segs[i].S < ph[p].StartUs || segs[i].S >= ph[p].EndUs) return $"segment {i} at {segs[i].S} not inside phrase {p}";
        used[p]++; segPhrase[i] = p;
    }
    for (int i = 0; i < ph.Count; i++) if (used[i] == 0) return $"phrase {i} has no notes";
    // display: ceil(segments/2) lyrics per group, clappies take a lyric only if one is due
    int li = 0, n = 0; long gs = 0;
    for (int i = 0; i < segs.Count; i++)
    {
        if (n == 0) gs = segs[i].S;
        n++;
        bool clap = Math.Min(segs[i].P0, segs[i].P1) == VocalFormat.ClappiePitch;
        if (clap)
        {
            if (li < v.Lyrics.Count && v.Lyrics[li].Us <= segs[i].E) return $"clappie at {segs[i].S} would take a lyric";
            n = 0; continue;
        }
        if (!segs[i].Last) continue;
        int need = (int)Math.Ceiling(n * 0.5);
        if (li >= v.Lyrics.Count) return $"lyrics ran out at group {gs}";
        if (v.Lyrics[li].Us != gs) return $"group at {gs} gets lyric at {v.Lyrics[li].Us}";
        // engine: the group's lyric must land in the group's phrase (first phrase whose end >= time)
        int lp = ph.FindIndex(x => v.Lyrics[li].Us <= x.EndUs);
        if (lp != segPhrase[i]) return $"lyric at {gs} lands in phrase {lp}, notes in {segPhrase[i]}";
        if (v.Lyrics[li].Text.Length == 0) return $"empty syllable at {gs}";
        for (int k = 1; k < need; k++) if (li + k >= v.Lyrics.Count || v.Lyrics[li + k].Text.Length != 0) return $"slide lyrics wrong at {gs}";
        li += need; n = 0;
    }
    if (li != v.Lyrics.Count) return $"{v.Lyrics.Count - li} lyrics left over";
    return null;
}

// ---- song.ini delay: every timed element moves by exactly the delay ----
{
    var lib5 = SongLibrary.Scan(root, _ => { });
    var real = lib5.Where(s => s.DelayMs != 0).ToList();
    Console.WriteLine($"\nDELAY: songs with song.ini delay={real.Count}: " + string.Join(", ", real.Select(s => $"{s.Name} ({s.DelayMs} ms)")));
    int cases = 0, bad = 0, notApplied = 0; long worst = 0; var dproblems = new List<string>();
    var jobs = real.Select(s => (s, s.DelayMs)).ToList();
    for (int i = 0; i < lib5.Count; i += 15)
        foreach (var d in new long[] { 730, 13435, -300 }) jobs.Add((lib5[i], d));
    foreach (var (s, delayMs) in jobs)
    {
        try
        {
            var a = s.IsMidi ? MidiReader.Read(s.ChartPath) : ChartFileReader.Read(s.ChartPath);
            var b = s.IsMidi ? MidiReader.Read(s.ChartPath) : ChartFileReader.Read(s.ChartPath);
            if (b.ApplyDelay(delayMs * 1000) < 0) { notApplied++; continue; }
            cases++;
            var opt = new ChartOptions { Vocals = true };
            var pa = ChartProcessor.Process(a, opt); var pb = ChartProcessor.Process(b, opt);
            var ta = DelayCheck.Times(pa, a); var tb = DelayCheck.Times(pb, b);
            string err = null;
            if (ta.Count != tb.Count) err = $"element count {ta.Count} -> {tb.Count}";
            long tol = 2 + b.LastTick / Math.Max(1, b.Resolution) / 1000;   // tempo rounding: < 1 µs per inserted quarter
            for (int k = 0; err == null && k < ta.Count; k++)
            {
                if (ta[k].Kind != tb[k].Kind) { err = $"kind {ta[k].Kind} vs {tb[k].Kind}"; break; }
                long diff = tb[k].Us - ta[k].Us - delayMs * 1000;
                worst = Math.Max(worst, Math.Abs(diff));
                if (Math.Abs(diff) > Math.Max(tol, 50)) err = $"{ta[k].Kind} at {ta[k].Us / 1000} ms moved by {(tb[k].Us - ta[k].Us) / 1000.0:F3} ms";
            }
            // beat map: the original beats are the tail, the lead-in has beats from 0
            if (err == null && delayMs > 0)
            {
                if (pb.Beats.Count < pa.Beats.Count) err = "beats lost";
                else
                {
                    int off = pb.Beats.Count - pa.Beats.Count;
                    for (int k = 0; k < pa.Beats.Count && err == null; k++)
                        if (Math.Abs(pb.Beats[off + k].Us - pa.Beats[k].Us - delayMs * 1000) > 50) err = $"beat {k} moved by {(pb.Beats[off + k].Us - pa.Beats[k].Us) / 1000.0:F3} ms";
                    if (pb.Beats[0].Us != 0) err = "lead-in beats do not start at 0";
                    for (int k = 1; k <= off && err == null; k++) if (pb.Beats[k].Us <= pb.Beats[k - 1].Us) err = "lead-in beats not increasing";
                }
            }
            if (err != null) { bad++; if (dproblems.Count < 15) dproblems.Add($"{s.Name} delay={delayMs}: {err}"); }
        }
        catch (Exception e) { bad++; dproblems.Add($"FAIL {s.Name} delay={delayMs}: {e.Message}"); }
    }
    Console.WriteLine($"  cases={cases} (real + synthetic +730/+13435/-300 ms on every 15th song), mismatches={bad}, negative delay not applicable={notApplied}, worst rounding={worst} us");
    foreach (var p in dproblems) Console.WriteLine("  " + p);
    foreach (var s in real)
    {
        var m0 = s.IsMidi ? MidiReader.Read(s.ChartPath) : ChartFileReader.Read(s.ChartPath); m0.BuildTempoMap();
        var m1 = SongLibrary.ReadChart(s, Console.WriteLine); m1.BuildTempoMap();
        Console.WriteLine($"  {s.Name}: first event {m0.TickToUs(m0.FirstEventTick()) / 1000} ms -> {m1.TickToUs(m1.FirstEventTick()) / 1000} ms, tempos {m0.Tempos.Count} -> {m1.Tempos.Count}, audio {s.LengthMs} ms");
    }
}

// ---- count-in clicks ----
{
    var lib6 = SongLibrary.Scan(root, _ => { });
    int with = 0, none = 0, cbad = 0; var hist = new int[CountIn.MaxClicks + 1];
    foreach (var s in lib6)
    {
        try
        {
            var m = SongLibrary.ReadChart(s);
            var pc = ChartProcessor.Process(m, new ChartOptions());
            var c = CountIn.Clicks(pc);
            long first = CountIn.FirstNoteUs(pc);
            if (c.Count == 0) { none++; continue; }
            with++; hist[c.Count]++;
            string err = c.Count > CountIn.MaxClicks || c.Count < CountIn.MinClicks ? "click count" : null;
            for (int i = 0; err == null && i < c.Count; i++)
            {
                if (c[i].Us < 0) err = "click before 0";
                else if (c[i].Us > first - CountIn.MinLeadUs) err = "click not before the first note";
                else if (i > 0 && c[i].Us <= c[i - 1].Us) err = "clicks not increasing";
            }
            if (err == null && s.DelayMs != 0)
            {
                var wav = CountIn.RenderWav(c);
                if (wav.Length < 44 || BitConverter.ToInt32(wav, 40) != wav.Length - 44) err = "bad wav";
                Console.WriteLine($"  count-in {s.Name} (delay {s.DelayMs} ms): first note {first / 1000} ms, clicks at {string.Join(", ", c.Select(x => x.Us / 1000))} ms, wav {wav.Length / 1024} KB");
            }
            if (err != null) { cbad++; if (cbad <= 10) Console.WriteLine($"  COUNT-IN {s.Name}: {err}"); }
        }
        catch (Exception e) { cbad++; if (cbad <= 10) Console.WriteLine($"  COUNT-IN FAIL {s.Name}: {e.Message}"); }
    }
    Console.WriteLine($"\nCOUNT-IN: songs with clicks={with}, none (first note too early)={none}, problems={cbad}, clicks per song: " + string.Join(" ", Enumerable.Range(CountIn.MinClicks, CountIn.MaxClicks - CountIn.MinClicks + 1).Select(n => $"{n}={hist[n]}")));
}

// ---- album art files ----
{
    var lib7 = SongLibrary.Scan(root, _ => { });
    int found = 0, png = 0, jpg = 0, progressive = 0, big = 0, unreadable = 0;
    foreach (var s in lib7)
    {
        if (s.AlbumArt == null) continue;
        found++;
        var info = ArtCheck.Probe(System.IO.File.ReadAllBytes(s.AlbumArt));
        if (info.Kind == "png") png++; else if (info.Kind == "jpeg") jpg++;
        else { unreadable++; if (unreadable <= 5) Console.WriteLine($"  ART unreadable ({info.Kind}): {s.AlbumArt}"); continue; }
        if (info.Progressive) progressive++;
        if (info.W > 512 || info.H > 512) big++;
        if (info.W <= 0 || info.H <= 0) { unreadable++; if (unreadable <= 5) Console.WriteLine($"  ART no size: {s.AlbumArt}"); }
    }
    Console.WriteLine($"\nALBUM ART: songs={lib7.Count} with art={found} (png={png}, jpeg={jpg}, progressive jpeg={progressive}), larger than 512 px (downscaled)={big}, not PNG/JPEG or no size={unreadable}");
}

// ---- harmonies (the game has no harmony mode; HARM1 stands in for a missing lead part) ----
{
    var lib8 = SongLibrary.Scan(root, _ => { });
    int harmSongs = 0, h2 = 0, h3 = 0, fallback = 0, hbad = 0, parsedParts = 0;
    foreach (var s in lib8.Where(x => x.IsMidi))
    {
        try
        {
            var m = SongLibrary.ReadChart(s);
            int parts = m.Harmonies.Count(h => h.HasNotes);
            if (parts == 0) { if (s.HarmonyParts > 0) { hbad++; Console.WriteLine($"  HARM detected but empty: {s.Name}"); } continue; }
            harmSongs++; parsedParts += parts;
            if (m.Harmonies[1].HasNotes) h2++;
            if (m.Harmonies[2].HasNotes) h3++;
            if (s.HarmonyParts < 1) { hbad++; Console.WriteLine($"  HARM not detected by the scanner: {s.Name}"); }
            // every harmony part converts cleanly with the lead-vocal pipeline
            foreach (var h in m.Harmonies.Where(h => h.HasNotes))
            {
                m.BuildTempoMap();
                var v = VocalProcessor.Build(m, h, false);
                var err = v.Any ? CheckVocals(v) : "no output";
                if (err != null) { hbad++; if (hbad <= 10) Console.WriteLine($"  HARM STRUCT {s.Name}: {err}"); }
            }
            if (!ReferenceEquals(m.LeadVocalPart, m.Vocals))
            {
                fallback++;
                var pc = ChartProcessor.Process(m, new ChartOptions());
                if (!pc.Vocals.Any || CheckVocals(pc.Vocals) != null) { hbad++; Console.WriteLine($"  HARM1 fallback failed: {s.Name}"); }
                if (!s.HasVocals) { hbad++; Console.WriteLine($"  HARM1-only song not marked as having vocals: {s.Name}"); }
            }
        }
        catch (Exception e) { hbad++; Console.WriteLine($"  HARM FAIL {s.Name}: {e.Message}"); }
    }
    Console.WriteLine($"\nHARMONIES: songs with HARM tracks={harmSongs} (2+ parts={h2}, 3 parts={h3}, parts converted={parsedParts}), HARM1 used as lead (no PART VOCALS notes)={fallback}, problems={hbad}");
}

// ---- generated lip sync ----
LipSyncChecks.Run(SongLibrary.Scan(root, _ => { }));

// ---- Opus decoding (the game's FMOD has no Opus codec) ----
if (!OpusChecks.Run(root)) Environment.ExitCode = 1;

// ---- song.ini placeholder difficulties ----
if (!PlaceholderChecks.Run()) Environment.ExitCode = 1;


static class DelayCheck
{
    public static List<(string Kind, long Us)> Times(ProcessedChart pc, ChartModel m)
    {
        var r = new List<(string, long)>();
        void G(string n, OutGuitar g)
        {
            if (g == null) return;
            foreach (var x in g.StarPower) { r.Add((n + " sp", x.StartUs)); r.Add((n + " sp end", x.EndUs)); }
            foreach (var x in g.Solos) { r.Add((n + " solo", x.StartUs)); r.Add((n + " solo end", x.EndUs)); }
            foreach (var d in g.Diffs) { foreach (var x in d.Notes) r.Add((n + " note", x.Us)); foreach (var x in d.Sustains) r.Add((n + " sustain", x.EndUs)); }
        }
        G("guitar", pc.Guitar); G("bass", pc.Bass); G("pad5", pc.Pad5); G("pad4", pc.Pad4);
        foreach (var d in pc.Drums.Diffs) foreach (var x in d) r.Add(("drum", x.Us));
        foreach (var l in new[] { pc.Drums.StarPower, pc.Drums.Solos, pc.Drums.Activations }) foreach (var x in l) { r.Add(("drum range", x.StartUs)); r.Add(("drum range end", x.EndUs)); }
        var v = pc.Vocals;
        foreach (var x in v.Spline) r.Add(("vocal spline", x.Us));
        foreach (var x in v.Lyrics) r.Add(("lyric", x.Us));
        foreach (var x in v.Phrases) { r.Add(("phrase", x.StartUs)); r.Add(("phrase end", x.EndUs)); }
        foreach (var l in new[] { v.StarPower, v.RangeShifts, v.PowerWindows }) foreach (var x in l) { r.Add(("vocal range", x.StartUs)); r.Add(("vocal range end", x.EndUs)); }
        foreach (var l in new[] { v.LyricShifts, v.PlayablePercussion, v.SoundOnlyPercussion }) foreach (var x in l) r.Add(("vocal time", x));
        foreach (var x in m.Sections) r.Add(("section", m.TickToUs(x.Tick)));
        foreach (var x in m.VenueText) r.Add(("venue", m.TickToUs(x.Tick)));
        r.Add(("note end", pc.NoteEndUs));
        return r;
    }
}

static class ArtCheck
{
    /// <summary>Image kind and size from the file header (PNG IHDR / JPEG SOFn).</summary>
    public static (string Kind, int W, int H, bool Progressive) Probe(byte[] b)
    {
        if (b.Length > 24 && b[0] == 0x89 && b[1] == 'P' && b[2] == 'N' && b[3] == 'G')
            return ("png", (b[16] << 24) | (b[17] << 16) | (b[18] << 8) | b[19], (b[20] << 24) | (b[21] << 16) | (b[22] << 8) | b[23], false);
        if (b.Length > 4 && b[0] == 0xFF && b[1] == 0xD8)
        {
            int i = 2;
            while (i + 9 < b.Length)
            {
                if (b[i] != 0xFF) { i++; continue; }
                byte mk = b[i + 1];
                if (mk == 0xFF) { i++; continue; }
                if (mk == 0xD8 || mk == 0x01 || (mk >= 0xD0 && mk <= 0xD7)) { i += 2; continue; }
                int len = (b[i + 2] << 8) | b[i + 3];
                if (mk >= 0xC0 && mk <= 0xCF && mk != 0xC4 && mk != 0xC8 && mk != 0xCC)
                    return ("jpeg", (b[i + 7] << 8) | b[i + 8], (b[i + 5] << 8) | b[i + 6], mk == 0xC2);
                i += 2 + len;
            }
            return ("jpeg", 0, 0, false);
        }
        return (b.Length > 3 ? $"{b[0]:X2}{b[1]:X2}{b[2]:X2}" : "empty", 0, 0, false);
    }
}
