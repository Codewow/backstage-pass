using System;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using BackstagePass.Game;

namespace BackstagePass;

[BepInPlugin(Guid, "Backstage Pass", "0.1.0")]
public class Plugin : BasePlugin
{
    public const string Guid = "local.backstagepass";
    internal static ManualLogSource L;

    public override void Load()
    {
        L = Log;
        MigrateOldConfig();

        var defaultFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Clone Hero", "Songs");
        var folder = Config.Bind("General", "SongsFolder", defaultFolder,
            "Folder containing Clone Hero songs (song.ini + notes.mid/notes.chart + audio). Scanned recursively.").Value;
        var enabled = Config.Bind("General", "Enabled", true, "Set to false to disable custom songs without uninstalling.").Value;
        if (!enabled) { L.LogInfo("Disabled in config."); return; }

        CustomAudio.CacheDir = Path.Combine(Paths.CachePath, "BackstagePass");

        var h = new Harmony(Guid);
        if (!Game.Patches.Apply(h)) return;
        Game.VenueProbe.Apply(h);
        CustomSongs.BeginScan(folder);
        L.LogInfo($"Custom songs enabled. Folder: {folder}");
    }

    /// <summary>Carry settings over from the plugin's previous name (local.backstagepass).</summary>
    void MigrateOldConfig()
    {
        try
        {
            var oldCfg = Path.Combine(Paths.ConfigPath, "local.backstagepass.cfg");
            if (File.Exists(oldCfg) && !File.Exists(Config.ConfigFilePath))
            {
                File.Copy(oldCfg, Config.ConfigFilePath);
                Config.Reload();
                L.LogInfo("Migrated settings from local.backstagepass.cfg");
            }
        }
        catch (Exception e) { L.LogWarning("Config migration failed: " + e.Message); }
    }
}
