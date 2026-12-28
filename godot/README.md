# CustomRadio for the Godot build of The Long Drive

Internet radio on the in-game radio (car radios, portable radio items, menu radio),
written as a mod for the TLDModding Godot mod loader (v1.0.0).

Rebuild of the BepInEx CustomRadio plugin for the Godot engine version
(new-test branch, Godot 4.8). The old plugin's config file still works: copy it
to `user://CustomRadio/stations.cfg` as it is.

## What it does

- Stations from `user://CustomRadio/stations.cfg` show up on the AM/FM dial at the
  frequencies you give them, with their own tuning tolerance.
- Sources: http(s) streams (Ogg, MP3, AAC, whatever ffmpeg reads), `.m3u`
  playlist URLs, local audio files (looped; relative paths are in
  `user://CustomRadio/`), YouTube video URLs (needs yt-dlp).
  YouTube audio is downloaded once into `user://CustomRadio/cache/` and then
  played from disk looped, like a local file (seamless loops; delete the cache
  file to re-fetch).
- Playback goes through ffmpeg: the mod runs `ffmpeg` (or `yt-dlp` then
  `ffmpeg` for YouTube) in a worker thread, reads raw PCM from it and feeds an
  `AudioStreamGenerator` on the radio's player. Streams that drop the connection
  are restarted automatically.
- Tuning away, switching band or turning the radio off stops the stream.
- The tuned station's name is shown next to the frequency while aiming at the
  Tune knob.
- Multiplayer: see below.

## How it fits into the game

The mod is a script extension of `res://addons/tld_items/tld_radio.gd` (the game's
own radio node). It keeps the game's stations and the built-in AM 1080
"custom radio" working, and adds the configured stations to the tuning table.
The station list is read once at startup; restart the game after editing the config.

## Install

1. Install the TLD mod loader (v1.0.0):
   files from https://tldworkshop.com/api/loader/game?target=godot in
   `user://modloader/` (`bootstrap.gd` + `godot-mod-loader.zip`), and its
   `[autoload_prepend]` block in `user://override.cfg` (the TLDWorkshop client
   does all of this for you).
2. Copy `salmon85-CustomRadio.zip` into `user://mods/`.
3. Start the game.

On Linux/Steam Deck with Proton, `user://` is:
`~/.local/share/Steam/steamapps/compatdata/1017180/pfx/drive_c/users/steamuser/AppData/Roaming/TLD`

On Windows: `%APPDATA%\TLD`.

On first start the mod creates `user://CustomRadio/stations.cfg` with commented
examples. On Windows it also downloads `ffmpeg.exe` (~83 MB, from
eugeneware/ffmpeg-static b6.1.1) into `user://CustomRadio/bin/` the first time
it needs it; if a YouTube URL is configured it fetches `yt-dlp.exe` (~24 MB,
the yt-dlp nightly build — the stable 2026.12.12 Windows exe fails under
Proton/Wine with a PyInstaller validation error, yt-dlp #18149) the same way.
Set `autodownload = false` in the config to manage those files yourself.

The Number Stations recording (`stations/number_stations_combined.ogg`, ~130 MB)
is not in the mod zip (mod store zips are limited to 100 MB). On first start,
when `user://CustomRadio/stations/number_stations_combined.ogg` is missing, the
mod downloads `number_stations_combined.ogg` from the GitHub release asset
(`releases/latest/download/number_stations_combined.ogg`) into that path. Place
the file there yourself to skip the download; a station pointing at a local file
that does not exist yet just waits for it instead of failing.

## Multiplayer

Works with the game's own multiplayer (the Net autoload; LAN, Steam or WebRTC
— whatever the session uses):

- The host shares its station list with the client when it joins over the mod's
  own reliable RPC (validated on receipt: http(s) URLs, or relative local paths;
  names that clash with the game's stations or duplicates are dropped). The
  client uses the host's stations for the session, in memory only — its own
  config file is never touched and its own list is restored when the session
  ends (client leaves / is disconnected).
- Tuning already travels through the game's radio sync (the radio node is in
  the `net_sync` group), so everyone's radio follows the host's dial/band/volume
  and ends up on the same station.
- For seekable stations (local files, YouTube) the radio's normal net state
  also carries the host's stream position; clients start their stream there and
  are pulled back if they drift more than 1.5 s. Live streams are simply joined
  live by each player.
- `SyncStationsFromHost = true` (default): set `false` on the host to refuse
  sharing, or on a client to always keep its own stations.

## Config: `user://CustomRadio/stations.cfg`

    Name = AM 1420 | stations/number_stations_combined.ogg
    Kohina = AM 1000 | https://kohina.duckdns.org/playlist_https.m3u
    SlayRadio = FM 96.6 | https://www.slayradio.org/tune_in.php/56kbps/slayradio.56.m3u | 0.5

`Name = AM|FM <frequency> | <url or file> [| tolerance]`

- AM: 540-1600 kHz (5 kHz steps), default tolerance 10.
- FM: 88.0-108.0 MHz (0.1 MHz steps), default tolerance 0.5.
- Names of the game's own stations (`oldie`, `custom`, `matyas`, `synth`, ...)
  are skipped; `custom` is the game's built-in custom radio at AM 1080.

Settings (any section, any order; key case/underscores ignored):

- `ffmpeg = <path>` — ffmpeg to use
- `yt_dlp = <path>` — yt-dlp to use
- `default_tolerance = 10` — AM tolerance when a station has none
- `autodownload = true` — fetch ffmpeg.exe / yt-dlp.exe on Windows when missing
- `SyncStationsFromHost = true` — multiplayer station sharing (see above)
- old BepInEx keys (`[Stations]`, `[Tuning] DefaultTolerance`, ...) are accepted

## Build and test

    ./build.sh                # -> dist/salmon85-CustomRadio.zip

Developer self-test inside the game (headless is fine):

    TLDCR_SELFTEST=1 TLDCR_CFG=user://CustomRadio/selftest.cfg TheLongDrive.exe --headless

Writes `user://CustomRadio/selftest.txt`: tunes a radio to each of the first
four stations, checks that audio frames arrive, tunes away and checks the
stream stops, checks host-position seeking/drift with `TestLocal` (a local
file) and validates a station-list snapshot. `TLDCR_CFG` points the mod at
another config file.

Multiplayer self-test (host game + spawned headless client process):

    TLDCR_MP=host TLDCR_CFG=user://CustomRadio/mp_host.cfg TheLongDrive.exe --headless

Host config: `HostLocal = AM 1420 | tone.mp3 | 15` + another station; client
config (`mp_client.cfg`, passed with `--tldcr-cfg=` by the host): `ClientOnly = AM 1420 | tone.mp3 | 15`.
Results: `user://CustomRadio/mp_host_result.txt` and `mp_client_result.txt`.
Note it loads a fresh test world (it can create autosaves in `user://saves`).

## Files

- `mods-unpacked/salmon85-CustomRadio/mod_main.gd` — entry: registers the script
  extension, pumps streams, downloads tools and the Number Stations recording
- `.../custom_radio.gd` — station config + stream bookkeeping
- `.../stream.gd` — ffmpeg / yt-dlp / playlist, PCM pump into AudioStreamGenerator
- `.../extensions/tld_radio.gd` — the radio node extension
- `.../selftest.gd`, `logs.gd`

## Known limits

- ffmpeg.exe is required (auto-downloaded on Windows).
- YouTube support depends on yt-dlp still working (auto-downloads the nightly
  Windows build; the stable 2026.12.12 exe fails under Proton/Wine); not in the
  default config.
- The game is on the `new-test` branch and changes often; if the radio script
  changes the extension may need an update.
- No in-game settings page: edit `stations.cfg` and restart.
