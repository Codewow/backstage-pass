using System.Collections.Generic;
using System.Linq;
using BackstagePass.Charts;

namespace BackstagePass.Library;

/// <summary>Which chart part each of the game's 5-fret slots plays, after fallbacks.</summary>
public readonly record struct SlotParts(PartSource Lead, PartSource Bass, PartSource Pad);

/// <summary>
/// One place that decides which song part feeds the lead-guitar, bass/rhythm and 5-lane gamepad slots,
/// so the chart, the song-list intensities and the audio routing always agree.
/// Settings come from the config (GuitarChartFrom / BassChartFrom / GamepadChartFrom).
/// </summary>
public static class PartChoice
{
    public static PartSource LeadSetting = PartSource.Guitar;
    public static PartSource BassSetting = PartSource.Bass;
    public static PartSource PadSetting = PartSource.Guitar;

    public static SlotParts For(CustomSong s) => For(s.HasGuitar, s.HasBass, s.HasKeys);

    public static SlotParts For(bool hasGuitar, bool hasBass, bool hasKeys)
    {
        bool Has(PartSource p) => p switch
        {
            PartSource.Guitar => hasGuitar, PartSource.Bass => hasBass, PartSource.Keys => hasKeys, _ => false,
        };
        // A slot plays the chosen part if the song has it, else its own part, else keys as a filler
        // (never the same part as the lead slot, so one part isn't played twice).
        PartSource Pick(PartSource want, PartSource natural, PartSource? exclude)
        {
            foreach (var p in new[] { want, natural, PartSource.Keys })
                if (p != PartSource.Off && Has(p) && p != exclude) return p;
            return natural;
        }
        var lead = Pick(LeadSetting, PartSource.Guitar, null);
        var bass = Pick(BassSetting, PartSource.Bass, lead);
        var pad = PadSetting == PartSource.Off ? PartSource.Off
            : new[] { PadSetting, PartSource.Guitar, PartSource.Bass, PartSource.Keys }.FirstOrDefault(Has, PartSource.Off);
        return new SlotParts(lead, bass, pad);
    }

    public static int Difficulty(CustomSong s, PartSource p) => p switch
    {
        PartSource.Guitar => s.DiffGuitar, PartSource.Bass => s.DiffBass, PartSource.Keys => s.DiffKeys, _ => -1,
    };

    public static bool Has(CustomSong s, PartSource p) => p switch
    {
        PartSource.Guitar => s.HasGuitar, PartSource.Bass => s.HasBass, PartSource.Keys => s.HasKeys, _ => false,
    };

    /// <summary>
    /// Audio stems re-routed so each slot's game audio channel carries the audio of the part it plays
    /// (missing notes then mutes the right instrument). Stems moved out of a slot take the freed channel.
    /// </summary>
    public static Dictionary<Stem, List<string>> RouteStems(CustomSong s, SlotParts parts)
    {
        var orig = s.Stems;
        Stem bassKey = orig.ContainsKey(Stem.Bass) || !orig.ContainsKey(Stem.Rhythm) ? Stem.Bass : Stem.Rhythm;
        Stem StemOf(PartSource p) => p switch { PartSource.Bass => bassKey, PartSource.Keys => Stem.Keys, _ => Stem.Guitar };

        var assign = new Dictionary<Stem, Stem> { [Stem.Guitar] = StemOf(parts.Lead), [bassKey] = StemOf(parts.Bass) };
        if (assign.All(kv => kv.Key == kv.Value)) return orig;

        var res = new Dictionary<Stem, List<string>>(orig);
        foreach (var (slot, src) in assign)
            if (orig.TryGetValue(src, out var f)) res[slot] = f; else res.Remove(slot);
        var used = new HashSet<Stem>(assign.Values);
        var freed = assign.Values.Where(v => !assign.ContainsKey(v)).Distinct().ToList();   // channels whose audio moved into a slot
        var displaced = assign.Keys.Where(k => !used.Contains(k)).ToList();                // slot audio that is no longer used by its slot
        foreach (var ch in freed) res.Remove(ch);
        for (int i = 0; i < freed.Count && i < displaced.Count; i++)
            if (orig.TryGetValue(displaced[i], out var f)) res[freed[i]] = f;
        return res;
    }
}
