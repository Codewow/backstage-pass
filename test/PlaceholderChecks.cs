using System;
using System.IO;
using System.Linq;
using BackstagePass.Library;

/// <summary>song.ini diff_X = -1: a real "not charted" marker, unless every diff_ value is -1 (a placeholder).</summary>
public static class PlaceholderChecks
{
    public static bool Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "backstagepass-placeholder-test");
        if (Directory.Exists(root)) Directory.Delete(root, true);
        const string chart = "[Song]\n{\n  Resolution = 192\n}\n[SyncTrack]\n{\n  0 = B 120000\n}\n[ExpertSingle]\n{\n  0 = N 0 0\n}\n[ExpertDrums]\n{\n  0 = N 0 0\n}\n";
        void Song(string name, string diffs)
        {
            var d = Path.Combine(root, name); Directory.CreateDirectory(d);
            File.WriteAllText(Path.Combine(d, "song.ini"), "[song]\nname = " + name + "\n" + diffs);
            File.WriteAllText(Path.Combine(d, "notes.chart"), chart);
            File.WriteAllBytes(Path.Combine(d, "song.ogg"), new byte[16]);
        }
        Song("all-minus-one", "diff_guitar = -1\ndiff_bass = -1\ndiff_drums = -1\ndiff_keys = -1\ndiff_vocals = -1\ndiff_guitarghl = -1\n");
        Song("drums-hidden", "diff_guitar = 4\ndiff_drums = -1\n");
        Song("no-diffs", "");
        Song("all-minus-one-but-guitar", "diff_guitar = 3\ndiff_bass = -1\ndiff_drums = -1\n");

        var songs = SongLibrary.Scan(root, Console.WriteLine).ToDictionary(s => s.Name);
        bool ok = true;
        void Expect(string name, bool guitar, bool drums)
        {
            if (!songs.TryGetValue(name, out var s)) { Console.WriteLine($"  FAIL {name}: not loaded"); ok = false; return; }
            bool pass = s.HasGuitar == guitar && s.HasDrums == drums;
            Console.WriteLine($"  {(pass ? "ok  " : "FAIL")} {name}: guitar={s.HasGuitar} drums={s.HasDrums} (want {guitar}/{drums})");
            ok &= pass;
        }
        Console.WriteLine("\nPLACEHOLDER DIFFICULTIES:");
        Expect("all-minus-one", true, true);
        Expect("drums-hidden", true, false);
        Expect("no-diffs", true, true);
        Expect("all-minus-one-but-guitar", true, false);
        if (songs.TryGetValue("all-minus-one", out var a) && a.Ini.ContainsKey("diff_vocals")) { Console.WriteLine("  FAIL all-minus-one: diff_vocals kept (would mute vocals)"); ok = false; }
        Directory.Delete(root, true);
        return ok;
    }
}
