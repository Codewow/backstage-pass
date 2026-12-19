using BackstagePass.Charts;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BackstagePass.Library;

/// <summary>Builds a song manifest in the same JSON schema as the game's built-in one.</summary>
public static class ManifestBuilder
{
    public static byte[] Build(IEnumerable<CustomSong> songs, ICollection<string> knownGenres)
    {
        var root = new JsonObject { ["Source"] = "Base" };
        var songsObj = new JsonObject();
        var genres = new JsonObject();
        // The game keys genres by a normalised search string, so "Post-Grunge" and "post grunge" collide.
        var canon = new Dictionary<string, string>();
        foreach (var k in knownGenres) canon.TryAdd(GenreKey(k), k);

        foreach (var s in songs)
        {
            var genreList = s.Genre.Split(new[] { '/', ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                   .Select(g => MatchGenre(g, canon)).Distinct().ToList();
            if (genreList.Count == 0) genreList.Add("Rock");
            foreach (var g in genreList)
                if (!knownGenres.Contains(g) && !genres.ContainsKey(g)) genres[g] = new JsonArray();

            var diff = new JsonObject { ["Band"] = 0 };
            var parts = PartChoice.For(s);
            JsonObject Five(PartSource p, string x, string y, string z) =>
                PartChoice.Has(s, p) ? Radar(PartChoice.Difficulty(s, p), x, y, z) : new JsonObject();
            diff["LeadGuitar"] = Five(parts.Lead, "Strumming", "Tapping", "Chording");
            diff["RhythmGuitar"] = Five(parts.Bass, "Strumming", "Tapping", "Chording");
            diff["Drums"] = s.HasDrums ? Radar(s.DiffDrums, "Beat", "Fills", "Kicks") : new JsonObject();
            diff["ProDrums"] = s.HasDrums ? Radar(s.DiffDrums, "Beat", "Fills", "Kicks") : new JsonObject();
            diff["FiveLanePad"] = Five(parts.Pad, "Sustains", "Chords", "Rhythms");
            diff["FourLanePad"] = Five(parts.Pad, "Sustains", "Chords", "Rhythms");
            // Vocals is a single (nullable) VocalsIntensityRadar, not a per-difficulty group.
            if (s.HasVocals) diff["Vocals"] = VocalRadar(s.DiffVocals);

            songsObj[s.Id] = new JsonObject
            {
                ["Song"] = new JsonObject
                {
                    ["Name"] = s.Name,
                    ["Artist"] = s.Artist,
                    ["Album"] = s.Album,
                    ["Genre"] = new JsonArray(genreList.Select(g => (JsonNode)g).ToArray()),
                    ["Year"] = s.Year,
                    ["AlbumTrack"] = s.AlbumTrack,
                    ["SongLength"] = s.LengthMs,
                    ["BPM"] = 120,
                    ["Cover"] = false,
                },
                ["Chart"] = new JsonObject
                {
                    ["Author"] = new JsonArray((JsonNode)s.Charter),
                    ["PreviewStart"] = s.PreviewStartMs,
                    ["PreviewEnd"] = Math.Min(s.LengthMs, s.PreviewStartMs + 30_000),
                    ["AudioStart"] = 0,
                    ["FileSize"] = 0,
                    ["ChartHash"] = Convert.ToBase64String(SongLibrary.Md5("chart:" + s.Id)),
                    ["AudioHash"] = Convert.ToBase64String(SongLibrary.Md5("audio:" + s.Id)),
                },
                ["Difficulty"] = diff,
                ["Credits"] = new JsonObject(),
            };
        }
        root["Songs"] = songsObj;
        root["Genres"] = genres;
        return JsonSerializer.SerializeToUtf8Bytes(root, new JsonSerializerOptions { WriteIndented = false });
    }

    static string MatchGenre(string g, Dictionary<string, string> canon)
    {
        var key = GenreKey(g);
        if (key.Length == 0) return "Rock";
        if (canon.TryGetValue(key, out var existing)) return existing;
        canon[key] = g;
        return g;
    }

    static string GenreKey(string g)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var ch in g.Normalize(System.Text.NormalizationForm.FormD))
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
        return sb.ToString();
    }

    // Clone Hero difficulty 0..6 -> game's ~1..15 (Expert) radar scale.
    static double ExpertRating(int chDiff) => chDiff < 0 ? 7 : 1 + Math.Clamp(chDiff, 0, 6) * 2.2;

    /// <summary>VocalsIntensityRadar fields: Rating, Density, Peak, Pitch, Breath, Talkie.</summary>
    static JsonObject VocalRadar(int chDiff)
    {
        double v = Math.Round(ExpertRating(chDiff), 2);
        return new JsonObject { ["Rating"] = v, ["Density"] = v, ["Peak"] = v, ["Pitch"] = v, ["Breath"] = 0, ["Talkie"] = 0 };
    }

    static JsonObject Radar(int chDiff, string a, string b, string c)
    {
        double expert = ExpertRating(chDiff);
        var o = new JsonObject();
        foreach (var (name, f) in new[] { ("Expert", 1.0), ("Hard", 0.7), ("Medium", 0.45), ("Easy", 0.28) })
        {
            double v = Math.Round(Math.Max(0.5, expert * f), 2);
            o[name] = new JsonObject { ["Rating"] = v, ["Density"] = v, ["Peak"] = v, [a] = v, [b] = 0, [c] = 0 };
        }
        return o;
    }
}
