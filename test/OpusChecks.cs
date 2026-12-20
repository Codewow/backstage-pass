using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using BackstagePass.Library;

/// <summary>Opus: decode every .opus under the songs folder to WAV and compare with the Ogg granule duration.</summary>
public static class OpusChecks
{
    public static bool Run(string root)
    {
        var files = Directory.EnumerateFiles(root, "*.opus", SearchOption.AllDirectories).ToList();
        var outDir = Path.Combine(Path.GetTempPath(), "backstagepass-opus-test");
        Directory.CreateDirectory(outDir);
        int ok = 0, fail = 0, lenMismatch = 0, withBad = 0;
        long totalMs = 0, audioMs = 0, worstMs = 0; string worst = null;
        var problems = new List<string>();
        var swAll = Stopwatch.StartNew();
        Console.WriteLine();
        foreach (var f in files)
        {
            var wav = Path.Combine(outDir, "check.wav");
            try
            {
                var sw = Stopwatch.StartNew();
                var r = OpusDecode.ToWav(f, wav);
                sw.Stop();
                totalMs += sw.ElapsedMilliseconds; audioMs += r.DurationMs;
                if (sw.ElapsedMilliseconds > worstMs) { worstMs = sw.ElapsedMilliseconds; worst = $"{Rel(root, f)} ({r.DurationMs / 1000.0:F0} s audio, {r.Channels} ch)"; }
                long probe = AudioInfo.DurationMs(f);
                Console.WriteLine($"  opus {sw.ElapsedMilliseconds,6} ms  {r.DurationMs / 1000.0,7:F1} s  {r.Channels} ch  {Rel(root, f)}");
                long wavBytes = new FileInfo(wav).Length;
                long wavMs = (wavBytes - 44) / (2 * r.Channels) * 1000 / 48000;
                if (r.BadPackets > 0) { withBad++; problems.Add($"{r.BadPackets} bad packets: {Rel(root, f)}"); }
                if (Math.Abs(wavMs - probe) > 5 || r.GranuleFrames < 0 || Math.Abs(r.Frames - r.GranuleFrames) > 48 * 5)
                {
                    lenMismatch++;
                    problems.Add($"LENGTH {Rel(root, f)}: wav={wavMs} ms, granule={probe} ms, decoded frames={r.Frames}, granule frames={r.GranuleFrames}");
                }
                else ok++;
            }
            catch (Exception e) { fail++; problems.Add($"FAIL {Rel(root, f)}: {e.GetType().Name}: {e.Message}"); }
        }
        try { Directory.Delete(outDir, true); } catch { }
        Console.WriteLine($"OPUS: files={files.Count} ok={ok} fail={fail} length mismatches={lenMismatch} with bad packets={withBad}; " +
                          $"decode {totalMs} ms for {audioMs / 1000} s of audio ({(totalMs == 0 ? 0 : audioMs / (double)totalMs):F0}x realtime), wall {swAll.ElapsedMilliseconds} ms");
        if (worst != null) Console.WriteLine($"  slowest: {worstMs} ms, {worst}");
        foreach (var p in problems.Take(25)) Console.WriteLine("  " + p);
        return CacheCheck(files) && fail == 0 && lenMismatch == 0;
    }

    /// <summary>The in-game cache: first call decodes (in parallel), second is all hits, pruning respects the budget and the keep set.</summary>
    static bool CacheCheck(List<string> files)
    {
        var folder = files.Select(Path.GetDirectoryName).GroupBy(d => d).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key;
        if (folder == null) return true;
        var stems = Directory.GetFiles(folder, "*.opus").Where(f => !Path.GetFileName(f).StartsWith("preview", StringComparison.OrdinalIgnoreCase)).ToList();
        var old = OpusCache.Dir;
        OpusCache.Dir = Path.Combine(Path.GetTempPath(), "backstagepass-opus-cache-test");
        try
        {
            if (Directory.Exists(OpusCache.Dir)) Directory.Delete(OpusCache.Dir, true);
            var logs = new List<string>();
            var sw = Stopwatch.StartNew();
            var first = OpusCache.GetAll(stems, logs.Add, logs.Add);
            long firstMs = sw.ElapsedMilliseconds; sw.Restart();
            var second = OpusCache.GetAll(stems, logs.Add, logs.Add);
            long secondMs = sw.ElapsedMilliseconds;
            bool okAll = first.Count == stems.Count && first.Values.All(File.Exists) && second.Count == first.Count && first.All(kv => second.TryGetValue(kv.Key, out var v) && v == kv.Value) && logs.Count(l => l.Contains("from cache")) == stems.Count;
            var keep = new HashSet<string>(new[] { first.Values.First() }, StringComparer.OrdinalIgnoreCase);
            OpusCache.Prune(0, keep);
            var left = Directory.GetFiles(OpusCache.Dir, "*.wav");
            bool pruneOk = left.Length == 1 && string.Equals(left[0], first.Values.First(), StringComparison.OrdinalIgnoreCase);
            Console.WriteLine($"  cache: {stems.Count} stems of one song decoded in {firstMs} ms (parallel), again in {secondMs} ms (hits), prune keeps in-use files: {(pruneOk ? "ok" : "FAILED")}{(okAll ? "" : ", cache hits FAILED")}");
            foreach (var l in logs) Console.WriteLine("    " + l);
            return okAll && pruneOk;
        }
        finally
        {
            try { Directory.Delete(OpusCache.Dir, true); } catch { }
            OpusCache.Dir = old;
        }
    }

    static string Rel(string root, string f) => Path.GetRelativePath(root, f);
}
