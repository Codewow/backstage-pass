# `backstage_venue.json` — venue show sidecar (v1)

Optional file in a Clone Hero song folder (next to `song.ini`). Written by the in-game venue
lighting builder; read by the Backstage Pass loader, which writes it into the game chart's
`VenueTrack`. If present it **replaces** any venue data converted from the chart's own VENUE track
or auto-generated from sections.

All times are **milliseconds of song audio time** (0 = start of the audio files), integers, sorted ascending.

```json
{
  "format": "backstage-venue",
  "version": 1,
  "lighting":            [ { "timeMs": 0,     "cues": ["<palette or cue name>"] } ],
  "moods":               [ { "timeMs": 0,     "mood": "Neutral" } ],
  "cameraCuts":          [ { "timeMs": 15000, "cues": ["<camera cue>"] } ],
  "spotlights":          [ { "timeMs": 30000, "locations": ["StageFront"] } ],
  "singAlongs":          [ { "timeMs": 45000, "locations": ["StageLeft", "StageRight"] } ],
  "performerPriorities": [ { "timeMs": 15000, "performers": ["Guitarist"] } ],
  "performerAvoidances": [ { "timeMs": 15000, "performers": ["Drummer"] } ],
  "triggers":            [ { "timeMs": 60000, "cues": ["<venue trigger name>"] } ]
}
```

| Field | Game target | Values |
|---|---|---|
| `lighting[].cues` | `VenueTrack.Lighting` (`ManagedList<(Microseconds, string[])>`) | strings, as in `venue_vocab.json` `LightingCues` / venue palette names |
| `moods[].mood` | `VenueTrack.Moods` (`NativeList<(Microseconds, Mood)>`) | `Light`, `Excited`, `Neutral`, `Powerful`, `Serious`, `Heavy` |
| `cameraCuts[].cues` | `VenueTrack.CameraCuts` | strings, as in `venue_vocab.json` `CameraCutCues` |
| `spotlights[].locations`, `singAlongs[].locations` | `PerformerLocationFlag` | `StageFront`, `StageLeft`, `StageRight`, `StageRear` (OR-ed); empty list = None (turn off) |
| `performerPriorities[].performers`, `performerAvoidances[].performers` | `PerformerKindFlag` | `Guitarist`, `Bassist`, `Drummer`, `Vocalist`, `All`; empty = None |
| `triggers[].cues` | `VenueTrack.VenueTriggers` | strings, as in `venue_vocab.json` `TriggerCues` |

Unknown fields are ignored; missing arrays mean "no events of that kind".

The runtime vocabulary (palette names per venue, camera names, cue strings and moods seen in charts)
is collected by the loader into `BepInEx/probe/venue_vocab.json`.
