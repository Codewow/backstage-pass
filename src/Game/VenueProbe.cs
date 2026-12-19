using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using HarmonyLib;
using Il2CppInterop.Runtime;
using GChart = RebirthCommon.Parsing.Chart;

namespace BackstagePass.Game;

/// <summary>
/// Records the venue lighting vocabulary at runtime (palette names, camera names, and the distinct
/// cue strings / moods charts use) into BepInEx/probe/venue_vocab.json. Names only - no timings or notes.
/// This is what Clone Hero venue cues get mapped onto.
/// </summary>
internal static class VenueProbe
{
    public static GChart LastChart;
    static readonly object Gate = new();
    static string PathOut => Path.Combine(BepInEx.Paths.BepInExRootPath, "probe", "venue_vocab.json");

    class Vocab
    {
        public SortedDictionary<string, SortedSet<string>> PalettesByVenue { get; set; } = new();
        public SortedDictionary<string, SortedSet<string>> CamerasByVenue { get; set; } = new();
        public SortedSet<string> LightingCues { get; set; } = new();
        public SortedSet<string> CameraCutCues { get; set; } = new();
        public SortedSet<string> TriggerCues { get; set; } = new();
        public SortedSet<string> Moods { get; set; } = new();
        public SortedSet<string> Songs { get; set; } = new();
    }

    public static void Apply(Harmony h)
    {
        var t = AccessTools.TypeByName("RebirthClient.Venues.Common.Lights.VenueLightingController");
        var m = t == null ? null : AccessTools.Method(t, "ChartInitialize");
        if (m == null) { Plugin.L.LogWarning("VenueProbe: VenueLightingController.ChartInitialize not found"); return; }
        h.Patch(m, postfix: new HarmonyMethod(typeof(VenueProbe), nameof(AfterLightingInit)));
    }

    static void AfterLightingInit(RebirthClient.Venues.Common.Lights.VenueLightingController __instance)
    {
        try
        {
            Vocab v;
            lock (Gate) v = Load();
            string venue = __instance.gameObject?.scene.name ?? "?";

            var pals = v.PalettesByVenue.TryGetValue(venue, out var ps) ? ps : v.PalettesByVenue[venue] = new SortedSet<string>();
            try { foreach (var kv in __instance._colorPalettes) pals.Add(kv.Key); }
            catch (Exception e) { Plugin.L.LogWarning("VenueProbe palettes: " + e.Message); }

            var cams = v.CamerasByVenue.TryGetValue(venue, out var cs) ? cs : v.CamerasByVenue[venue] = new SortedSet<string>();
            try
            {
                foreach (var c in UnityEngine.Object.FindObjectsOfType<RebirthClient.Venues.Common.VenueCamera>(true))
                    cams.Add($"{c.CameraType}:{c.gameObject.name}");
            }
            catch (Exception e) { Plugin.L.LogWarning("VenueProbe cameras: " + e.Message); }

            var chart = LastChart;
            if (chart != null)
            {
                var venueTrack = chart.Venue;
                ReadStringEvents(venueTrack.Lighting.Pointer, v.LightingCues);
                ReadStringEvents(venueTrack.CameraCuts.Pointer, v.CameraCutCues);
                ReadStringEvents(venueTrack.VenueTriggers.Pointer, v.TriggerCues);
                try
                {
                    var moods = venueTrack.Moods;
                    unsafe
                    {
                        byte* p = (byte*)moods.Data;
                        for (int i = 0; i < moods.Count; i++) v.Moods.Add(((RebirthCommon.Parsing.Mood)(*(int*)(p + i * 16 + 8))).ToString());
                    }
                }
                catch (Exception e) { Plugin.L.LogWarning("VenueProbe moods: " + e.Message); }
            }

            lock (Gate) Save(v);
            Plugin.L.LogInfo($"VenueProbe [{venue}]: {pals.Count} palettes, {cams.Count} cameras, {v.LightingCues.Count} lighting cues, {v.CameraCutCues.Count} camera cues, {v.TriggerCues.Count} triggers, moods {string.Join("/", v.Moods)}");
        }
        catch (Exception e) { Plugin.L.LogWarning("VenueProbe: " + e); }
    }

    /// <summary>Reads distinct strings from a ManagedList&lt;(Microseconds, string[])&gt; via raw IL2CPP memory.</summary>
    static unsafe void ReadStringEvents(IntPtr list, SortedSet<string> into)
    {
        try
        {
            if (list == IntPtr.Zero) return;
            IntPtr buffer = *(IntPtr*)((byte*)list + 0x10);
            int count = *(int*)((byte*)list + 0x1C);
            if (buffer == IntPtr.Zero || count <= 0) return;
            long max = *(long*)((byte*)buffer + 0x18);
            count = (int)Math.Min(count, max);
            byte* elems = (byte*)buffer + 0x20;
            for (int i = 0; i < count; i++)
            {
                IntPtr arr = *(IntPtr*)(elems + i * 16 + 8);
                if (arr == IntPtr.Zero) continue;
                long n = *(long*)((byte*)arr + 0x18);
                for (int j = 0; j < n && j < 64; j++)
                {
                    IntPtr s = *(IntPtr*)((byte*)arr + 0x20 + j * 8);
                    if (s != IntPtr.Zero) into.Add(IL2CPP.Il2CppStringToManaged(s));
                }
            }
        }
        catch (Exception e) { Plugin.L.LogWarning("VenueProbe read: " + e.Message); }
    }

    static Vocab Load()
    {
        try { if (File.Exists(PathOut)) return JsonSerializer.Deserialize<Vocab>(File.ReadAllText(PathOut)) ?? new Vocab(); }
        catch { }
        return new Vocab();
    }

    static void Save(Vocab v)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PathOut));
        File.WriteAllText(PathOut, JsonSerializer.Serialize(v, new JsonSerializerOptions { WriteIndented = true }));
    }
}
