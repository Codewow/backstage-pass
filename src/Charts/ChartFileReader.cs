using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace BackstagePass.Charts;

/// <summary>Reads Moonscraper / Clone Hero .chart files.</summary>
public static class ChartFileReader
{
    public static ChartModel Read(string path)
    {
        var m = new ChartModel { IsMidi = false };
        string section = null;
        long phraseOpen = -1;
        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("[")) { section = line.Trim('[', ']'); continue; }
            if (line == "{" || line == "}") continue;
            int eq = line.IndexOf('=');
            if (eq < 0) continue;
            var key = line.Substring(0, eq).Trim();
            var val = line.Substring(eq + 1).Trim();

            if (section == "Song")
            {
                if (key == "Resolution" && long.TryParse(val, out var r)) m.Resolution = r;
                continue;
            }
            if (!long.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tick)) continue;
            if (tick > m.LastTick) m.LastTick = tick;
            var parts = val.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;

            if (section == "SyncTrack")
            {
                if (parts[0] == "B" && parts.Length > 1 && long.TryParse(parts[1], out var milliBpm) && milliBpm > 0)
                    m.Tempos.Add((tick, (long)Math.Round(60_000_000_000.0 / milliBpm)));
                else if (parts[0] == "TS" && parts.Length > 1 && int.TryParse(parts[1], out var num))
                    m.TimeSigs.Add((tick, num, parts.Length > 2 && int.TryParse(parts[2], out var de) ? de : 2));
                continue;
            }
            if (section == "Events")
            {
                if (parts[0] == "E")
                {
                    var text = val.Substring(1).Trim().Trim('"');
                    if (text.StartsWith("section ", StringComparison.OrdinalIgnoreCase)) m.Sections.Add((tick, text.Substring(8).Trim()));
                    else if (text.StartsWith("lighting", StringComparison.OrdinalIgnoreCase)) m.VenueText.Add((tick, text.Trim('[', ']')));
                    // Lyrics (no pitches in .chart files): "lyric xxx", phrase_start / phrase_end.
                    else if (text.StartsWith("lyric ", StringComparison.OrdinalIgnoreCase))
                    {
                        var ly = text.Substring(6).Trim();
                        if (ly.Length > 0) m.Vocals.Lyrics.Add((tick, ly));
                    }
                    else if (text.Equals("phrase_start", StringComparison.OrdinalIgnoreCase))
                    {
                        if (phraseOpen >= 0 && tick > phraseOpen) m.Vocals.Phrases.Add((phraseOpen, tick));
                        phraseOpen = tick;
                    }
                    else if (text.Equals("phrase_end", StringComparison.OrdinalIgnoreCase))
                    {
                        if (phraseOpen >= 0 && tick > phraseOpen) m.Vocals.Phrases.Add((phraseOpen, tick));
                        phraseOpen = -1;
                    }
                }
                continue;
            }
            if (section == null) continue;

            int diff = section.StartsWith("Expert") ? 3 : section.StartsWith("Hard") ? 2 : section.StartsWith("Medium") ? 1 : section.StartsWith("Easy") ? 0 : -1;
            if (diff < 0) continue;
            string inst = section.Substring(((Diff)diff).ToString().Length);

            if (inst == "Drums") ReadDrumLine(m.Drums, diff, tick, parts);
            else
            {
                GuitarPart g = inst switch
                {
                    "Single" => m.Guitar,
                    "DoubleBass" => m.Bass,
                    "DoubleRhythm" => m.Rhythm,
                    "Keyboard" => m.Keys,
                    _ => null,
                };
                if (g != null) ReadGuitarLine(g, diff, tick, parts);
            }
        }
        m.Drums.FromChartFile = true;
        // An unterminated phrase runs to the last lyric after it (+ one beat).
        if (phraseOpen >= 0 && m.Vocals.Lyrics.Count > 0 && m.Vocals.Lyrics[^1].Tick >= phraseOpen)
            m.Vocals.Phrases.Add((phraseOpen, m.Vocals.Lyrics[^1].Tick + Math.Max(1, m.Resolution)));
        m.Normalize();
        return m;
    }

    static void ReadGuitarLine(GuitarPart g, int diff, long tick, string[] p)
    {
        if (p[0] == "N" && p.Length >= 3 && int.TryParse(p[1], out var n) && long.TryParse(p[2], out var len))
        {
            if (n >= 0 && n <= 4) g.Frets[diff].Add(new RawFret { Tick = tick, Length = len, Lane = n + 1 });
            else if (n == 7) g.Frets[diff].Add(new RawFret { Tick = tick, Length = len, Lane = 0 });
            else if (n == 5) g.FlipAt[diff].Add(tick);
            else if (n == 6) g.TapAt[diff].Add(tick);
        }
        else if (p[0] == "S" && p.Length >= 3 && p[1] == "2" && long.TryParse(p[2], out var spLen))
        {
            if (diff == 3) g.StarPower.Add((tick, tick + spLen));
        }
        else if (p[0] == "E" && p.Length >= 2 && diff == 3)
        {
            if (p[1] == "solo") g.Solos.Add((tick, long.MaxValue));
            else if (p[1] == "soloend" && g.Solos.Count > 0) { var s = g.Solos[^1]; g.Solos[^1] = (s.Start, tick); }
        }
    }

    static void ReadDrumLine(DrumPart d, int diff, long tick, string[] p)
    {
        if (p[0] == "N" && p.Length >= 3 && int.TryParse(p[1], out var n))
        {
            if (n >= 0 && n <= 5)
            {
                if (n == 5) d.FiveLane = true;
                d.Hits[diff].Add(new RawDrum { Tick = tick, Pad = n });
            }
            else if (n == 32) d.Hits[diff].Add(new RawDrum { Tick = tick, Pad = 0, DoubleKick = true });
            else if (n == 66) d.CymY[diff].Add(tick);
            else if (n == 67) d.CymB[diff].Add(tick);
            else if (n == 68) d.CymG[diff].Add(tick);
            else if (n == 109) d.Flams.Add((tick, tick + 1));
        }
        else if (p[0] == "S" && p.Length >= 3 && long.TryParse(p[2], out var len) && diff == 3)
        {
            if (p[1] == "2") d.StarPower.Add((tick, tick + len));
            else if (p[1] == "64") d.Fills.Add((tick, tick + Math.Max(len, 1)));
        }
        else if (p[0] == "E" && p.Length >= 2 && diff == 3)
        {
            if (p[1] == "solo") d.Solos.Add((tick, long.MaxValue));
            else if (p[1] == "soloend" && d.Solos.Count > 0) { var s = d.Solos[^1]; d.Solos[^1] = (s.Start, tick); }
        }
    }
}
