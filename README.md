# Backstage Pass

A fan-made BepInEx 6 (IL2CPP) plugin that adds your own songs, in the community `song.ini` + `notes.mid`/`notes.chart` + audio-stem format, to the song library of a Unity rhythm game (Steam app 4452700).

Unofficial and not affiliated with or endorsed by the game's developers or publisher.

## What it does / doesn't do

- Scans your songs folder, merges the songs into the game's in-memory song list, and supplies charts and audio for them when one is played.
- **Does not** read, decrypt or modify the game's packaged songs or any built-in song data.
- Custom songs are kept **offline**: while one is active, score/tracking/replay/stats/leaderboard requests (and any request mentioning a custom song id) are redirected to a dead local address at the `HttpClient` level, so the game sees a normal network failure. If that gate can't be installed, the plugin adds no songs.
- Lead vocals from `PART VOCALS` (pitched notes, `+` slides, `#`/`^` talkies, percussion, phrases, star power, lyrics). `.chart` songs only carry lyrics, so each lyric becomes a spoken (talkie) note (config `ChartLyricsAsTalkies`). Harmonies are not played yet.
- Cover art from `album.png` / `album.jpg` (shown in the music library and tour song lists; big images are downscaled to 512 px).
- Count-in: stick clicks on the beats of the bar before the first note, played on the game's own count-in channel (`[General] CountIn`).
- `song.ini` `delay` is applied by editing the tempo map (a positive delay inserts lead-in bars), so notes, vocals, sections, venue events and beat lines all move together; the audio is untouched.
- Generated lip sync: the singer's mouth follows the lead vocal lyrics (English letter-to-mouth-shape rules; `[General] GenerateLipSync`).
- Venue shows: lighting cues from the chart's VENUE track are mapped to the game's palettes; otherwise moods, palettes and camera cuts are generated from sections. A `backstage_venue.json` sidecar (see `docs/venue-sidecar.md`) overrides both.
- Don't use custom songs in online multiplayer.

## Install

1. Install the **Backstage Pass Mod Manager** first: download `BackstagePass-Setup-<version>.zip` from
   [its releases](https://github.com/Codewow/backstage-pass-mod-manager/releases), extract it and run `Install.bat`
   (finds the game through Steam, installs BepInEx 6 with a verified download, and finds your songs folder,
   e.g. `Documents\Clone Hero\Songs`).
2. Download `backstagepass.songloader-<version>.zip` from this repo's Releases and drop it, still zipped, into the
   game's `Mods` folder.
3. Start the game from Steam. Your songs appear in the music library.

To update, replace the zip in `Mods`. To remove, delete it (or use the mod manager's **Remove**); your songs are
never touched.

Settings live in `BepInEx/config/local.backstagepass.cfg`: `SongsFolder`, `Enabled` (set `false` to turn the mod off), `CountIn`, `GenerateLipSync`, `AlbumArt`.

## Build

Requires the .NET 8 SDK (plugins target net6.0) and the game with BepInEx installed and launched once (so `BepInEx/interop` exists).

1. Copy `local.props.example` to `local.props` and set `GameDir` to the game folder (`local.props` is not committed).
2. `dotnet build src -c Release` (add `-p:InstallToGame=true` to copy the DLL into the game, with the game closed).
3. Package it with the mod manager's `tools/pack-mod.ps1 -Manifest backstage-mod.json -Plugin src/bin/Release/net6.0/BackstagePass.dll -Out dist`.

## Layout

| Path | Purpose |
|---|---|
| `src/Charts` | `.mid` / `.chart` parsers and note processing (HOPOs, sustains, pro drums) |
| `src/Library` | Song folder scanner, stem detection, Ogg duration, manifest JSON |
| `src/Game` | Harmony patches, in-game chart builder, FMOD programmer-sound audio |
| `test/` | Offline console test: parses an entire songs folder (`dotnet run --project test -c Release -- <songs folder>` or set `SONGS_DIR`) |
| `reflect/` | Dumps interop type members (dev aid; set `GAME_DIR`) |

## Known limitations

- The game has no harmony mode, so harmony parts (HARM1-3) are not played; HARM1 is sung as the lead part when a song has no `PART VOCALS` notes.
  A song with no vocal part at all gets an empty placeholder vocal lane.
- Lip sync is generated from spelling, not from the audio, so it is approximate (and tuned for English).
- A negative `song.ini` `delay` can only be applied when the chart has enough empty lead-in before its first note (a warning is logged otherwise).
- The count-in always uses the bar before the first note; songs whose first note comes in under about a beat get no count-in.
- Gamepad (5-lane and 4-lane) charts are generated from the chosen lead part (guitar, bass or keys, see `[Parts]`);
  open notes are dropped, and 4-lane keeps chord sizes and note direction but merges five frets into four.
