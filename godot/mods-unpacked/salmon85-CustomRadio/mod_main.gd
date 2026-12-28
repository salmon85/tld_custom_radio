extends Node
## CustomRadio mod entry. The mod loader instantiates this at startup, before the game's autoloads.

const CR := preload("res://mods-unpacked/salmon85-CustomRadio/custom_radio.gd")
const LOGS := preload("res://mods-unpacked/salmon85-CustomRadio/logs.gd")
const SELFTEST := preload("res://mods-unpacked/salmon85-CustomRadio/selftest.gd")

const EXT_PATH := "res://mods-unpacked/salmon85-CustomRadio/extensions/tld_radio.gd"

var _http: HTTPRequest = null
var _busy := ""
var _queue: Array[String] = []
var _current := ""
var _current_dest := ""
var _current_part := false

var _net: Node = null
var _net_checked := false
var _asked := false


func _init() -> void:
	ModLoaderMod.install_script_extension(EXT_PATH)
	CR.setup(self)


func _ready() -> void:
	process_priority = -100
	CR.wake()
	if CR.setting_bool("autodownload", true):
		_http = HTTPRequest.new()
		_http.use_threads = true
		_http.request_completed.connect(_on_download_done)
		add_child(_http)
		if OS.get_name() == "Windows":
			_prepare_tools()
		_prepare_number_stations()
	var mode := _selftest_mode()
	if mode != "":
		var t := SELFTEST.new()
		t.name = "CustomRadioSelfTest"
		t.mode = mode
		add_child(t)


func _selftest_mode() -> String:
	for a in OS.get_cmdline_user_args():
		if str(a) == "--tldcr-mp-client":
			return "mp_client"
	var mp := OS.get_environment("TLDCR_MP")
	if mp == "host" or mp == "client":
		return "mp_" + mp
	if OS.get_environment("TLDCR_SELFTEST") == "1":
		return "test"
	return ""


func _process(_dt: float) -> void:
	CR.pump()
	if not _net_checked:
		_net_checked = true
		_hook_net()


func _exit_tree() -> void:
	CR.shutdown()


## ---- game Net (alapok_net) hooks and station sharing --------------------------------

func _hook_net() -> void:
	_net = get_node_or_null("/root/Net")
	if _net == null:
		_net_checked = false
		return
	if _net.has_signal("players_changed") and not _net.is_connected("players_changed", _on_players_changed):
		_net.connect("players_changed", _on_players_changed)
		_net.connect("session_started", _on_session_started)
		_net.connect("session_ended", _on_session_ended)


func _online() -> bool:
	return _net != null and bool(_net.call("is_online"))


func _is_server() -> bool:
	return _net != null and bool(_net.call("is_server"))


func _on_session_started(hosting: bool) -> void:
	_asked = false
	if hosting:
		# our own list is the one this session uses
		CR.restore_local()
		CR.clear_host_sync()
		_send_stations()
	elif CR.share_enabled():
		_ask_stations()


func _on_players_changed() -> void:
	if not _online():
		return
	if _is_server():
		_send_stations()
	elif CR.share_enabled() and not _asked:
		_ask_stations()


func _on_session_ended(_reason: String = "") -> void:
	_asked = false
	CR.restore_local()
	CR.clear_host_sync()


func _send_stations() -> void:
	if not CR.share_enabled() or not _online():
		return
	_cr_stations.rpc(CR.snapshot())


func _ask_stations() -> void:
	if not _online():
		return
	_asked = true
	_cr_ask.rpc_id(1)


@rpc("authority", "call_remote", "reliable")
func _cr_stations(snap: Variant) -> void:
	if _is_server():
		return
	CR.apply_host_snapshot(snap)


@rpc("any_peer", "call_remote", "reliable")
func _cr_ask() -> void:
	if not _is_server() or not CR.share_enabled():
		return
	var sender := multiplayer.get_remote_sender_id()
	if sender > 0:
		_cr_stations.rpc_id(sender, CR.snapshot())


## ---- downloads: helper tools (ffmpeg.exe / yt-dlp.exe on Windows) + Number Stations ogg --

func _prepare_number_stations() -> void:
	if not FileAccess.file_exists(CR.NUMBER_STATIONS_PATH):
		download_tool("number_stations")


func _prepare_tools() -> void:
	if CR.tool("ffmpeg") == "":
		download_tool("ffmpeg")
	if CR.needs_ytdlp() and CR.tool("yt-dlp") == "":
		download_tool("yt-dlp")


func download_tool(name: String) -> void:
	if _http == null:
		return
	if name == _busy or name in _queue or name == _current:
		return
	_queue.append(name)
	_start_next()


func _start_next() -> void:
	if _busy != "" or _queue.is_empty():
		return
	var name: String = _queue.pop_front()
	var url := ""
	var dest := ""
	if name == "ffmpeg":
		url = CR.FFMPEG_URL
		dest = ProjectSettings.globalize_path(CR.BIN_DIR + "/ffmpeg.exe")
	elif name == "yt-dlp":
		url = CR.YTDLP_URL
		dest = ProjectSettings.globalize_path(CR.BIN_DIR + "/yt-dlp.exe")
	elif name == "number_stations":
		url = CR.NUMBER_STATIONS_URL
		dest = ProjectSettings.globalize_path(CR.NUMBER_STATIONS_PATH)
	else:
		_start_next()
		return
	DirAccess.make_dir_recursive_absolute(dest.get_base_dir())
	if name != "number_stations" and FileAccess.file_exists(dest):
		_start_next()
		return
	_busy = name
	_current = name
	_current_dest = dest
	_current_part = name == "number_stations"
	_http.download_file = dest + ".part" if _current_part else dest
	var mb := 83 if name == "ffmpeg" else (24 if name == "yt-dlp" else 130)
	LOGS.log("downloading %s to %s (~%d MB)" % [name, dest, mb])
	var err := _http.request(url)
	if err != OK:
		LOGS.log("download request for %s failed: %d" % [name, err])
		_busy = ""
		_current = ""


func _on_download_done(result: int, code: int, _headers: PackedStringArray, _body: PackedByteArray) -> void:
	var name := _current
	var dest := _current_dest
	var was_part := _current_part
	_busy = ""
	_current = ""
	_current_dest = ""
	_current_part = false
	var part := dest + ".part"
	if result == HTTPRequest.RESULT_SUCCESS and code == 200:
		if was_part:
			if FileAccess.file_exists(dest):
				DirAccess.remove_absolute(dest)
			if DirAccess.rename_absolute(part, dest) == OK:
				var fa := FileAccess.open(dest, FileAccess.READ)
				var mb := fa.get_length() / 1048576 if fa != null else -1
				if fa != null:
					fa.close()
				LOGS.log("downloaded %s (%d MB)" % [name, mb])
			else:
				LOGS.log("could not move " + part + " into place")
		else:
			LOGS.log("downloaded " + name)
	else:
		LOGS.log("download of %s failed (result %d, http %d)" % [name, result, code])
		if was_part and FileAccess.file_exists(part):
			DirAccess.remove_absolute(part)
	_start_next()
