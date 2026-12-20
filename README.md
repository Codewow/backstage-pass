# Backstage Pass

A fan-made BepInEx 6 (IL2CPP) plugin that adds your own songs, in the community `song.ini` + `notes.mid`/`notes.chart` + audio-stem format, to the song library of a Unity rhythm game (Steam app 4452700).

Unofficial and not affiliated with or endorsed by the game's developers or publisher.

## What it does / doesn't do

- Scans your songs folder, merges the songs into the game's in-memory song list, and supplies charts and audio for them when one is played.
- **Does not** read, decrypt or modify the game's packaged songs or any built-in song data.
- Custom songs are kept **offline**: while one is active, score/tracking/replay/stats/leaderboard requests (and any request mentioning a custom song id) are redirected to a dead local address at the `HttpClient` level, so the game sees a normal network failure. If that gate can't be installed, the plugin adds no songs.
- Lead vocals from `PART VOCALS` (pitched notes, `+` slides, `#`/`^` talkies, percussion, phrases, star power, lyrics). `.chart` songs only carry lyrics, so each lyric becomes a spoken (talkie) note (config `ChartLyricsAsTalkies`). Harmonies are not played yet.
- Venue shows: lighting cues from the chart's VENUE track are mapped to the game's palettes; otherwise moods, palettes and camera cuts are generated from sections. A `backstage_venue.json` sidecar (see `docs/venue-sidecar.md`) overrides both.
- Don't use custom songs in online multiplayer.

## Install (easy)

1. Download the latest `BackstagePass-<version>.zip` from Releases and extract it anywhere.
2. Close the game and double-click **`Install.bat`**. It:
   - finds the game through Steam (or asks you for the folder),
   - installs BepInEx 6 if needed (downloaded from builds.bepinex.dev, SHA-256 verified),
   - installs the plugins,
   - finds your songs folder (`Documents\Clone Hero\Songs` or similar, or asks you).
3. Start the game from Steam. The first start after installing BepInEx takes a minute or two longer.

To update, run the new `Install.bat`. To remove, run `Uninstall.bat` (your songs are never touched).

Settings live in `BepInEx/config/local.backstagepass.cfg`: `SongsFolder`, and `Enabled` (set `false` to turn the mod off).

## Build

Requires the .NET 8 SDK (plugins target net6.0) and the game with BepInEx installed and launched once (so `BepInEx/interop` exists).

1. Copy `local.props.example` to `local.props` and set `GameDir` to the game folder (`local.props` is not committed).
2. `dotnet build src -c Release` (add `-p:InstallToGame=true` to copy the DLL into the game, with the game closed).
3. `powershell -File installer/pack.ps1` builds the release zip into `dist/`.

## Layout

| Path | Purpose |
|---|---|
| `src/Charts` | `.mid` / `.chart` parsers and note processing (HOPOs, sustains, pro drums) |
| `src/Library` | Song folder scanner, stem detection, Ogg duration, manifest JSON |
| `src/Game` | Harmony patches, in-game chart builder, FMOD programmer-sound audio |
| `test/` | Offline console test: parses an entire songs folder |
| `reflect/` | Dumps interop type members (dev aid; set `GAME_DIR`) |
| `installer/` | `Install.bat` / `Uninstall.bat` scripts and the release packer |

## Known limitations

- `song.ini` `delay` is not applied yet (a warning is logged for songs that set it).
- Lead vocals and lyrics are supported; harmony parts (HARM1-3) are read but not played yet, and there is no lip sync.
  A song with no vocal part at all gets an empty placeholder vocal lane.
- Album art is found but not shown in the game yet.
- No count-in.
- Gamepad (5-lane and 4-lane) charts are generated from the chosen lead part (guitar, bass or keys, see `[Parts]`);
  open notes are dropped, and 4-lane keeps chord sizes and note direction but merges five frets into four.
