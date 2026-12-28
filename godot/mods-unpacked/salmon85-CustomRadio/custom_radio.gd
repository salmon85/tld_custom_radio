extends RefCounted
## CustomRadio core (static only): station config, stream bookkeeping, tool paths.
## Preloaded by mod_main.gd and extensions/tld_radio.gd.

const Stream := preload("res://mods-unpacked/salmon85-CustomRadio/stream.gd")
const LOGS := preload("res://mods-unpacked/salmon85-CustomRadio/logs.gd")

const CFG_PATH := "user://CustomRadio/stations.cfg"
const DIR := "user://CustomRadio"
const BIN_DIR := "user://CustomRadio/bin"
const FFMPEG_URL := "https://github.com/eugeneware/ffmpeg-static/releases/download/b6.1.1/ffmpeg-win32-x64"
# yt-dlp nightly: the current stable Windows exe (2026.12.12) fails under Proton/Wine
# with a PyInstaller "Security validation failure" (yt-dlp #18149, fixed in nightly).
const YTDLP_URL := "https://github.com/yt-dlp/yt-dlp-nightly-builds/releases/latest/download/yt-dlp.exe"
# The Number Stations recording (~130 MB) is not in the mod zip; it is fetched from the
# GitHub release asset into the stations folder on first start when missing.
const NUMBER_STATIONS_PATH := "user://CustomRadio/stations/number_stations_combined.ogg"
const NUMBER_STATIONS_URL := "https://github.com/salmon85/tld_custom_radio/releases/latest/download/number_stations_combined.ogg"

const AM_MIN := 540.0
const AM_MAX := 1600.0
const AM_STEP := 5.0
const FM_MIN := 88.0
const FM_MAX := 108.0
const FM_STEP := 0.1

## Station names the game already uses on its dial; config entries with these names are skipped.
const BUILTIN := [
	"magyarvicc", "accoustic", "classic", "dance", "hungare", "rock", "chat", "angrygreg",
	"ubermensch", "synth", "poem", "ee", "oldie", "custom", "matyas",
]

const DEFAULT_CFG := """# CustomRadio — internet radio for the car radio in The Long Drive (Godot build).
#
# One station per line:
#     Name = AM 1420 | <url or file> [| tolerance]
# AM is 540-1600 kHz, FM is 88.0-108.0 MHz. The optional tolerance is how far off
# the dial can be and still hear it (kHz on AM, MHz on FM).
#
# <url or file> can be
#   - an http(s) stream (Ogg, MP3, AAC, whatever ffmpeg can read)
#   - an .m3u playlist URL
#   - a YouTube video or playlist URL (needs yt-dlp)
#   - an audio file: relative to this folder, or an absolute path
#
# Settings (any section; key names ignore case and underscores):
#   ffmpeg = path to ffmpeg        (default: bin/ffmpeg.exe here, or ffmpeg in PATH)
#   yt_dlp = path to yt-dlp        (default: bin/yt-dlp.exe here)
#   default_tolerance = 10         (AM stations; FM stations default to 0.5)
#   autodownload = true            (on Windows, fetch ffmpeg.exe / yt-dlp.exe if missing)
#   SyncStationsFromHost = true    (in multiplayer use the host's station list for the session;
#                                   false on the host refuses sharing, false on a client keeps its own)

# Examples (uncomment to use):
# The Number Stations recording is downloaded on first start to
# user://CustomRadio/stations/number_stations_combined.ogg when that file is missing:
# NumberStations = AM 1420 | stations/number_stations_combined.ogg
# Kohina        = AM 1000 | https://kohina.duckdns.org/playlist_https.m3u
# Nectarine     = AM 1060 | https://scenestream.io/necta128.ogg
# Ericade       = AM 1030 | https://radio.ericade.net/sc/stream/1/
# SlayRadio     = FM 96.6  | https://www.slayradio.org/tune_in.php/56kbps/slayradio.56.m3u | 0.5
# Rainwave      = FM 97.0  | https://rainwave.cc/tune_in/4.ogg.m3u | 0.5
"""

static var _node: Node = null
static var _loaded := false
static var _cfg_path := CFG_PATH
static var _stations: Array = []
static var _by_name: Dictionary = {}
static var _settings: Dictionary = {}
static var _players: Dictionary = {}
static var _re: RegEx = null

## Multiplayer: stations taken from the host for the session (null = own config).
static var _local_backup: Variant = null
## Multiplayer: latest position the host broadcast for a station: {pos, at_ms}.
static var _host_sync: Dictionary = {}


static func setup(node: Node) -> void:
	_node = node
	for a in OS.get_cmdline_user_args():
		if str(a).begins_with("--tldcr-cfg="):
			_cfg_path = str(a).substr(12)
	var env_cfg := OS.get_environment("TLDCR_CFG")
	if env_cfg != "" and _cfg_path == CFG_PATH:
		_cfg_path = env_cfg


static func wake() -> void:
	if not _loaded:
		_load()


static func _load() -> void:
	_loaded = true
	DirAccess.make_dir_recursive_absolute(ProjectSettings.globalize_path(DIR))
	if not FileAccess.file_exists(_cfg_path):
		if _cfg_path == CFG_PATH:
			var f := FileAccess.open(CFG_PATH, FileAccess.WRITE)
			if f != null:
				f.store_string(DEFAULT_CFG)
				f.close()
				LOGS.log("wrote " + CFG_PATH + " (add your stations there)")
		else:
			LOGS.log("config not found: " + _cfg_path)
	if FileAccess.file_exists(_cfg_path):
		_parse(FileAccess.get_file_as_string(_cfg_path))
	LOGS.log("loaded %d stations from %s" % [_stations.size(), _cfg_path])


static func _parse(text: String) -> void:
	if _re == null:
		_re = RegEx.new()
		_re.compile("^(AM|FM)\\s+([0-9]+(?:\\.[0-9]+)?)\\s*\\|(.+)$", true)
	_stations.clear()
	_by_name.clear()
	_settings.clear()
	var default_tol := 10.0
	# settings first, so default_tolerance applies to the stations after it... and before it
	for raw in text.split("\n"):
		var line := raw.strip_edges()
		if line == "" or line.begins_with("#") or line.begins_with(";"):
			continue
		if line.begins_with("[") and line.ends_with("]"):
			continue
		var eq := line.find("=")
		if eq < 1:
			continue
		var key := line.substr(0, eq).strip_edges()
		var val := line.substr(eq + 1).strip_edges()
		if _re.search(val) != null:
			continue
		_settings[_norm(key)] = val
	if _settings.has("defaulttolerance"):
		default_tol = float(str(_settings["defaulttolerance"]))
	for raw in text.split("\n"):
		var line := raw.strip_edges()
		if line == "" or line.begins_with("#") or line.begins_with(";"):
			continue
		if line.begins_with("[") and line.ends_with("]"):
			continue
		var eq := line.find("=")
		if eq < 1:
			continue
		var name := line.substr(0, eq).strip_edges()
		var val := line.substr(eq + 1).strip_edges()
		var m := _re.search(val)
		if m == null:
			continue
		var is_fm := m.get_string(1).to_upper() == "FM"
		var freq := float(m.get_string(2))
		var rest := m.get_string(3)
		var parts := rest.split("|")
		var url := parts[0].strip_edges()
		var tol := -1.0
		if parts.size() > 1:
			var t := parts[1].strip_edges()
			if t.is_valid_float():
				tol = float(t)
		if url == "":
			LOGS.log("station '%s' has no url, skipped" % name)
			continue
		if name == "" or name.to_lower() in BUILTIN or _by_name.has(name):
			LOGS.log("station name '%s' is taken or has no name, skipped" % name)
			continue
		if is_fm:
			freq = snappedf(clampf(freq, FM_MIN, FM_MAX), FM_STEP)
			if tol < 0.0:
				tol = 0.5
		else:
			freq = snappedf(clampf(freq, AM_MIN, AM_MAX), AM_STEP)
			if tol < 0.0:
				tol = default_tol
		var st := {"name": name, "fm": is_fm, "freq": freq, "url": url, "tol": tol}
		_stations.append(st)
		_by_name[name] = st


static func _norm(key: String) -> String:
	return key.to_lower().replace(" ", "").replace("_", "").replace("-", "")


static func setting(key: String, fallback: String = "") -> String:
	return str(_settings.get(_norm(key), fallback))


static func setting_bool(key: String, fallback: bool = true) -> bool:
	var v := setting(key, "")
	if v == "":
		return fallback
	return not (v.to_lower() in ["0", "false", "no", "off"])


static func station_names() -> Array:
	return _stations.map(func(s: Dictionary) -> String: return str(s["name"]))


static func is_station(name: String) -> bool:
	return _by_name.has(name)


static func station(name: String) -> Dictionary:
	return _by_name.get(name, {})


## [[name, frequency], ...] for the given band, for the radio's tuning table.
static func stations_for_band(is_fm: bool) -> Array:
	var out: Array = []
	for st in _stations:
		if bool(st["fm"]) == is_fm:
			out.append([str(st["name"]), float(st["freq"])])
	return out


static func needs_ytdlp() -> bool:
	for st in _stations:
		if Stream.is_youtube(str(st["url"])):
			return true
	return false


static func looks_youtube(url: String) -> bool:
	return Stream.is_youtube(url)


static func which(cmd: String) -> String:
	var win := OS.get_name() == "Windows"
	var dirs := OS.get_environment("PATH").split(";" if win else ":")
	var exts: Array = [".exe", ".cmd", ".bat"] if win else [""]
	for d in dirs:
		var dir := str(d).strip_edges()
		if dir == "":
			continue
		for e in exts:
			var c := dir.path_join(cmd + str(e))
			if FileAccess.file_exists(c):
				return c
	return ""


## Path to a helper program ("ffmpeg" or "yt-dlp"), or "" if it is not there yet.
static func tool(name: String) -> String:
	var key := name.replace("-", "_")
	var configured := str(_settings.get(_norm(key), "")).strip_edges()
	if configured != "":
		if FileAccess.file_exists(configured):
			return configured
		if which(configured) != "":
			return configured
	var exe := "ffmpeg.exe" if name == "ffmpeg" else "yt-dlp.exe"
	var local := BIN_DIR + "/" + exe
	if FileAccess.file_exists(local):
		return ProjectSettings.globalize_path(local)
	if which(name) != "":
		return name
	return ""


static func request_download(name: String) -> void:
	if _node != null and _node.has_method("download_tool"):
		_node.call("download_tool", name)


## Local file path for a non-http station url, or "" when it is not a local file.
static func local_file(url: String) -> String:
	if url.begins_with("http://") or url.begins_with("https://"):
		return ""
	var p := url
	if p.begins_with("file://"):
		p = p.substr(7)
	p = p.replace("\\", "/")
	var candidates: Array[String] = []
	if p.is_absolute_path() or p.contains(":"):
		candidates.append(p)
	candidates.append(DIR + "/" + p)
	candidates.append(ProjectSettings.globalize_path(DIR) + "/" + p)
	for c in candidates:
		if FileAccess.file_exists(c):
			return ProjectSettings.globalize_path(c) if c.begins_with("user://") else c
	return ""


static func _ext_of(url: String) -> String:
	if not (url.begins_with("http://") or url.begins_with("https://")):
		return ""
	var p := url
	var q := p.find("?")
	if q >= 0:
		p = p.substr(0, q)
	return p.get_extension().to_lower()


static func play(player: AudioStreamPlayer3D, name: String) -> bool:
	wake()
	if not _by_name.has(name):
		return false
	var key := player.get_instance_id()
	var ps: Stream = _players.get(key)
	if ps != null and (not is_instance_valid(ps.player) or ps.player != player or ps.station_name != name):
		ps.stop()
		_players.erase(key)
		ps = null
	if ps == null:
		ps = Stream.new()
		ps.player = player
		ps.station_name = name
		ps.station = _by_name[name]
		_players[key] = ps
	ps.ensure_generator()
	if not ps.begun() and ps.state != Stream.State.DEAD:
		_start(ps, _by_name[name])
	return ps.state == Stream.State.STARTING or ps.state == Stream.State.PLAYING


static func _start(ps: Stream, st: Dictionary) -> void:
	if ps.begun() or ps.state == Stream.State.DEAD:
		return
	var name_ := str(st.get("name", ""))
	var url := str(st.get("url", ""))
	if url == "":
		LOGS.log("station '%s' has no url" % ps.station_name)
		return
	if ps.error == "waiting for file":
		ps.error = ""
	var ff := tool("ffmpeg")
	if ff == "":
		request_download("ffmpeg")
		return
	if looks_youtube(url):
		var yt := tool("yt-dlp")
		if yt == "":
			request_download("yt-dlp")
			return
		# YouTube is cached to a local file first (see stream.gd), then looped like a local file
		ps.begin(url, ff, yt, PackedStringArray(["-stream_loop", "-1", "-re"]), true, maxf(host_desired(name_), 0.0))
		return
	var local := local_file(url)
	if local != "":
		if local.get_extension().to_lower() == "m3u":
			var u := Stream.first_url(FileAccess.get_file_as_string(local))
			if u == "":
				ps.error = "empty playlist"
				ps.state = Stream.State.DEAD
				LOGS.log("station '%s': empty playlist %s" % [ps.station_name, local])
				return
			if looks_youtube(u):
				request_download("yt-dlp")
				return
			ps.begin(u, ff, "", PackedStringArray())
			return
		ps.begin(local, ff, "", PackedStringArray(["-stream_loop", "-1", "-re"]), true, maxf(host_desired(name_), 0.0))
		return
	if _ext_of(url) == "m3u":
		ps.begin(url, ff, "", PackedStringArray())
		return
	if url.begins_with("http://") or url.begins_with("https://"):
		ps.begin(url, ff, "", PackedStringArray())
		return
	# A local path that is not there yet: wait quietly instead of failing (the Number
	# Stations recording may still be downloading).
	if ps.error != "waiting for file":
		ps.error = "waiting for file"
		LOGS.log("station '%s': waiting for %s" % [ps.station_name, url])


## True when the station's content is seekable (local file or YouTube), so its
## position can be shared and matched. Live streams are played live by everyone.
static func is_seekable(st: Dictionary) -> bool:
	var url := str(st.get("url", ""))
	if looks_youtube(url):
		return true
	var local := local_file(url)
	return local != "" and local.get_extension().to_lower() != "m3u"


## Position of a player's stream for the host to broadcast.
static func position_of(player) -> float:
	if player == null:
		return 0.0
	var ps: Stream = _players.get(player.get_instance_id())
	return ps.position() if ps != null else 0.0


static func note_host_state(station: String, pos: float) -> void:
	if _by_name.has(station):
		_host_sync[station] = {"pos": pos, "at_ms": Time.get_ticks_msec()}


static func drop_host_sync(except_station: String = "") -> void:
	for k in _host_sync.keys():
		if str(k) != except_station:
			_host_sync.erase(k)


static func clear_host_sync() -> void:
	_host_sync.clear()


## Where the host should be right now for this station, -1 when it is not broadcasting it.
static func host_desired(station: String) -> float:
	var s: Variant = _host_sync.get(station)
	if s == null:
		return -1.0
	var age := float(Time.get_ticks_msec() - int(s["at_ms"])) / 1000.0
	if age > 120.0:
		return -1.0
	return float(s["pos"]) + age


## ---- multiplayer station sharing -------------------------------------------------

static func share_enabled() -> bool:
	return setting_bool("syncstationsfromhost", true)


static func is_host_list() -> bool:
	return _local_backup != null


static func snapshot() -> Dictionary:
	return {"v": 1, "stations": _stations.duplicate(true)}


static func _safe_shared_url(u: String) -> bool:
	if u == "" or u.length() > 800:
		return false
	if u.contains(" ") or u.contains("	") or u.contains("\n") or u.contains("\r"):
		return false
	var l := u.to_lower()
	if l.begins_with("http://") or l.begins_with("https://"):
		return true
	if u.contains("://"):
		return false
	# local path: relative only, no going up, no drive letters
	if u.begins_with("/") or u.contains(":") or u.contains("\\") or u.contains(".."):
		return false
	return true


## Host broadcast: clients replace their station list with the host's for this session.
static func apply_host_snapshot(snap: Variant) -> void:
	wake()
	if not share_enabled():
		return
	if not snap is Dictionary:
		return
	var raw: Variant = (snap as Dictionary).get("stations", [])
	if not raw is Array:
		return
	var list: Array = []
	var by: Dictionary = {}
	for e in (raw as Array):
		if not e is Dictionary:
			continue
		var name_ := str((e as Dictionary).get("name", "")).strip_edges()
		if name_ == "" or name_.length() > 40 or name_.to_lower() in BUILTIN or by.has(name_):
			continue
		if name_.contains("|") or name_.contains("="):
			continue
		var url := str((e as Dictionary).get("url", "")).strip_edges()
		if not _safe_shared_url(url):
			LOGS.log("ignored unsafe station url from host for '%s'" % name_)
			continue
		var is_fm := bool((e as Dictionary).get("fm", false))
		var freq := float((e as Dictionary).get("freq", 0.0))
		if is_fm:
			freq = snappedf(clampf(freq, FM_MIN, FM_MAX), FM_STEP)
		else:
			freq = snappedf(clampf(freq, AM_MIN, AM_MAX), AM_STEP)
		var tol := clampf(float((e as Dictionary).get("tol", 0.5 if is_fm else 10.0)), 0.0, 20.0)
		var st := {"name": name_, "fm": is_fm, "freq": freq, "url": url, "tol": tol}
		list.append(st)
		by[name_] = st
	if _local_backup == null:
		_local_backup = [_stations.duplicate(true), _by_name.duplicate(true)]
	if _stations == list:
		return
	_stations = list
	_by_name = by
	_cleanup_players()
	LOGS.log("using %d stations from the host" % list.size())


static func restore_local() -> void:
	if _local_backup == null:
		return
	_stations = _local_backup[0]
	_by_name = _local_backup[1]
	_local_backup = null
	_cleanup_players()
	LOGS.log("back to local stations (%d)" % _stations.size())


static func _cleanup_players() -> void:
	for key in _players.keys():
		var ps: Stream = _players[key]
		if not _by_name.has(ps.station_name):
			ps.stop()
			_players.erase(key)


static func release(player) -> void:
	if player == null:
		return
	var key: int = player.get_instance_id()
	var ps: Stream = _players.get(key)
	if ps != null:
		ps.stop()
		_players.erase(key)


static func pump() -> void:
	if _players.is_empty():
		return
	for key in _players.keys():
		var ps: Stream = _players[key]
		if not is_instance_valid(ps.player):
			ps.stop()
			_players.erase(key)
			continue
		var st: Variant = _by_name.get(ps.station_name)
		if st == null:
			# the station list changed under it (host stations arrived / left)
			ps.stop()
			_players.erase(key)
			continue
		if ps.begun() and (ps.state == Stream.State.PLAYING or ps.state == Stream.State.STARTING) and is_seekable(st):
			var want := host_desired(ps.station_name)
			if want >= 0.0 and absf(ps.position() - want) > 1.5 and Time.get_ticks_msec() - ps.restarted_ms > 3000:
				LOGS.log("'%s': following the host to %.1f s" % [ps.station_name, want])
				ps.restart(want)
		ps.pump()


static func shutdown() -> void:
	for key in _players.keys():
		var ps: Stream = _players[key]
		ps.stop()
	_players.clear()


static func debug_stats(player) -> Dictionary:
	if player == null:
		return {}
	var ps: Stream = _players.get(player.get_instance_id())
	if ps == null:
		return {}
	return {"state": ps.state, "bytes": ps.bytes_in, "frames": ps.frames_pushed, "error": ps.error, "station": ps.station_name, "pos": ps.position()}
