using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using BackstagePass.Charts;
using BackstagePass.Library;
using GChart = RebirthCommon.Parsing.Chart;
using SongAudio = RebirthClient.Common.Audio.SongAudio;
using LipSyncData = RebirthCommon.Parsing.LipSyncData;
using ByteArray = RebirthCommon.IO.Native.NativeArray<byte>;

namespace BackstagePass.Game;

internal static class Patches
{
    /// <summary>True while a custom song is the one being played (set when its chart loads).</summary>
    public static volatile bool PlayingCustom;

    public static bool Apply(Harmony h)
    {
        // 1. Safety first. The game inlines StartPerformanceServer's state machine, so a hook on that
        //    method never fires. Instead gate every HTTP request at HttpMessageInvoker.SendAsync and
        //    send anything score/tracking related to a dead local address while a custom song is active
        //    (the game then sees an ordinary network failure). If the gate can't be installed, add no songs.
        // Mono's HttpClient routes SendAsync -> SendAsyncWorker -> handler.SendAsync, so gate every layer.
        var gates = new List<MethodBase>();
        gates.AddRange(AccessTools.GetDeclaredMethods(typeof(Il2CppSystem.Net.Http.HttpClient))
            .Where(m => (m.Name == "SendAsync" || m.Name == "SendAsyncWorker") && m.GetParameters().FirstOrDefault()?.ParameterType == typeof(Il2CppSystem.Net.Http.HttpRequestMessage)));
        // (Not the handler's SendAsync: it throws synchronously on cancellation, and an exception crossing
        //  an Il2CppInterop trampoline turns into a null Task for the caller.)
        int gated = 0;
        foreach (var g in gates)
        {
            try { h.Patch(g, prefix: new HarmonyMethod(typeof(Patches), nameof(HttpGatePrefix))); gated++; }
            catch (Exception e) { Plugin.L.LogWarning($"HTTP gate on {g.DeclaringType?.Name}.{g.Name} failed: {e.Message}"); }
        }
        bool workerGated = gates.Any(g => g.Name == "SendAsyncWorker");
        if (gated == 0 || !workerGated)
        {
            Plugin.L.LogError($"HTTP gate incomplete ({gated} hooks, worker={workerGated}) - custom songs DISABLED to keep them off the online servers.");
            return false;
        }
        Plugin.L.LogInfo($"HTTP gate installed on {gated} methods");
        // Belt and braces: the original (inlined) entry points too.
        var gm = AccessTools.TypeByName("RebirthClient.Gameplay.GameplayManager");
        foreach (var n in new[] { "StartPerformanceServer", "EndPerformanceServer" })
        {
            var m = gm == null ? null : AccessTools.Method(gm, n);
            if (m != null) h.Patch(m, prefix: new HarmonyMethod(typeof(Patches), nameof(BlockTrackingPrefix)));
        }

        // 2. Song list.
        var container = AccessTools.TypeByName("RebirthCommon.Song.SongContainer");
        // Preferred: add our manifest to the List the loader closure passes to LoadSongs (mutating a list
        // reaches native code; reassigning a ref argument in a prefix apparently does not).
        var routine = AccessTools.TypeByName("RebirthClient.Common.Song.SongManager+LoadRoutine");
        var beginClosure = routine?.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .FirstOrDefault(m => m.Name.Contains("Begin") && m.ReturnType.Name == "SongContainer");
        if (beginClosure != null)
            h.Patch(beginClosure, prefix: new HarmonyMethod(typeof(Patches), nameof(BeginClosurePrefix)));
        else
            Plugin.L.LogWarning("SongManager loader closure not found; falling back to LoadSongs argument swap");
        h.Patch(AccessTools.Method(container, "LoadSongs"),
            prefix: new HarmonyMethod(typeof(Patches), nameof(LoadSongsPrefix)),
            postfix: new HarmonyMethod(typeof(Patches), nameof(LoadSongsPostfix)));

        // 2b. SongManager.GetSongNode indexes a dictionary of built-in package nodes and throws for our ids
        //     (breaks the music-library list items). Answer ours ourselves.
        var mgr = AccessTools.TypeByName("RebirthClient.Common.Song.SongManager");
        var gsn = mgr == null ? null : AccessTools.Method(mgr, "GetSongNode");
        if (gsn != null) h.Patch(gsn, prefix: new HarmonyMethod(typeof(Patches), nameof(GetSongNodePrefix)));
        else Plugin.L.LogWarning("SongManager.GetSongNode not found");

        // 2b'. Album art: GetSongNode answers custom ids with a stand-in node carrying the cover (see AlbumArt).
        //      Song-list rows also ask for the node when they are built; there we only prefetch the image file.
        AlbumArt.Init();
        try
        {
            var sli = AccessTools.TypeByName("RebirthClient.Menu.MusicLibrary.SongListItem");
            var init = sli == null ? null : AccessTools.Method(sli, "Initialize");
            if (init != null) h.Patch(init, prefix: new HarmonyMethod(typeof(AlbumArt), nameof(AlbumArt.ListItemInitPrefix)),
                postfix: new HarmonyMethod(typeof(AlbumArt), nameof(AlbumArt.ListItemInitPostfix)));
            else Plugin.L.LogWarning("SongListItem.Initialize not found; covers are decoded when a row is built");
        }
        catch (Exception e) { Plugin.L.LogWarning("Song list prefetch hook failed: " + e.Message); }

        // 2c. Placeholder parts: an instrument the Clone Hero chart doesn't have
        //     would make the game refuse to spawn that player. Report those tracks of OUR chart as
        //     non-empty so the player gets an empty lane and the song still plays.
        foreach (var tn in new[] { "RebirthCommon.Parsing.Vocals.VocalsTrack", "RebirthCommon.Parsing.Guitar.FiveFretTrack", "RebirthCommon.Parsing.Drums.FourLaneDrumTrack", "RebirthCommon.Parsing.GamePad.GamePadTrack" })
        {
            var t = AccessTools.TypeByName(tn);
            var m = t == null ? null : AccessTools.Method(t, "IsEmpty", Type.EmptyTypes);
            if (m != null) h.Patch(m, prefix: new HarmonyMethod(typeof(Patches), nameof(PlaceholderIsEmptyPrefix)));
            else Plugin.L.LogWarning($"{tn}.IsEmpty not found; missing parts may not be playable");
        }

        // 2d. The venue's lip-sync animation indexes lip-sync data every frame; custom songs have none.
        var lip = AccessTools.TypeByName("RebirthClient.Venues.Common.LipSyncController");
        var lipUpd = lip == null ? null : AccessTools.Method(lip, "ChartUpdate");
        if (lipUpd != null) h.Patch(lipUpd, prefix: new HarmonyMethod(typeof(Patches), nameof(SkipWhenCustomPrefix)));
        else Plugin.L.LogWarning("LipSyncController.ChartUpdate not found");

        // 3. Chart / audio / lip sync closures inside SongEntryExtensions (plain object returns -> safe to hook).
        var ext = AccessTools.TypeByName("RebirthClient.Common.Helpers.SongEntryExtensions");
        int hooked = 0;
        foreach (var nt in ext.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
            foreach (var m in nt.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                string prefix = m.ReturnType == typeof(GChart) && m.Name.Contains("LoadChart") ? nameof(ChartPrefix)
                    : m.ReturnType == typeof(SongAudio) && m.Name.Contains("LoadAudio") ? nameof(AudioPrefix)
                    : m.ReturnType == typeof(LipSyncData) && m.Name.Contains("LoadLipSync") ? nameof(LipSyncPrefix)
                    : null;
                if (prefix == null) continue;
                h.Patch(m, prefix: new HarmonyMethod(typeof(Patches), prefix),
                    postfix: prefix == nameof(ChartPrefix) ? new HarmonyMethod(typeof(Patches), nameof(ChartPostfix)) : null);
                hooked++;
            }
        if (hooked < 3) Plugin.L.LogWarning($"Only {hooked}/3 load hooks found");
        return true;
    }

    static string SongId(object closure)
    {
        var song = closure.GetType().GetProperty("song")?.GetValue(closure);
        return song?.GetType().GetProperty("Id")?.GetValue(song) as string;
    }

    // ---------------- tracking block ----------------

    static bool BlockTrackingPrefix(MethodBase __originalMethod)
    {
        if (!PlayingCustom) return true;
        Plugin.L.LogInfo($"Custom song: skipped {__originalMethod.Name} (no online tracking / leaderboard upload)");
        return false;
    }

    public static int HttpSeen;
    static readonly string[] BlockedWhileCustom = { "/track_stream", "/api/player/replay", "/api/player/stats", "/leaderboards/" };

    static void HttpGatePrefix(Il2CppSystem.Net.Http.HttpRequestMessage request)
    {
        try
        {
            System.Threading.Interlocked.Increment(ref HttpSeen);
            var uri = request?.RequestUri?.ToString();
            if (uri == null) return;
            bool block = uri.Contains("cs_", StringComparison.OrdinalIgnoreCase);
            if (!block && PlayingCustom)
                foreach (var b in BlockedWhileCustom)
                    if (uri.Contains(b, StringComparison.OrdinalIgnoreCase)) { block = true; break; }
            if (!block) return;
            request.RequestUri = new Il2CppSystem.Uri("http://127.0.0.1:9/blocked-by-backstagepass");
            Plugin.L.LogInfo($"Custom song: blocked online request {new Uri(uri).AbsolutePath}");
        }
        catch (Exception e)
        {
            Plugin.L.LogError("HTTP gate error: " + e.Message);
            if (PlayingCustom)   // fail closed
                try { request.RequestUri = new Il2CppSystem.Uri("http://127.0.0.1:9/blocked-by-backstagepass"); } catch { }
        }
    }

    // ---------------- song list ----------------

    static bool _injected;

    // The game keeps only ONE manifest per "Source" (and Base is the only source that exists), so a
    // second manifest is dropped as a duplicate. Instead we merge our songs into the base manifest's
    // JSON (the plain-text song list only; the packaged song audio is never touched).
    static void BeginClosurePrefix(object __instance)
    {
        try
        {
            var list = __instance.GetType().GetProperty("manifests")?.GetValue(__instance)
                as Il2CppSystem.Collections.Generic.List<ByteArray>;
            if (list == null || list.Count == 0) { Plugin.L.LogWarning("Loader closure has no manifests list"); return; }
            var merged = MergeInto(list[0]);
            if (merged == null) return;
            list[0] = merged;
            _injected = true;
        }
        catch (Exception e) { Plugin.L.LogError("Loader-list injection failed: " + e); }
    }

    static void LoadSongsPrefix(Il2CppReferenceArray<ByteArray> arrays)
    {
        if (_injected || arrays == null || arrays.Length == 0) return;
        try
        {
            var merged = MergeInto(arrays[0]);   // element write, not a ref reassignment
            if (merged != null) { arrays[0] = merged; _injected = true; }
        }
        catch (Exception e) { Plugin.L.LogError("LoadSongs injection failed: " + e); }
    }

    static void LoadSongsPostfix(RebirthCommon.Song.SongContainer __result)
    {
        try
        {
            if (__result == null) { Plugin.L.LogWarning("LoadSongs returned null"); return; }
            int custom = 0, enabled = 0;
            foreach (var kv in __result.SongsByID)
                if (kv.Key.StartsWith("cs_")) { custom++; if (kv.Value.IsEnabled) enabled++; }
            Plugin.L.LogInfo($"Game song container: {__result.Count} listed, {__result.SongsByID.Count} by id, {custom} custom ({enabled} enabled)");
        }
        catch (Exception e) { Plugin.L.LogWarning("LoadSongs postfix: " + e.Message); }
    }

    static unsafe ByteArray MergeInto(ByteArray baseArr)
    {
        var songs = CustomSongs.WaitForScan();
        if (songs.Count == 0) return null;

        var span = new ReadOnlySpan<byte>(baseArr.Ptr, baseArr.Length);
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF) span = span.Slice(3);
        var baseRoot = JsonNode.Parse(span.ToArray())!.AsObject();
        var baseSongs = baseRoot["Songs"]!.AsObject();
        var baseGenres = baseRoot["Genres"] as JsonObject;

        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (baseGenres != null)
            foreach (var kv in baseGenres)
            {
                known.Add(kv.Key);
                if (kv.Value is JsonArray subs)
                    foreach (var sub in subs) if (sub?.GetValue<string>() is string ss) known.Add(ss);
            }

        var ours = JsonNode.Parse(ManifestBuilder.Build(songs, known))!.AsObject();
        int added = 0;
        var ourSongs = ours["Songs"]!.AsObject();
        foreach (var key in ourSongs.Select(kv => kv.Key).ToList())
        {
            var node = ourSongs[key];
            ourSongs.Remove(key);
            if (baseSongs.ContainsKey(key)) continue;
            baseSongs[key] = node;
            added++;
        }
        if (baseGenres != null && ours["Genres"] is JsonObject ourGenres)
            foreach (var key in ourGenres.Select(kv => kv.Key).ToList())
            {
                var node = ourGenres[key];
                ourGenres.Remove(key);
                if (!baseGenres.ContainsKey(key)) baseGenres[key] = node;
            }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(baseRoot);
        var native = ByteArray.Alloc(bytes.Length);
        Marshal.Copy(bytes, 0, (IntPtr)native.Ptr, bytes.Length);
        Plugin.L.LogInfo($"Merged {added} custom songs into the song list ({bytes.Length / 1024} KB)");
        return native;
    }

    static readonly HashSet<IntPtr> Placeholders = new();

    /// <summary>Lip sync: skip the mouth animation for a custom song unless lip sync was generated for it
    /// (the controller dereferences its data every frame).</summary>
    static bool SkipWhenCustomPrefix() => !PlayingCustom || (_lipSyncSongId != null && _lipSyncSongId == _currentCustomId);

    static volatile string _currentCustomId, _lipSyncSongId;
    public static bool GenerateLipSync = true;

    static bool PlaceholderIsEmptyPrefix(Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase __instance, ref bool __result)
    {
        bool hit;
        lock (Placeholders) hit = __instance != null && Placeholders.Contains(__instance.Pointer);
        if (!hit) return true;
        __result = false;
        return false;
    }

    static bool GetSongNodePrefix(string id, ref RebirthClient.Common.Song.SongNode __result)
    {
        if (id == null || !id.StartsWith("cs_")) return true;
        var song = CustomSongs.Get(id);
        __result = song == null ? null : AlbumArt.NodeFor(song);
        return false;
    }

    // ---------------- loaders ----------------

    static bool ChartPrefix(object __instance, ref GChart __result)
    {
        var id = SongId(__instance);
        var song = CustomSongs.Get(id);
        PlayingCustom = song != null;
        _currentCustomId = song?.Id;
        if (song == null) return true;
        try
        {
            var model = SongLibrary.ReadChart(song, Plugin.L.LogWarning);
            if (song.DelayMs != 0) Plugin.L.LogInfo($"[{song.Name}] song.ini delay={song.DelayMs}ms applied to the chart timing");
            var pc = ChartProcessor.Process(model, OptionsFor(song));
            CountInClicks[song.Id] = CountIn.Clicks(pc);
            __result = GameChart.Build(pc);
            try
            {
                GameVenue.FillSections(__result, model.Sections.Select(x => (model.TickToUs(x.Tick), x.Name)).ToList());
                var show = VenueMapper.Build(model, song);
                GameVenue.Apply(__result, show);
                Plugin.L.LogInfo($"[{song.Name}] venue show from {show.Source}: {show.Lighting.Count} lighting, {show.Moods.Count} moods, {show.Priorities.Count} focus, {show.CameraCuts.Count} camera cuts");
            }
            catch (Exception ve) { Plugin.L.LogWarning($"[{song.Name}] venue show skipped: {ve.Message}"); }
            lock (Placeholders)
            {
                Placeholders.Clear();
                var missing = new List<string>();
                if (!GameChart.VocalsFilled) { Placeholders.Add(__result.LeadVocals.Pointer); missing.Add("vocals"); }
                if (!pc.Guitar.Any) { Placeholders.Add(__result.FiveFretGuitar.Pointer); missing.Add("guitar"); }
                if (!pc.Bass.Any) { Placeholders.Add(__result.FiveFretRhythm.Pointer); missing.Add("bass"); }
                if (!pc.Drums.Any) { Placeholders.Add(__result.FourLaneDrums.Pointer); missing.Add("drums"); }
                if (pc.Pad5 == null || !pc.Pad5.Any) { Placeholders.Add(__result.FiveLanePad.Pointer); missing.Add("5-lane pad"); }
                if (pc.Pad4 == null || !pc.Pad4.Any) { Placeholders.Add(__result.FourLanePad.Pointer); missing.Add("4-lane pad"); }
                Plugin.L.LogInfo($"[{song.Name}] placeholder (empty) parts: {string.Join(", ", missing)}; HTTP gate has seen {HttpSeen} requests");
            }
            Plugin.L.LogInfo($"[{song.Name}] chart loaded: guitar={pc.Guitar.Diffs[3].Notes.Count} bass={pc.Bass.Diffs[3].Notes.Count} drums={pc.Drums.Diffs[3].Count} notes (expert)");
            var vo = pc.Vocals;
            if (vo.Any)
                Plugin.L.LogInfo($"[{song.Name}] vocals{(vo.FromLyricsOnly ? " (talkies from .chart lyrics)" : "")}: {vo.Notes} notes in {vo.Syllables} syllables ({vo.Talkies} talkie, {vo.Slides} slide), {vo.Claps} percussion, {vo.Phrases.Count} phrases, {vo.Lyrics.Count} lyrics, {vo.Spline.Count} spline points, written={GameChart.VocalsFilled}");
        }
        catch (Exception e)
        {
            Plugin.L.LogError($"[{song.Name}] chart failed: {e}");
            __result = null;
        }
        return false;
    }

    /// <summary>Chart options from the song's song.ini and the [Parts] settings (shared by chart and count-in).</summary>
    internal static ChartOptions OptionsFor(CustomSong song)
    {
        var slots = PartChoice.For(song);
        return new ChartOptions
        {
            Lead = slots.Lead, BassSlot = slots.Bass, Pad = slots.Pad,
            ProDrums = song.IniBool("pro_drums"),
            FiveLaneDrums = song.IniBool("five_lane_drums") == true,
            EighthNoteHopo = song.IniBool("eighthnote_hopo") == true,
            HopoThresholdTicks = song.IniLong("hopo_frequency", -1),
            SustainCutoffTicks = song.IniLong("sustain_cutoff_threshold", -1),
            Vocals = !(song.Ini.ContainsKey("diff_vocals") && song.DiffVocals < 0),
            LyricsAsTalkies = SongLibrary.ChartLyricsAsTalkies,
        };
    }

    /// <summary>Count-in click times per song id, filled when the chart loads (the audio may load first: see <see cref="ClicksFor"/>).</summary>
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, List<(long Us, bool Accent)>> CountInClicks = new();

    internal static List<(long Us, bool Accent)> ClicksFor(CustomSong song) =>
        CountInClicks.GetOrAdd(song.Id, _ => CountIn.Clicks(ChartProcessor.Process(SongLibrary.ReadChart(song), OptionsFor(song))));

    static void ChartPostfix(GChart __result) => VenueProbe.LastChart = __result;

    static bool AudioPrefix(object __instance, ref SongAudio __result)
    {
        var song = CustomSongs.Get(SongId(__instance));
        if (song == null) return true;
        try
        {
            float speed = (float)(__instance.GetType().GetProperty("speed")?.GetValue(__instance) ?? 1f);
            var excluded = new HashSet<Library.Stem>();
            if (__instance.GetType().GetProperty("excludedStems")?.GetValue(__instance) is IEnumerable<RebirthCommon.Info.SongStem> ex)
                foreach (var s in ex) if ((int)s <= 8) excluded.Add((Library.Stem)(int)s);
            __result = CustomAudio.Load(song, speed, excluded);
        }
        catch (Exception e)
        {
            Plugin.L.LogError($"[{song.Name}] audio failed: {e}");
            __result = null;
        }
        return false;
    }

    static bool LipSyncPrefix(object __instance, ref LipSyncData __result)
    {
        var song = CustomSongs.Get(SongId(__instance));
        if (song == null) return true;
        __result = null;
        if (_lipSyncSongId == song.Id) _lipSyncSongId = null;
        if (!GenerateLipSync || !song.HasVocals) return false;
        try
        {
            var m = SongLibrary.ReadChart(song);
            m.BuildTempoMap();
            var keys = LipSyncGenerator.Generate(m, m.LeadVocalPart);
            if (keys.Count == 0) return false;
            __result = GameLipSync.Build(keys);
            _lipSyncSongId = song.Id;
            Plugin.L.LogInfo($"[{song.Name}] lip sync generated: {keys.Count} keys");
        }
        catch (Exception e)
        {
            __result = null;
            Plugin.L.LogWarning($"[{song.Name}] lip sync not generated (mouth stays still): {e.Message}");
        }
        return false;
    }
}
