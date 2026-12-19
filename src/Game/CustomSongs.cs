using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BackstagePass.Library;

namespace BackstagePass.Game;

/// <summary>Registry of scanned custom songs, scanned once in the background at startup.</summary>
/// <summary>Public so companion plugins (venue builder) can map a song id to its folder.</summary>
public static class CustomSongs
{
    static Task<List<CustomSong>> _scan;
    static Dictionary<string, CustomSong> _byId = new();

    public static void BeginScan(string folder)
    {
        _scan = Task.Run(() =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var list = SongLibrary.Scan(folder, msg => Plugin.L.LogWarning(msg));
            _byId = list.ToDictionary(s => s.Id);
            Plugin.L.LogInfo($"Found {list.Count} Clone Hero songs in {folder} ({sw.ElapsedMilliseconds} ms)");
            return list;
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
