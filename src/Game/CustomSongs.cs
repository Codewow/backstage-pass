using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BackstagePass.Library;

namespace BackstagePass.Game;

/// <summary>Registry of scanned custom songs, scanned once in the background at startup.
/// Public so companion plugins (venue builder) can map a song id to its folder.</summary>
public static class CustomSongs
{
    static Task<List<CustomSong>> _scan;
    static Dictionary<string, CustomSong> _byId = new();

    /// <summary>Scans the main songs folder plus extra folders (e.g. songs installed by mods via the mod manager).</summary>
    public static void BeginScan(string folder, IReadOnlyList<string> extraFolders = null)
    {
        _scan = Task.Run(() =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var list = SongLibrary.Scan(folder, msg => Plugin.L.LogWarning(msg));
            Plugin.L.LogInfo($"Found {list.Count} songs in {folder} ({sw.ElapsedMilliseconds} ms)");
            foreach (var extra in extraFolders ?? Array.Empty<string>())
            {
                var more = SongLibrary.Scan(extra, msg => Plugin.L.LogWarning(msg), "extra:" + extra.TrimEnd('\\', '/').ToLowerInvariant() + "/");
                Plugin.L.LogInfo($"Found {more.Count} songs in extra folder {extra}");
                list.AddRange(more);
            }
            var byId = new Dictionary<string, CustomSong>();
            foreach (var s in list)
                if (!byId.TryAdd(s.Id, s)) Plugin.L.LogWarning($"Duplicate song id {s.Id} for {s.Folder}; skipped");
            _byId = byId;
            return byId.Values.ToList();
        });
    }

    public static List<CustomSong> WaitForScan()
    {
        try { return _scan?.GetAwaiter().GetResult() ?? new List<CustomSong>(); }
        catch (Exception e) { Plugin.L.LogError("Song scan failed: " + e); return new List<CustomSong>(); }
    }

    public static CustomSong Get(string id) =>
        id != null && id.StartsWith("cs_", StringComparison.Ordinal) && _byId.TryGetValue(id, out var s) ? s : null;
}
