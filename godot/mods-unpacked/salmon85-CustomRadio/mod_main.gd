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

var _net: Node = null
var _net_checked := false
var _asked := false


func _init() -> void:
	ModLoaderMod.install_script_extension(EXT_PATH)
	CR.setup(self)


func _ready() -> void:
	process_priority = -100
	CR.wake()
	if OS.get_name() == "Windows" and CR.setting_bool("autodownload", true):
		_http = HTTPRequest.new()
		_http.use_threads = true
		_http.request_completed.connect(_on_download_done)
		add_child(_http)
		_prepare_tools()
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


## ---- helper tool downloads (ffmpeg.exe / yt-dlp.exe on Windows) ---------------------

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
	var url := CR.FFMPEG_URL if name == "ffmpeg" else CR.YTDLP_URL
	var dest := CR.BIN_DIR + ("/ffmpeg.exe" if name == "ffmpeg" else "/yt-dlp.exe")
	DirAccess.make_dir_recursive_absolute(ProjectSettings.globalize_path(CR.BIN_DIR))
	if FileAccess.file_exists(dest):
		_start_next()
		return
	_busy = name
	_current = name
	_http.download_file = ProjectSettings.globalize_path(dest)
	LOGS.log("downloading %s to %s (~%d MB)" % [name, dest, 83 if name == "ffmpeg" else 24])
	var err := _http.request(url)
	if err != OK:
		LOGS.log("download request for %s failed: %d" % [name, err])
		_busy = ""
		_current = ""


func _on_download_done(result: int, code: int, _headers: PackedStringArray, _body: PackedByteArray) -> void:
	var name := _current
	_busy = ""
	_current = ""
	if result == HTTPRequest.RESULT_SUCCESS and code == 200:
		LOGS.log("downloaded " + name)
	else:
		LOGS.log("download of %s failed (result %d, http %d)" % [name, result, code])
	_start_next()
