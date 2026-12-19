using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;

namespace BackstagePass;

// Phase-2 probe: dump the in-memory layout of one loaded chart so our converter
// can reproduce the same conventions (sustain linking, beat lines, tempo units...).
internal static class Probe
{
    public static void PatchAll(Harmony h)
    {
        var ext = AccessTools.TypeByName("RebirthClient.Common.Helpers.SongEntryExtensions");
        foreach (var nt in ext.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
        {
            foreach (var m in nt.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                Plugin.L.LogInfo($"closure {nt.Name}.{m.Name} -> {m.ReturnType.Name}");
                if (m.Name.Contains("LoadChart") && m.ReturnType.Name == "Chart")
                {
                    h.Patch(m, postfix: new HarmonyMethod(typeof(Probe), nameof(ChartPostfix)));
                    Plugin.L.LogInfo("  patched (postfix)");
                }
            }
        }
    }

    static bool _dumped;

    static void ChartPostfix(object __instance, object __result)
    {
        if (_dumped || __result == null) return;
        _dumped = true;
        try
        {
            var song = __instance.GetType().GetProperty("song")?.GetValue(__instance);
            var id = song?.GetType().GetProperty("Id")?.GetValue(song)?.ToString() ?? "unknown";
            var sb = new StringBuilder();
            Dump(sb, __result);
            File.WriteAllText(Path.Combine(Plugin.ProbeDir, $"chart_{id}.txt"), sb.ToString());
            Plugin.L.LogInfo($"dumped chart for {id}");
        }
        catch (Exception e) { Plugin.L.LogError("ChartPostfix: " + e); }
    }

    static object P(object o, string name) => o?.GetType().GetProperty(name)?.GetValue(o);

    static unsafe IntPtr Ptr(object o) => o switch
    {
        null => IntPtr.Zero,
        IntPtr ip => ip,
        Pointer => (IntPtr)Pointer.Unbox(o),
        _ => IntPtr.Zero,
    };

    static unsafe void Dump(StringBuilder sb, object chart)
    {
        sb.AppendLine($"Chart type {chart.GetType()}");
        sb.AppendLine("Chart props: " + string.Join(", ", chart.GetType().GetProperties().Select(p => p.Name + ":" + p.PropertyType.Name)));
        try { sb.AppendLine($"EndTime={P(chart.GetType().GetMethod("GetEndTime").Invoke(chart, null), "Value")} NoteEndTime={P(chart.GetType().GetMethod("GetNoteEndTime").Invoke(chart, null), "Value")}"); } catch (Exception e) { sb.AppendLine("endtime err " + e.Message); }

        var sync = P(chart, "SyncTrack");
        sb.AppendLine($"Resolution={P(sync, "Resolution")}");
        DumpList(sb, "TempoMarkers (long tick, Tempo{usPerQuarter, posUs})", P(sync, "TempoMarkers"), 3, 12);
        DumpList(sb, "TimeSigs (long tick, TimeSig{num,denExp,clocks,32nds,pad..., posMeasureTicks})", P(sync, "TimeSigs"), 0, 12, bytesHead: 24);
        var beats = P(chart, "BeatMap");
        DumpList(sb, "BeatMap.AllBeats (us, type int)", P(beats, "AllBeats"), 2, 24);
        DumpList(sb, "BeatMap.Measure (us)", P(beats, "Measure"), 1, 8);
        DumpList(sb, "BeatMap.Strong (us)", P(beats, "Strong"), 1, 8);
        var sections = P(chart, "Sections");
        sb.AppendLine($"Sections type {sections?.GetType()} count={P(sections, "Count")}");

        foreach (var trackName in new[] { "FiveFretGuitar", "FiveFretRhythm" })
        {
            var track = P(chart, trackName);
            sb.AppendLine($"\n=== {trackName} type {track?.GetType()}");
            if (track == null) continue;
            DumpList(sb, "Powers (startUs,endUs)", P(track, "Powers"), 2, 8);
            DumpList(sb, "Solos", P(track, "Solos"), 2, 8);
            DumpList(sb, "FretPositions", P(track, "FretPositions"), 0, 4, bytesHead: 16);
            DumpList(sb, "ActiveInstrumentEvents", P(track, "ActiveInstrumentEvents"), 0, 8, bytesHead: 16);
            foreach (var diff in new[] { "Expert", "Easy" })
            {
                var d = P(track, diff);
                sb.AppendLine($"-- {diff}");
                DumpTimed(sb, "Notes (GuitarNote: mask,count,style,susCount,susIndex:int)", P(d, "Notes"), 40);
                DumpTimed(sb, "Sustains (GuitarSustain: mask,count,leniency)", P(d, "Sustains"), 40);
            }
        }

        var drums = P(chart, "FourLaneDrums");
        sb.AppendLine($"\n=== FourLaneDrums type {drums?.GetType()} Legacy={P(drums, "Legacy")}");
        if (drums != null)
        {
            DumpList(sb, "Powers", P(drums, "Powers"), 2, 6);
            DumpList(sb, "Activations", P(drums, "Activations"), 2, 6);
            DumpList(sb, "Expert notes (ChartTime{ticks,us}, DrumNote{lanes,dyn,flags})", P(drums, "Expert"), 2, 40, bytesHead: 24);
        }
    }

    static unsafe void DumpList(StringBuilder sb, string label, object list, int longsPerElem, int max, int bytesHead = 0)
    {
        if (list == null) { sb.AppendLine($"{label}: null"); return; }
        int count = Convert.ToInt32(P(list, "Count"));
        int bytes = Convert.ToInt32(P(list, "CountInBytes") ?? 0);
        var data = Ptr(P(list, "Data"));
        int elem = count > 0 ? bytes / count : 0;
        sb.AppendLine($"{label}: count={count} elemSize={elem} type={list.GetType().Name}");
        for (int i = 0; i < Math.Min(count, max); i++)
        {
            byte* e = (byte*)data + (long)i * elem;
            var parts = new StringBuilder();
            for (int k = 0; k < Math.Min(longsPerElem, elem / 8); k++) parts.Append(((long*)e)[k]).Append(' ');
            if (bytesHead > 0) { parts.Append(" | bytes:"); for (int b = 0; b < Math.Min(bytesHead, elem); b++) parts.Append(' ').Append(e[b].ToString("X2")); }
            sb.AppendLine($"  [{i}] {parts}");
        }
    }

    static unsafe void DumpTimed(StringBuilder sb, string label, object coll, int max)
    {
        if (coll == null) { sb.AppendLine($"{label}: null"); return; }
        int len = Convert.ToInt32(P(coll, "Length"));
        int total = Convert.ToInt32(P(coll, "TotalBytes"));
        var ticks = (long*)Ptr(P(coll, "Ticks"));
        var us = (long*)Ptr(P(coll, "Microseconds"));
        var el = (byte*)Ptr(P(coll, "Elements"));
        int elemSize = len > 0 ? total / len - 16 : 0;
        sb.AppendLine($"{label}: length={len} totalBytes={total} elemSize~{elemSize} ticksPtr={(long)ticks:X} usPtr={(long)us:X} elPtr={(long)el:X}");
        for (int i = 0; i < Math.Min(len, max); i++)
        {
            var b = new StringBuilder();
            for (int k = 0; k < Math.Max(elemSize, 0); k++) b.Append(el[(long)i * elemSize + k].ToString("X2")).Append(' ');
            sb.AppendLine($"  [{i}] tick={ticks[i]} us={us[i]} el={b}");
        }
    }
}
