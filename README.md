# Custom Radio — The Long Drive

> **Godot version of the game:** The Long Drive's Godot build (new-test branch)
> uses a separate native Godot mod instead of this BepInEx plugin. Source and
> docs are in [`godot/`](godot/README.md); release 2.0.0 is for the Godot version.
> This README and release 1.0.0 are for the old Unity build only.

BepInEx 5 plugin that adds streaming internet radio stations to the in-game radio.
Each station is assigned an AM or FM frequency, and can stream internet radio,
Ogg/MP3/AAC streams, `.m3u` playlists, local `.ogg` files, YouTube videos, or
YouTube playlists.

Custom Radio version 1.0.0.

## Stations

Stations are configured in `BepInEx/config/com.tld.customradio.cfg` under `[Stations]`.
One station per line:

    <name> = AM/FM <frequency> | <url> [| tolerance]

Example:

    [Stations]
    NumberStations = AM 1420 | stations/number_stations_combined.ogg
    Kohina = AM 1000 | https://kohina.duckdns.org/playlist_https.m3u
    Ericade = AM 1030 | https://radio.ericade.net/sc/stream/1/
    Nectarine = AM 1060 | https://scenestream.io/necta128.ogg
    SlayRadio = FM 96.6 | https://www.slayradio.org/tune_in.php/56kbps/slayradio.56.m3u | 0.5
    Rainwave = FM 97.0 | https://rainwave.cc/tune_in/4.ogg.m3u | 0.5

    [Tuning]
    DefaultTolerance = 10

The optional third field overrides `DefaultTolerance` for that station. Add as many
stations as you like. Station names are arbitrary; the name is also used as the
persistence/sync key for YouTube station state.

Local file URLs can be relative to the plugin DLL folder (for example
`stations/number_stations_combined.ogg` resolves next to `CustomRadio.dll`).
Absolute paths and `file://` URLs still work too.

The bundled Number Stations recording (`stations/number_stations_combined.ogg`) is
not packaged in the release zip. When the plugin loads and that file is missing, it
downloads it in the background from the matching GitHub release asset
(`number_stations_combined.ogg` under tag `v1.0.0`) and saves it to
`BepInEx/plugins/CustomRadio/stations/number_stations_combined.ogg`. You can also
place the file there yourself to skip the download.

Tune any in-game radio to a station's frequency. Within the tolerance window the
plugin silences the vanilla static/station audio and plays the stream at the radio's
volume/power level. Tuning away, switching band, or turning the radio off stops the
stream and returns to normal radio audio.

Stations only start decoding when the radio is on and near the local player (so
distant radios/silent stations do not waste bandwidth).

## Supported stream sources

- Direct Ogg Vorbis HTTP(S) stream (NVorbis decoder).
- Direct Ogg Opus HTTP(S) stream (Concentus decoder).
- Direct MP3 HTTP(S) stream (NLayer decoder).
- Direct ADTS AAC HTTP(S) stream (SharpJaad.AAC decoder).
- `.m3u` playlists: all non-comment URLs are parsed and tried in order until one works.
- Local `.ogg` file path or `file://` URL (loops locally).
- YouTube video URL (`watch?v=...`) — plays the video's audio and loops.
- YouTube playlist URL (or a video URL containing `list=...`) — loops through the
  playlist in order (first 100 videos).

Streams are downloaded over HTTP(S) by the plugin and decoded in managed code on a
background thread, feeding a streaming `AudioClip`. This avoids Unity's
`DownloadHandlerAudioClip` FMOD timeouts and allows plain `http://` streams such as
SlayRadio/Rainwave relays.

If an upstream live stream closes the connection, the plugin keeps playing the
already-buffered audio and reconnects near the live edge. This keeps streams working
on servers that drop each connection after a short burst (for example scenestream.io
AAC/Ogg mounts).

### Why AAC/Ogg reconnect matters

`https://scenestream.io/necta48.aac` (and `necta128.ogg`) close every connection after
a short burst (~40 KB). The AAC decoder still works, and the reconnect logic buffers
that burst and reconnects so playback continues. An `https://scenestream.io/necta128.ogg`
station URL works the same way through the Ogg Vorbis decoder.

## YouTube playback

YouTube playback is fully managed inside the plugin:

- `YoutubeExplode` resolves video/playlist metadata and audio stream URLs.
- `Concentus` decodes the Opus audio in YouTube's WebM stream.
- No `yt-dlp`, `ffmpeg`, YtStream server, or external process is required.
- The plugin prefers a WebM/Opus audio stream around 70 kbit/s.
- YouTube station playback keeps a shared track + position clock. The clock and track
  index are persisted to `BepInEx/config/CustomRadioPlayback.json` and restored on the
  next run, including resuming inside the current track via HTTP Range requests.
- When playing in a TLD Revamp multiplayer session, the host is authoritative for
  YouTube station position/track and broadcasts state to clients; clients request the
  active station and sync to the host. Only stations actually being listened to are
  broadcast/decoded.

## Config reference

`BepInEx/config/com.tld.customradio.cfg`

- `[Stations]` — station definitions as above.
- `[Tuning] DefaultTolerance` (10) — default tuning tolerance in kHz/MHz.
- `[Sync] SyncStationsFromHost` (true) — when a client joins a TLD Revamp multiplayer
  session, it receives the host's station list (names, bands, frequencies, tolerances,
  URLs) in memory for the session. The host broadcasts a snapshot at session start and
  whenever a player joins (with a delayed follow-up for late joiners); clients also send
  a limited request fallback. Unusable or unsafe URLs are rejected on receipt. The
  client's own config file is never overwritten, and its local stations are restored
  when the session ends. Set `false` on the host to refuse sharing, or on a client to
  always use its own local stations.
- `[Debug] AutoTune` (false) — testing aid only; when true it forces in-game radios
  onto the first configured station. Leave false for normal play.

If `com.tld.customradio.cfg` does not exist yet, the plugin generates it from the
`default_config.cfg` template next to `CustomRadio.dll`, or from the copy embedded in
`CustomRadio.dll` when the template file is absent.

Old single-station `[Station]` / `[Stream]` settings are migrated to a `Kohina` station
entry if present on first run.

## License

GNU General Public License v3.0 (see `LICENSE`).

Source code: https://github.com/salmon85/tld_custom_radio

## Install

Requires TLD-RevaMP 0.69.5+ (for `TLDRevamp.Multiplayer.dll` and multiplayer sync).

Copy these files into `BepInEx/plugins/CustomRadio/`:

- `CustomRadio.dll` (all managed library dependencies are merged into this single DLL)
- `default_config.cfg` (optional; also embedded in `CustomRadio.dll`)
- `LICENSE`
- `README.md`

On first load the plugin creates `BepInEx/config/com.tld.customradio.cfg` if missing
and downloads `stations/number_stations_combined.ogg` into
`BepInEx/plugins/CustomRadio/stations/` when that file is not present.

## Build

    dotnet build -c Release
    ./merge.sh

`merge.sh` uses ILRepack (downloaded automatically on first run) to merge the managed
dependencies into a single `bin/merged/CustomRadio.dll`; `TLDRevamp.Multiplayer.dll` is
left as an external reference supplied by TLD-RevaMP. Requires the .NET SDK; the game
references are read from `GameDir` (default path is Steam on Linux, override with
`-p:GameDir=/path/to/The Long Drive`).
