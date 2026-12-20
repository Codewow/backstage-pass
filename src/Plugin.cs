using System;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using BackstagePass.Game;

namespace BackstagePass;

[BepInPlugin(Guid, "Backstage Pass", "0.6.0")]
public class Plugin : BasePlugin
{
    public const string Guid = "local.backstagepass";
    internal static ManualLogSource L;

    public override void Load()
    {
        L = Log;

        var defaultFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Clone Hero", "Songs");
        var folder = Config.Bind("General", "SongsFolder", defaultFolder,
            "Folder containing Clone Hero songs (song.ini + notes.mid/notes.chart + audio). Scanned recursively.").Value;
        var enabled = Config.Bind("General", "Enabled", true, "Set to false to disable custom songs without uninstalling.").Value;
        if (!enabled) { L.LogInfo("Disabled in config."); return; }
        Library.PartChoice.LeadSetting = Config.Bind("Parts", "GuitarChartFrom", Charts.PartSource.Guitar,
            "Part played on the lead guitar slot (Guitar, Bass or Keys). Songs without that part use their guitar part.").Value;
        Library.PartChoice.BassSetting = Config.Bind("Parts", "BassChartFrom", Charts.PartSource.Bass,
            "Part played on the bass/rhythm slot (Guitar, Bass or Keys). Songs without that part use their bass part.").Value;
        Library.PartChoice.PadSetting = Config.Bind("Parts", "GamepadChartFrom", Charts.PartSource.Guitar,
            "Part the 5-lane gamepad chart is made from (Guitar, Bass, Keys, or Off). Songs without that part use guitar, then bass, then keys. Open notes are skipped.").Value;
        Library.SongLibrary.ChartLyricsAsTalkies = Config.Bind("Parts", "ChartLyricsAsTalkies", true,
            ".chart songs have lyrics but no vocal pitches: play each lyric as a spoken (talkie) note. Off = such songs have no vocals.").Value;

        CustomAudio.CacheDir = Path.Combine(Paths.CachePath, "BackstagePass");
        CustomAudio.CountInEnabled = Config.Bind("General", "CountIn", true,
            "Play stick clicks on the beats of the bar before the first note (like the built-in songs' count-in).").Value;
        Game.Patches.GenerateLipSync = Config.Bind("General", "GenerateLipSync", true,
            "Animate the singer's mouth from the lead vocal part's lyrics (custom songs have no lip-sync data).").Value;
        AlbumArt.Enabled = Config.Bind("General", "AlbumArt", true,
            "Show album.png / album.jpg from the song folder as the song's cover art.").Value;

        var h = new Harmony(Guid);
        if (!Game.Patches.Apply(h)) return;
        Game.VenueProbe.Apply(h);
        var extras = Config.Bind("General", "ExtraSongFolders", "",
            "More song folders to scan, separated by ';'. The mod manager fills this in for song packs installed as mods.").Value
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        CustomSongs.BeginScan(folder, extras);
        L.LogInfo($"Custom songs enabled. Folder: {folder}");
    }
}
