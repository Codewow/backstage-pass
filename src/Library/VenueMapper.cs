using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BackstagePass.Charts;

namespace BackstagePass.Library;

/// <summary>A venue show in game terms (µs timestamps). Values match the game's enums.</summary>
public sealed class VenueShow
{
    public readonly List<(long Us, string[] Cues)> Lighting = new();
    public readonly List<(long Us, int Mood)> Moods = new();            // Light 0, Excited 1, Neutral 2, Powerful 3, Serious 4, Heavy 5
    public readonly List<(long Us, string[] Cues)> CameraCuts = new();
    public readonly List<(long Us, string[] Cues)> Triggers = new();
    public readonly List<(long Us, int Flags)> Spotlights = new();      // PerformerLocationFlag
    public readonly List<(long Us, int Flags)> SingAlongs = new();
    public readonly List<(long Us, int Flags)> Priorities = new();      // PerformerKindFlag
    public readonly List<(long Us, int Flags)> Avoidances = new();
    public string Source = "none";
    public bool IsEmpty => Lighting.Count + Moods.Count + CameraCuts.Count + Triggers.Count + Spotlights.Count + SingAlongs.Count + Priorities.Count + Avoidances.Count == 0;
}

/// <summary>
/// Builds a venue show for a Clone Hero song:
///   1. backstage_venue.json sidecar (in-game venue builder; legacy name backstage_venue.json) if present - used as-is;
///   2. otherwise the chart's own Rock Band/Clone Hero venue cues ([lighting (chorus)], camera directions) mapped
///      onto the game's palette names (Arena: neutral/pop/metal verse+chorus, warm/cool, strobes, off, ...);
///   3. moods (and lighting when the chart has none) generated from section names.
/// </summary>
public static class VenueMapper
{
    public const string SidecarName = "backstage_venue.json";
    public const string LegacySidecarName = "backstage_venue.json";
    public const int Light = 0, Excited = 1, Neutral = 2, Powerful = 3, Serious = 4, Heavy = 5;
    const int Guitarist = 1, Bassist = 2, Drummer = 4, Vocalist = 8, All = 15;

    public static VenueShow Build(ChartModel m, CustomSong song)
    {
        var side = Path.Combine(song.Folder, SidecarName);
        if (!File.Exists(side)) side = Path.Combine(song.Folder, LegacySidecarName);
        if (File.Exists(side))
        {
            var show = ReadSidecar(side);
            show.Source = Path.GetFileName(side);
            return show;
        }

        var result = new VenueShow();
        string style = Style(song.Genre);
        int lastMood = -1;
        string lastCue = null;

        // ---- chart venue cues ----
        foreach (var (tick, text) in m.VenueText)
        {
            long us = m.TickToUs(tick);
            var t = text.Trim().ToLowerInvariant();
            if (t.StartsWith("lighting"))
            {
                var key = Between(t, '(', ')').Trim();
                var cue = MapLighting(key, style);
                if (cue != null && cue != lastCue) { result.Lighting.Add((us, new[] { cue })); lastCue = cue; }
            }
            else if (t.StartsWith("verse") || t.StartsWith("chorus"))   // some charts use bare [verse]/[chorus]
            {
                var cue = MapLighting(t.StartsWith("verse") ? "verse" : "chorus", style);
                if (cue != lastCue) { result.Lighting.Add((us, new[] { cue })); lastCue = cue; }
            }
            else if (CameraFocus(t) is int focus)
            {
                AddFlag(result.Priorities, us, focus);
                result.CameraCuts.Add((us, Array.Empty<string>()));
            }
        }

        // ---- sections: moods always, lighting only if the chart had none ----
        bool genLighting = result.Lighting.Count == 0;
        var sections = m.Sections.Count > 0 ? m.Sections : new List<(long, string)> { (0, "verse") };
        if (sections[0].Item1 > 0) sections = new[] { (0L, "intro") }.Concat(sections).ToList();
        foreach (var (tick, name) in sections)
        {
            long us = m.TickToUs(tick);
            var kind = Classify(name);
            int mood = MoodFor(kind, style);
            if (mood != lastMood) { result.Moods.Add((us, mood)); lastMood = mood; }
            if (genLighting)
            {
                var cue = SectionLighting(kind, style, result.Lighting.Count);
                if (cue != lastCue) { result.Lighting.Add((us, new[] { cue })); lastCue = cue; }
            }
        }
        // ---- camera cuts: the game never cuts without them. Chart directions were added above;
        //      otherwise cut every 8 beats and at each section start. ----
        if (result.CameraCuts.Count == 0)
        {
            var cutTicks = new SortedSet<long>();
            long step = 8L * m.Resolution;
            for (long t = 0; t <= m.LastTick; t += step) cutTicks.Add(t);
            foreach (var (tick, _) in m.Sections) cutTicks.Add(tick);
            long lastUs = long.MinValue;
            foreach (var tick in cutTicks)
            {
                long us = m.TickToUs(tick);
                if (us - lastUs < 1_500_000) continue;   // no cuts closer than 1.5 s
                result.CameraCuts.Add((us, Array.Empty<string>()));
                lastUs = us;
            }
        }
        result.CameraCuts.Sort((a, b) => a.Us.CompareTo(b.Us));

        result.Source = genLighting ? "sections" : "chart venue + sections";
        return result;
    }

    // ---------- mapping tables ----------

    static string Style(string genre)
    {
        var g = (genre ?? "").ToLowerInvariant();
        if (g.Contains("metal") || g.Contains("thrash") || g.Contains("hardcore") || g.Contains("djent") || g.Contains("grindcore") || g.Contains("industrial")) return "metal";
        if (g.Contains("pop") || g.Contains("dance") || g.Contains("disco") || g.Contains("electr") || g.Contains("funk") || g.Contains("r&b") || g.Contains("soul")) return "pop";
        return "neutral";
    }

    static string Verse(string style) => style == "neutral" ? "neutral_Verse" : style + "_verse";
    static string Chorus(string style) => style + "_chorus";

    /// <summary>Rock Band / Clone Hero lighting keyword -> the game palette name (Arena names).</summary>
    public static string MapLighting(string key, string style)
    {
        switch (key)
        {
            case "": case "default": case "intro": return "neutral";
            case "verse": return Verse(style);
            case "chorus": return Chorus(style);
            case "manual_cool": case "color2": case "colro2": return "cool_1";
            case "manual_warm": case "color1": return "warm_1";
            case "blackout": return "off";
            case "strobe": return "strobe_eighth";
            case "flare": case "flash": return "bright";
            case "chase": return "warm_blend";
            case "loop_cool": case "searchlights": case "sweep": return "cool_blend";
            case "loop_warm": return "warm_blend";
            case "dischord": return "dissonant_1";
            case "harmony": return "harmonious_1";
            case "frenzy": case "bre": return "crazy";
            case "strobe_slow": return "strobe_quarter";
            case "strobe_fast": return "strobe_eighth";
            case "blackout_slow": case "blackout_fast": case "blackout_spot": return "off";
            case "silhouettes": case "silhouettes_spot": return "cool_2";
            case "stomp": return "warm_2";
            case "flare_slow": case "flare_fast": return "bright";
            default: return null;   // first/next/prev keyframe controls and unknown cues: keep current palette
        }
    }

    enum Kind { Intro, Verse, PreChorus, Chorus, Solo, Bridge, Breakdown, Outro, Other }

    static Kind Classify(string name)
    {
        var n = (name ?? "").ToLowerInvariant();
        if (n.Contains("pre-chorus") || n.Contains("prechorus") || n.Contains("pre chorus") || n.Contains("build")) return Kind.PreChorus;
        if (n.Contains("chorus") || n.Contains("refrain") || n.Contains("hook")) return Kind.Chorus;
        if (n.Contains("solo") || n.Contains("lead")) return Kind.Solo;
        if (n.Contains("breakdown")) return Kind.Breakdown;
        if (n.Contains("bridge") || n.Contains("interlude") || n.Contains("break")) return Kind.Bridge;
        if (n.Contains("intro") || n.Contains("start")) return Kind.Intro;
        if (n.Contains("outro") || n.Contains("ending") || n.Contains("end") || n.Contains("coda")) return Kind.Outro;
        if (n.Contains("verse")) return Kind.Verse;
        return Kind.Other;
    }

    static int MoodFor(Kind k, string style) => k switch
    {
        Kind.Intro or Kind.Outro => Light,
        Kind.Verse or Kind.Other => style == "metal" ? Heavy : Neutral,
        Kind.PreChorus => Excited,
        Kind.Chorus => style == "metal" ? Powerful : Excited,
        Kind.Solo => Powerful,
        Kind.Bridge => Serious,
        Kind.Breakdown => style == "metal" ? Heavy : Serious,
        _ => Neutral,
    };

    static string SectionLighting(Kind k, string style, int n) => k switch
    {
        Kind.Intro => "neutral",
        Kind.Verse => Verse(style),
        Kind.PreChorus => "warm_blend",
        Kind.Chorus => Chorus(style),
        Kind.Solo => style == "metal" ? "crazy" : "bright",
        Kind.Bridge => "cool_blend",
        Kind.Breakdown => style == "metal" ? "strobe_eighth" : "dissonant_1",
        Kind.Outro => "warm_blend",
        _ => n % 2 == 0 ? "warm_1" : "cool_1",
    };

    /// <summary>Rock Band camera directions -> which performers to prioritise (PerformerKindFlag).</summary>
    static int? CameraFocus(string t)
    {
        if (t.StartsWith("coop_"))
        {
            var part = t.Substring(5).Split('_')[0];
            if (part == "all" || part == "front") return All;
            int f = 0;
            foreach (var c in part)
                f |= c switch { 'g' => Guitarist, 'b' => Bassist, 'd' => Drummer, 'v' => Vocalist, _ => 0 };
            return f == 0 ? null : f;
        }
        if (t.StartsWith("directed_"))
        {
            if (t.Contains("guitar") || t.Contains("_gtr")) return Guitarist;
            if (t.Contains("bass")) return Bassist;
            if (t.Contains("drum")) return Drummer;
            if (t.Contains("vocal") || t.Contains("_vox")) return Vocalist;
            if (t.Contains("all") || t.Contains("crowd") || t.Contains("stagedive")) return All;
        }
        return null;
    }

    static void AddFlag(List<(long Us, int Flags)> list, long us, int f)
    {
        if (list.Count > 0 && list[^1].Flags == f) return;
        list.Add((us, f));
    }

    static string Between(string s, char a, char b)
    {
        int i = s.IndexOf(a), j = s.LastIndexOf(b);
        return i >= 0 && j > i ? s.Substring(i + 1, j - i - 1) : "";
    }

    // ---------- sidecar ----------

    static readonly Dictionary<string, int> MoodNames = new(StringComparer.OrdinalIgnoreCase)
        { ["Light"] = Light, ["Excited"] = Excited, ["Neutral"] = Neutral, ["Powerful"] = Powerful, ["Serious"] = Serious, ["Heavy"] = Heavy };
    static readonly Dictionary<string, int> LocationNames = new(StringComparer.OrdinalIgnoreCase)
        { ["StageFront"] = 1, ["StageLeft"] = 2, ["StageRight"] = 4, ["StageRear"] = 8 };
    static readonly Dictionary<string, int> PerformerNames = new(StringComparer.OrdinalIgnoreCase)
        { ["Guitarist"] = Guitarist, ["Bassist"] = Bassist, ["Drummer"] = Drummer, ["Vocalist"] = Vocalist, ["All"] = All };

    public static VenueShow ReadSidecar(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(path), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var root = doc.RootElement;
        var s = new VenueShow();
        Strings(root, "lighting", "cues", s.Lighting);
        Strings(root, "cameraCuts", "cues", s.CameraCuts, allowEmpty: true);
        Strings(root, "triggers", "cues", s.Triggers);
        if (root.TryGetProperty("moods", out var moods))
            foreach (var e in moods.EnumerateArray())
                if (MoodNames.TryGetValue(e.GetProperty("mood").GetString() ?? "", out var mv)) s.Moods.Add((Us(e), mv));
        Flags(root, "spotlights", "locations", LocationNames, s.Spotlights);
        Flags(root, "singAlongs", "locations", LocationNames, s.SingAlongs);
        Flags(root, "performerPriorities", "performers", PerformerNames, s.Priorities);
        Flags(root, "performerAvoidances", "performers", PerformerNames, s.Avoidances);
        s.Lighting.Sort((a, b) => a.Us.CompareTo(b.Us)); s.CameraCuts.Sort((a, b) => a.Us.CompareTo(b.Us)); s.Triggers.Sort((a, b) => a.Us.CompareTo(b.Us));
        s.Moods.Sort((a, b) => a.Us.CompareTo(b.Us)); s.Spotlights.Sort((a, b) => a.Us.CompareTo(b.Us)); s.SingAlongs.Sort((a, b) => a.Us.CompareTo(b.Us));
        s.Priorities.Sort((a, b) => a.Us.CompareTo(b.Us)); s.Avoidances.Sort((a, b) => a.Us.CompareTo(b.Us));
        return s;
    }

    static long Us(JsonElement e) => (long)(e.GetProperty("timeMs").GetDouble() * 1000);

    // The game cuts the camera only on events whose cue list is EMPTY (non-empty camera cues are skipped),
    // while an empty lighting cue list would crash it - so only camera cuts may be empty.
    static void Strings(JsonElement root, string name, string field, List<(long, string[])> into, bool allowEmpty = false)
    {
        if (!root.TryGetProperty(name, out var arr)) return;
        foreach (var e in arr.EnumerateArray())
        {
            var list = e.TryGetProperty(field, out var cues) && cues.ValueKind == JsonValueKind.Array
                ? cues.EnumerateArray().Select(c => c.GetString()).Where(c => !string.IsNullOrWhiteSpace(c)).ToArray()
                : Array.Empty<string>();
            if (list.Length > 0 || allowEmpty) into.Add((Us(e), list));
        }
    }

    static void Flags(JsonElement root, string name, string field, Dictionary<string, int> names, List<(long, int)> into)
    {
        if (!root.TryGetProperty(name, out var arr)) return;
        foreach (var e in arr.EnumerateArray())
        {
            int f = 0;
            if (e.TryGetProperty(field, out var vals))
                foreach (var v in vals.EnumerateArray())
                    if (names.TryGetValue(v.GetString() ?? "", out var bit)) f |= bit;
            into.Add((Us(e), f));
        }
    }
}
