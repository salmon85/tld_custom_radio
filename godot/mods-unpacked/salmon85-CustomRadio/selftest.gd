extends Node
## Developer self-tests.
##   TLDCR_SELFTEST=1   single process: tunes a radio to each configured station, checks audio,
##                      host-position seeking and station-list snapshot validation.
##   TLDCR_MP=host      starts a world, hosts a LAN game, spawns a client process and checks
##                      station-list sync and stream-position sync over the game's Net.
##   --tldcr-mp-client  (spawned by the host) joins, follows the host, reports back.
## Results: user://CustomRadio/selftest.txt, mp_host_result.txt, mp_client_result.txt

const CR := preload("res://mods-unpacked/salmon85-CustomRadio/custom_radio.gd")

const OUT := "user://CustomRadio/selftest.txt"
const MP_HOST_OUT := "user://CustomRadio/mp_host_result.txt"
const MP_CLIENT_OUT := "user://CustomRadio/mp_client_result.txt"
const WORLD := "res://addons/tld_items/tld_world.tscn"
const RADIO_PATH := "res://addons/tld_items/tld_radio.gd"
const MAX_STATIONS := 4
const PORT := 7895

var mode := "test"

var _lines: Array[String] = []
var _fails := 0
var _radio: Node3D = null
var _replies: Dictionary = {}
var _seq := 0
var _saved_settings: Dictionary = {}
var _client_state: String = ""


func _check(what: String, ok: bool, info: String = "") -> void:
	_lines.append("%s  %s  %s" % ["OK  " if ok else "FAIL", what, info])
	if not ok:
		_fails += 1
	print("[CustomRadio selftest] ", _lines[-1])


func _ready() -> void:
	match mode:
		"test":
			await _wait_for_tool("ffmpeg", 240.0)
			await _run()
			CR.shutdown()
			_write(OUT)
			get_tree().quit(1 if _fails else 0)
		"mp_host":
			await _run_mp_host()
			_restore_settings()
			_write(MP_HOST_OUT)
			get_tree().quit(1 if _fails else 0)
		"mp_client":
			await _run_mp_client()
		_:
			get_tree().quit(0)


func _seconds(t: float) -> void:
	await get_tree().create_timer(t, true, true).timeout


func _wait_for_tool(name: String, timeout: float) -> bool:
	var t0 := Time.get_ticks_msec()
	while Time.get_ticks_msec() - t0 < timeout * 1000.0:
		if CR.tool(name) != "":
			_check("tool " + name, true, CR.tool(name))
			return true
		await get_tree().create_timer(0.5).timeout
	_check("tool " + name, false, "not found after %d s" % int(timeout))
	return false


func _write(path: String) -> void:
	DirAccess.make_dir_recursive_absolute(ProjectSettings.globalize_path("user://CustomRadio"))
	var f := FileAccess.open(path, FileAccess.WRITE)
	if f != null:
		f.store_string("\n".join(_lines) + "\n")
		f.close()
	print("[CustomRadio selftest] done: %d failed" % _fails)


func _client_log(line: String) -> void:
	DirAccess.make_dir_recursive_absolute(ProjectSettings.globalize_path("user://CustomRadio"))
	var f := FileAccess.open(MP_CLIENT_OUT, FileAccess.READ_WRITE)
	if f == null:
		f = FileAccess.open(MP_CLIENT_OUT, FileAccess.WRITE)
	if f != null:
		f.seek_end()
		f.store_line(line)
		f.close()


# ---------------------------------------------------------------- single process test

func _run() -> void:
	CR.wake()
	var names: Array = CR.station_names()
	_check("config has stations", names.size() > 0, str(names))
	if names.is_empty():
		return
	var radio_script := load(RADIO_PATH) as Script
	_check("radio script loads", radio_script != null)
	if radio_script == null:
		return
	var r := Node3D.new()
	r.set_script(radio_script)
	add_child(r)
	await get_tree().process_frame
	_check("script extension active", r.has_method("_station_list"))
	var snd := r.get_node_or_null("Sound") as AudioStreamPlayer3D
	_check("sound player exists", snd != null)
	if snd == null:
		return

	var tested := 0
	for nm in names:
		if tested >= MAX_STATIONS:
			break
		tested += 1
		var name_ := str(nm)
		var st: Dictionary = CR.station(name_)
		var is_fm := bool(st.get("fm", false))
		var freq := float(st.get("freq", 1000.0))
		var dial := inverse_lerp(CR.FM_MIN, CR.FM_MAX, freq) if is_fm else inverse_lerp(CR.AM_MIN, CR.AM_MAX, freq)
		# tune away first so every station starts fresh
		r.call("_apply", 10, is_fm, 1.0 if dial < 0.5 else 0.0)
		await _seconds(0.3)
		r.call("_apply", 10, is_fm, dial)
		var got := float(r.call("frequency"))
		_check("%s: tunes" % name_, absf(got - freq) < 0.25, "%.2f" % got)
		var ok := false
		var t0 := Time.get_ticks_msec()
		var stats := {}
		while Time.get_ticks_msec() - t0 < 25000:
			await get_tree().process_frame
			stats = CR.debug_stats(snd)
			if str(r.get("_heard")) == name_ and snd.playing and int(stats.get("frames", 0)) > 44100:
				ok = true
				break
			if int(stats.get("state", 0)) == 4:
				break
		_check("%s: plays" % name_, ok, "heard=%s frames=%s bytes=%s error=%s" % [str(r.get("_heard")), str(stats.get("frames", -1)), str(stats.get("bytes", -1)), str(stats.get("error", ""))])
		if tested == 1:
			r.call("_apply", 10, is_fm, 1.0 if dial < 0.5 else 0.0)
			await _seconds(1.0)
			var after := CR.debug_stats(snd)
			_check("tuned away: stream stopped", not snd.playing and after.is_empty(), "playing=%s stats=%s" % [str(snd.playing), str(after)])

	# host-position sync: a received net state should seek a seekable station and pull it back on drift
	if CR.is_station("TestLocal"):
		var st: Dictionary = CR.station("TestLocal")
		var is_fm := bool(st.get("fm", false))
		var freq := float(st.get("freq", 1000.0))
		var dial := inverse_lerp(CR.FM_MIN, CR.FM_MAX, freq) if is_fm else inverse_lerp(CR.AM_MIN, CR.AM_MAX, freq)
		r.call("_apply", 10, is_fm, 1.0 if dial < 0.5 else 0.0)
		await _seconds(0.3)
		r.call("apply_net_state", [10, is_fm, dial, "TestLocal", "", 25.0, 0, 0], 0.0)
		await _seconds(2.0)
		var s := CR.debug_stats(snd)
		_check("net state: stream starts at the host's position", str(r.get("_heard")) == "TestLocal" and absf(float(s.get("pos", 0.0)) - 27.0) < 2.5, "heard=%s pos=%.2f frames=%s" % [str(r.get("_heard")), float(s.get("pos", -1.0)), str(s.get("frames", -1))])
		r.call("apply_net_state", [10, is_fm, dial, "TestLocal", "", 70.0, 0, 0], 0.0)
		await _seconds(2.0)
		s = CR.debug_stats(snd)
		_check("net state: drift pulls the stream to the host", absf(float(s.get("pos", 0.0)) - 72.0) < 2.5, "pos=%.2f" % float(s.get("pos", -1.0)))
		r.call("_apply", 10, is_fm, 1.0 if dial < 0.5 else 0.0)
		await _seconds(0.5)
	# looping: if a LoopTest station is configured, play it past its length and check it keeps going
	if CR.is_station("LoopTest"):
		var ls: Dictionary = CR.station("LoopTest")
		var l_fm := bool(ls.get("fm", false))
		var l_freq := float(ls.get("freq", 1000.0))
		var l_dial := inverse_lerp(CR.FM_MIN, CR.FM_MAX, l_freq) if l_fm else inverse_lerp(CR.AM_MIN, CR.AM_MAX, l_freq)
		r.call("_apply", 10, l_fm, 1.0 if l_dial < 0.5 else 0.0)
		await _seconds(0.3)
		r.call("_apply", 10, l_fm, l_dial)
		var l_started := false
		var lt0 := Time.get_ticks_msec()
		var f0 := 0
		while Time.get_ticks_msec() - lt0 < 60000:
			await get_tree().process_frame
			var s0 := CR.debug_stats(snd)
			if str(r.get("_heard")) == "LoopTest" and snd.playing and int(s0.get("frames", 0)) > 88200:
				l_started = true
				f0 = int(s0.get("frames", 0))
				break
		_check("LoopTest: starts playing", l_started, str(CR.debug_stats(snd).get("error", "")))
		if l_started:
			var lt1 := Time.get_ticks_msec()
			var last := f0
			var grown := true
			while Time.get_ticks_msec() - lt1 < 72000:
				await get_tree().create_timer(2.0).timeout
				var s1 := CR.debug_stats(snd)
				if not snd.playing or int(s1.get("state", 0)) == 4 or int(s1.get("frames", 0)) <= last:
					grown = false
					break
				last = int(s1.get("frames", 0))
			_check("LoopTest: loops past the end", grown and last > f0 + 63 * 44100, "frames=%d (%.1f s of audio)" % [last, float(last) / 44100.0])
		r.call("_apply", 10, l_fm, 1.0 if l_dial < 0.5 else 0.0)
		await _seconds(0.5)
	# station-list snapshot validation and restore
	var local_before: Array = CR.station_names()
	CR.apply_host_snapshot({
		"v": 1,
		"stations": [
			{"name": "GoodOne", "fm": false, "freq": 1200.0, "url": "https://example.com/a.ogg", "tol": 15.0},
			{"name": "GoodLocal", "fm": true, "freq": 96.6, "url": "sub/a.mp3", "tol": 0.5},
			{"name": "BadScheme", "fm": false, "freq": 1200.0, "url": "javascript:alert(1)", "tol": 10.0},
			{"name": "BadAbsolute", "fm": false, "freq": 1200.0, "url": "C:/Windows/win.ini", "tol": 10.0},
			{"name": "BadUp", "fm": false, "freq": 1200.0, "url": "../secret.ogg", "tol": 10.0},
			{"name": "custom", "fm": false, "freq": 1200.0, "url": "https://example.com/b.ogg", "tol": 10.0},
			{"name": "GoodOne", "fm": false, "freq": 1200.0, "url": "https://example.com/dup.ogg", "tol": 10.0},
			"junk",
		],
	})
	_check("host snapshot: only valid stations kept", CR.station_names() == ["GoodOne", "GoodLocal"], str(CR.station_names()))
	_check("host snapshot: station usable on the dial", CR.stations_for_band(true).size() == 1 and CR.stations_for_band(false).size() == 1, str(CR.stations_for_band(false)))
	CR.restore_local()
	_check("local stations back after the session", CR.station_names() == local_before, str(CR.station_names()))
	r.queue_free()


# ---------------------------------------------------------------- multiplayer test

func _get_node_ready(path: String) -> Node:
	while get_node_or_null(path) == null:
		await get_tree().process_frame
	return get_node_or_null(path)


func _restore_settings() -> void:
	var settings := get_node_or_null("/root/Settings")
	if settings == null:
		return
	for k in _saved_settings:
		settings.call("set_value", k, _saved_settings[k])
	settings.call("save_now")


func _make_radio() -> Node3D:
	var r := Node3D.new()
	r.name = "CRRadio"
	r.set_script(load(RADIO_PATH) as Script)
	get_tree().current_scene.add_child(r)
	return r


func _players_count(net: Node) -> int:
	var ps: Variant = net.get("players")
	return (ps as Dictionary).size() if ps is Dictionary else 0


func _client_peer(net: Node) -> int:
	var ps: Variant = net.get("players")
	if ps is Dictionary:
		for p in (ps as Dictionary).keys():
			if int(p) != 1:
				return int(p)
	return 0


func _ask_client(cmd: String, arg: Variant = null) -> Variant:
	var net := get_node_or_null("/root/Net")
	if net == null:
		return null
	var peer := _client_peer(net)
	if peer == 0:
		return null
	_seq += 1
	var id := _seq
	_mp_call.rpc_id(peer, cmd, id, arg)
	var t0 := Time.get_ticks_msec()
	while not _replies.has(id) and Time.get_ticks_msec() - t0 < 8000:
		await get_tree().process_frame
	var v: Variant = _replies.get(id)
	_replies.erase(id)
	return v


@rpc("authority", "call_remote", "reliable")
func _mp_call(cmd: String, seq: int, arg: Variant) -> void:
	var res: Variant = _client_do(cmd, arg)
	_mp_reply.rpc_id(1, seq, res)


@rpc("any_peer", "call_remote", "reliable")
func _mp_reply(seq: int, res: Variant) -> void:
	if multiplayer.get_remote_sender_id() == 1:
		return
	_replies[seq] = res


func _client_do(cmd: String, _arg: Variant) -> Variant:
	match cmd:
		"ping":
			return "pong"
		"leave":
			call_deferred("_client_leave")
			return "leaving"
		"state":
			var r := _radio
			var snd: AudioStreamPlayer3D = r.get_node_or_null("Sound") as AudioStreamPlayer3D if r != null else null
			var s: Dictionary = CR.debug_stats(snd) if snd != null else {}
			return {
				"ready": r != null and snd != null,
				"stations": CR.station_names(),
				"heard": str(r.get("_heard")) if r != null else "",
				"playing": snd.playing if snd != null else false,
				"frames": int(s.get("frames", 0)),
				"pos": float(s.get("pos", -1.0)),
				"stream_state": int(s.get("state", 0)),
				"is_host_list": CR.is_host_list(),
			}
	return null


func _client_leave() -> void:
	var net := get_node_or_null("/root/Net")
	if net != null:
		net.call("leave")


func _run_mp_host() -> void:
	await _wait_for_tool("ffmpeg", 180.0)
	var net := await _get_node_ready("/root/Net")
	var settings := await _get_node_ready("/root/Settings")
	for k in ["net/port", "net/player_name", "net/password"]:
		_saved_settings[k] = settings.call("get_value", k)
	settings.call("set_value", "net/port", PORT)
	settings.call("set_value", "net/player_name", "Host")
	settings.call("set_value", "net/password", "")
	CR.wake()
	_check("host config has stations", CR.station_names().size() >= 2, str(CR.station_names()))
	get_tree().change_scene_to_file(WORLD)
	await get_tree().scene_changed
	await _seconds(8.0)
	_radio = _make_radio()
	_radio.call("_apply", 0, false, 0.0)
	var err: Error = await net.call("host")
	_check("host: hosting", err == OK and bool(net.call("is_hosting")), error_string(err))
	var client_log := OS.get_user_data_dir().path_join("mp_client_godot.log")
	OS.create_process(OS.get_executable_path(), ["--headless", "--log-file", client_log, "--", "--tldcr-mp-client", "--tldcr-cfg=user://CustomRadio/mp_client.cfg"])
	var t0 := Time.get_ticks_msec()
	while _players_count(net) < 2 and Time.get_ticks_msec() - t0 < 120000:
		await get_tree().process_frame
	_check("client joined", _players_count(net) >= 2, str(_players_count(net)))
	if _players_count(net) < 2:
		return
	var ready := false
	t0 = Time.get_ticks_msec()
	while Time.get_ticks_msec() - t0 < 90000:
		var cr: Variant = await _ask_client("state")
		if cr is Dictionary and bool((cr as Dictionary).get("ready", false)):
			ready = true
			break
		await _seconds(1.0)
	_check("client in world with its radio", ready)
	var host_names: Array = CR.station_names()
	var c: Variant = await _ask_client("state")
	if c is Dictionary:
		var cd := c as Dictionary
		_check("client uses the host's station list", cd.get("stations", []) == host_names, "client=%s" % str(cd.get("stations", [])))
		_check("client sees it as the host's list", bool(cd.get("is_host_list", false)), "")
	# tune the host radio to the first station (local file, seekable)
	var name_ := str(host_names[0])
	var st: Dictionary = CR.station(name_)
	var is_fm := bool(st.get("fm", false))
	var freq := float(st.get("freq", 1000.0))
	var dial := inverse_lerp(CR.FM_MIN, CR.FM_MAX, freq) if is_fm else inverse_lerp(CR.AM_MIN, CR.AM_MAX, freq)
	_radio.call("_apply", 10, is_fm, dial)
	var snd := _radio.get_node_or_null("Sound") as AudioStreamPlayer3D
	var playing := false
	t0 = Time.get_ticks_msec()
	while Time.get_ticks_msec() - t0 < 25000:
		await get_tree().process_frame
		var s: Dictionary = CR.debug_stats(snd)
		if str(_radio.get("_heard")) == name_ and snd != null and snd.playing and int(s.get("frames", 0)) > 20000:
			playing = true
			break
	_check("host radio plays %s" % name_, playing)
	await _seconds(2.0)
	c = await _ask_client("state")
	var host_pos := CR.position_of(snd)
	if c is Dictionary:
		var cd := c as Dictionary
		_check("client tuned to the host's station", str(cd.get("heard", "")) == name_, "heard=%s want=%s" % [str(cd.get("heard", "")), name_])
		_check("client radio plays it", bool(cd.get("playing", false)) and int(cd.get("frames", 0)) > 0, "frames=%s state=%s" % [str(cd.get("frames", "")), str(cd.get("stream_state", ""))])
		var client_pos := float(cd.get("pos", -1.0))
		var diff := absf(client_pos - host_pos)
		_check("client stream position follows the host", diff < 2.5, "client=%.2f host=%.2f diff=%.2f" % [client_pos, host_pos, diff])
	# end the session: the client leaves and should go back to its own station list
	await _ask_client("leave")
	var cfile := ProjectSettings.globalize_path(MP_CLIENT_OUT)
	var text := ""
	var t1 := Time.get_ticks_msec()
	while Time.get_ticks_msec() - t1 < 12000:
		text = FileAccess.get_file_as_string(cfile) if FileAccess.file_exists(cfile) else ""
		if text.contains("restored ["):
			break
		await _seconds(0.5)
	_check("client restored its own stations after the session", text.contains("restored [\"ClientOnly\"]"), text.strip_edges().replace("\n", " | "))
	net.call("leave")
	await _seconds(1.0)
	CR.shutdown()
	if is_instance_valid(_radio):
		_radio.queue_free()


func _run_mp_client() -> void:
	var net := await _get_node_ready("/root/Net")
	var settings := await _get_node_ready("/root/Settings")
	settings.call("set_value", "net/player_name", "Client")
	settings.call("set_value", "net/password", "")
	CR.wake()
	_check("client local config", CR.station_names() == ["ClientOnly"], str(CR.station_names()))
	await get_tree().process_frame
	net.call("join", "127.0.0.1:%d" % PORT, "lan", "")
	var t0 := Time.get_ticks_msec()
	var in_world := false
	while Time.get_ticks_msec() - t0 < 150000:
		await get_tree().process_frame
		var scene := get_tree().current_scene
		if bool(net.call("is_online")) and scene != null and scene.scene_file_path == WORLD and _radio == null:
			_radio = _make_radio()
			_radio.call("_apply", 0, false, 0.0)
			in_world = true
			break
	_client_log("in_world=%s stations=%s" % [str(in_world), str(CR.station_names())])
	t0 = Time.get_ticks_msec()
	while bool(net.call("is_online")) and Time.get_ticks_msec() - t0 < 300000:
		await get_tree().process_frame
	await _seconds(1.0)
	_client_log("restored %s" % str(CR.station_names()))
	_client_log("done fails=%d" % _fails)
	CR.shutdown()
	if is_instance_valid(_radio):
		_radio.queue_free()
	await _seconds(1.0)
	get_tree().quit(1 if _fails else 0)
