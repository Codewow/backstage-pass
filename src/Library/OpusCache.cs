using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace BackstagePass.Library;

/// <summary>
/// Decoded copies of .opus stems: <c>&lt;Dir&gt;/&lt;hash of path, size, mtime&gt;.wav</c>. Decoded on first use (several
/// stems in parallel), reused afterwards, and pruned least-recently-used first to stay under <see cref="MaxBytes"/>.
/// </summary>
public static class OpusCache
{
    public static string Dir;
    public static long MaxBytes = 1500L << 20;     // whole cache
    public static long MaxFileBytes = 1L << 30;    // one decoded stem (~93 min of 48 kHz stereo)

    static readonly ConcurrentDictionary<string, object> Locks = new();

    public static bool IsOpus(string path) => string.Equals(Path.GetExtension(path), ".opus", StringComparison.OrdinalIgnoreCase);

    public static string PathFor(string opusPath)
    {
        var fi = new FileInfo(opusPath);
        var key = $"{Path.GetFullPath(opusPath).ToLowerInvariant()}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
        return Path.Combine(Dir, Convert.ToHexString(SongLibrary.Md5(key)).Substring(0, 20).ToLowerInvariant() + ".wav");
    }

    /// <summary>
    /// WAV paths for the given .opus files (null for a file that could not be decoded). Missing ones are decoded
    /// in parallel. <paramref name="log"/> and <paramref name="warn"/> are called on the calling thread.
    /// </summary>
    public static Dictionary<string, string> GetAll(IEnumerable<string> opusFiles, Action<string> log, Action<string> warn)
    {
        var files = opusFiles.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (files.Count == 0) return result;
        Directory.CreateDirectory(Dir);

        var targets = files.ToDictionary(f => f, PathFor, StringComparer.OrdinalIgnoreCase);
        var missing = files.Where(f => !File.Exists(targets[f])).ToList();
        foreach (var f in files.Except(missing))
        {
            try { File.SetLastAccessTimeUtc(targets[f], DateTime.UtcNow); } catch { }
            result[f] = targets[f];
            log($"opus: {Path.GetFileName(f)} from cache ({Path.GetFileName(targets[f])})");
        }
        if (missing.Count == 0) return result;

        // Room for the new files, never deleting what this song uses.
        long need = missing.Sum(f => EstimateBytes(f));
        Prune(MaxBytes - need, new HashSet<string>(targets.Values.Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase));

        var messages = new ConcurrentQueue<(bool Warn, string Text)>();
        var sw = Stopwatch.StartNew();
        Parallel.ForEach(missing, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(4, Environment.ProcessorCount - 1)) }, f =>
        {
            var wav = targets[f];
            lock (Locks.GetOrAdd(wav, _ => new object()))
            {
                try
                {
                    if (File.Exists(wav)) { lock (result) result[f] = wav; return; }
                    long est = EstimateBytes(f);
                    if (est > MaxFileBytes)
                    {
                        messages.Enqueue((true, $"opus: {Path.GetFileName(f)} is too long to convert ({est >> 20} MB as WAV, limit {MaxFileBytes >> 20} MB)"));
                        return;
                    }
                    var t = Stopwatch.StartNew();
                    var r = OpusDecode.ToWav(f, wav);
                    lock (result) result[f] = wav;
                    messages.Enqueue((false, $"opus: decoded {Path.GetFileName(f)} ({r.DurationMs / 1000.0:F1} s, {r.Channels} ch) in {t.ElapsedMilliseconds} ms" +
                                             (r.BadPackets > 0 ? $", {r.BadPackets} damaged packets concealed" : "")));
                }
                catch (Exception e)
                {
                    messages.Enqueue((true, $"opus: could not decode {Path.GetFileName(f)}: {e.GetType().Name}: {e.Message}"));
                }
            }
        });
        foreach (var (isWarn, text) in messages) (isWarn ? warn : log)(text);
        log($"opus: {missing.Count} file(s) decoded in {sw.ElapsedMilliseconds} ms (cache: {UsedBytes() >> 20} MB of {MaxBytes >> 20} MB)");
        return result;
    }

    /// <summary>Decoded size from the Ogg duration (16-bit, 48 kHz); assumes stereo when the header can't be read.</summary>
    static long EstimateBytes(string opusPath)
    {
        long ms = AudioInfo.DurationMs(opusPath);
        int ch = 2;
        try
        {
            using var f = File.OpenRead(opusPath);
            var head = new byte[Math.Min(f.Length, 512)];
            f.Read(head, 0, head.Length);
            for (int i = 0; i + 10 <= head.Length; i++)
                if (head[i] == 'O' && head[i + 1] == 'p' && head[i + 2] == 'u' && head[i + 3] == 's' && head[i + 4] == 'H') { ch = Math.Max(1, (int)head[i + 9]); break; }
        }
        catch { }
        return 44 + ms * 48 * ch * 2;
    }

    static long UsedBytes()
    {
        try { return new DirectoryInfo(Dir).GetFiles("*.wav").Sum(f => f.Length); } catch { return 0; }
    }

    /// <summary>Deletes least recently used WAVs until the cache holds at most <paramref name="budget"/> bytes; also stale temp files.</summary>
    public static void Prune(long budget, ISet<string> keep)
    {
        try
        {
            var di = new DirectoryInfo(Dir);
            foreach (var t in di.GetFiles("*.tmp"))
                if (t.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-1)) try { t.Delete(); } catch { }
            long total = 0;
            foreach (var f in di.GetFiles("*.wav").OrderByDescending(f => f.LastAccessTimeUtc > f.LastWriteTimeUtc ? f.LastAccessTimeUtc : f.LastWriteTimeUtc))
            {
                if (keep.Contains(f.FullName)) { total += f.Length; continue; }
                if (total + f.Length <= budget) { total += f.Length; continue; }
                try { f.Delete(); } catch { total += f.Length; } // in use (an FMOD stream): keep it
            }
        }
        catch { }
    }
}
