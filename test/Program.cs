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
