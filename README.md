# Backstage Pass

A fan-made BepInEx 6 (IL2CPP) plugin that adds songs in the community `song.ini` + `notes.mid`/`notes.chart` + audio-stem format (as used by Clone Hero and similar games) to the music library of the game.

Not affiliated with or endorsed by the makers of the game or Clone Hero; those names are used only to describe compatibility.

## What it does / doesn't do

- Scans a Clone Hero songs folder, merges the songs into the game's in-memory song list, and supplies charts and audio for them when one is played.
- **Does not** read, decrypt or modify `the packaged song data` or any built-in song data.
- Custom songs are kept **offline**: while one is active, score/tracking/replay/stats/leaderboard requests (and any request mentioning a custom song id) are redirected to a dead local address at the `HttpClient` level, so the game sees a normal network failure. If that gate can't be installed, the plugin adds no songs.
- Venue shows: lighting cues from the chart's VENUE track are mapped to the game's palettes; otherwise moods, palettes and camera cuts are generated from sections. A `backstage_venue.json` sidecar (see `docs/venue-sidecar.md`) overrides both.
- Don't use custom songs in online multiplayer.

## Install

1. Install [BepInEx 6 IL2CPP (win-x64, be.794+)](https://builds.bepinex.dev/projects/bepinex_be) into the game folder and launch once so `BepInEx/interop` is generated.
2. Build (below) or copy `BackstagePass.dll` to `BepInEx/plugins/BackstagePass/`.
3. Config: `BepInEx/config/local.backstagepass.cfg`
   - `SongsFolder` – default `Documents\Clone Hero\Songs`
   - `Enabled` – set `false` to turn the mod off

Uninstall BepInEx entirely by deleting `winhttp.dll` from the game folder.

## Build

Requires the .NET 8 SDK (plugin targets net6.0).

```
dotnet build src -c Release -p:GameDir="D:\Steam\steamapps\common\GAME"
```

The build references `BepInEx/core` and `BepInEx/interop` from `GameDir` (not committed) and copies the DLL into the game's plugin folder.

## Layout

| Path | Purpose |
|---|---|
| `src/Charts` | `.mid` / `.chart` parsers and note processing (HOPOs, sustains, pro drums) |
| `src/Library` | Song folder scanner, stem detection, Ogg duration, manifest JSON |
| `src/Game` | Harmony patches, in-game chart builder, FMOD programmer-sound audio |
| `test/` | Offline console test: parses an entire songs folder |
| `reflect/` | Dumps interop type members (dev aid) |

## Known limitations

- `song.ini` `delay` not applied; no vocals (an empty placeholder lane is used) or lip sync; no album art; pad (gamepad) tracks empty; no count-in.
