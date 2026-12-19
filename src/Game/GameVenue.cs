using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using BackstagePass.Library;
using GChart = RebirthCommon.Parsing.Chart;

namespace BackstagePass.Game;

/// <summary>Writes a <see cref="VenueShow"/> into the game chart's VenueTrack.</summary>
internal static unsafe class GameVenue
{
    public static void Apply(GChart chart, VenueShow show)
    {
        if (show.IsEmpty) return;
        var v = chart.Venue;

        // NativeList<(Microseconds, enum)>: 16-byte elements { long us; int value; pad }
        FillEnum(v.Moods, show.Moods);
        FillEnum(v.Spotlights, show.Spotlights);
        FillEnum(v.SingAlongs, show.SingAlongs);
        FillEnum(v.PerformerPriorities, show.Priorities);
        FillEnum(v.PerformerAvoidances, show.Avoidances);

        // ManagedList<(Microseconds, string[])>
        FillStrings(v.Lighting, show.Lighting);
        FillStrings(v.CameraCuts, show.CameraCuts);
        FillStrings(v.VenueTriggers, show.Triggers);
    }

    static void FillEnum(object list, List<(long Us, int Flags)> src) =>
        GameChart.FillList(list, 16, src.Count, (p, i) =>
        {
            *(long*)p = src[i].Us;
            *(int*)(p + 8) = src[i].Flags;
        });

    /// <summary>
    /// Raw fill of a ManagedList&lt;(Microseconds, string[])&gt;: the Capacity setter allocates a correctly
    /// typed backing array; elements are { long us; string[] cues } (16 bytes) written with GC write barriers.
    /// </summary>
    static void FillStrings(object list, List<(long Us, string[] Cues)> src)
    {
        var t = list.GetType();
        t.GetMethod("Clear").Invoke(list, null);
        if (src.Count == 0) return;
        t.GetProperty("Capacity").SetValue(list, src.Count);

        var obj = ((Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase)list).Pointer;
        IntPtr buffer = *(IntPtr*)((byte*)obj + 0x10);
        if (buffer == IntPtr.Zero) throw new InvalidOperationException("ManagedList buffer not allocated");
        long length = *(long*)((byte*)buffer + 0x18);
        if (length < src.Count) throw new InvalidOperationException($"ManagedList capacity {length} < {src.Count}");

        byte* elems = (byte*)buffer + 0x20;
        for (int i = 0; i < src.Count; i++)
        {
            var arr = new Il2CppStringArray(src[i].Cues);
            byte* e = elems + i * 16;
            *(long*)e = src[i].Us;
            IL2CPP.il2cpp_gc_wbarrier_set_field(buffer, (IntPtr)(e + 8), arr.Pointer);
        }
        t.GetProperty("Count").SetValue(list, src.Count);
        int count = (int)t.GetProperty("Count").GetValue(list);
        if (count != src.Count) throw new InvalidOperationException("ManagedList count did not stick");
    }
}
