extends "res://addons/tld_items/tld_radio.gd"
## CustomRadio: extends the game's radio node so the stations from
## user://CustomRadio/stations.cfg appear on the dial and play through streams.

const CR := preload("res://mods-unpacked/salmon85-CustomRadio/custom_radio.gd")


func _ready() -> void:
	CR.wake()
	super._ready()


## The band's station table: the game's own stations plus the configured ones.
func _station_list(is_fm: bool) -> Array:
	var out: Array = []
	for s in (FM if is_fm else AM):
		out.append(s)
	for s in CR.stations_for_band(is_fm):
		out.append(s)
	return out


func _avail(name_: String) -> bool:
	if name_ == CUSTOM.STATION:
		return true
	if CR.is_station(name_):
		return true
	return _found_tracks.has(name_)


func _process(_dt: float) -> void:
	_move_pointer()
	if mount and is_instance_valid(mount):
		for p in [_ch, _ch2, _static]:
			(p as Node3D).global_position = mount.global_position
	var lit: bool = on
	if _scale and lit != _scale_lit and is_instance_valid(_scale):
		_scale_lit = lit
		_scale.material_override = _scale_on if lit else _scale_off
	if not lit:
		station = -1
		_heard = ""
		for p in [_ch, _ch2, _static]:
			if (p as AudioStreamPlayer3D).playing:
				(p as AudioStreamPlayer3D).stop()
		_ch_path = ""
		_ch2_path = ""
		CR.release(_ch)
		CR.release(_ch2)
		return

	var f: float = frequency()
	var is_fm: bool = fm
	var list: Array = _station_list(is_fm)
	var frt: float = FRT_FM if is_fm else FRT_AM
	var best: int = -1
	var second: int = -1
	var bd: float = INF
	var sd: float = INF
	for i in list.size():
		var nm: String = str(list[i][0])
		var d: float = absf(float(list[i][1]) - f)
		if nm == CUSTOM.STATION:
			if d >= frt:
				continue
			if CUSTOM.now_on()[2] == null and CUSTOM.is_empty():
				continue
		elif not _avail(nm):
			continue
		if d < bd:
			second = best
			sd = bd
			best = i
			bd = d
		elif d < sd:
			second = i
			sd = d
	var c1: float = clampf(inverse_lerp(frt, 0.0, bd), 0.0, 1.0) if best >= 0 else 0.0
	var c2: float = clampf(inverse_lerp(frt, 0.0, sd), 0.0, 1.0) if second >= 0 else 0.0
	station = best if is_fm and c1 > 0.0 else -1
	_heard = str(list[best][0]) if best >= 0 and c1 > 0.0 else ""
	var gain: float = float(volume) / float(VOLUME_STEPS)
	_ch_path = _play(_ch, str(list[best][0]) if best >= 0 and c1 > 0.0 else "", _ch_path, c1 * gain)
	_ch2_path = _play(_ch2, str(list[second][0]) if second >= 0 and c2 > 0.0 else "", _ch2_path, c2 * gain)
	if _fixed_db:
		_static.volume_db = -80.0
	else:
		_level(_static, (1.0 - maxf(c1, c2)) * gain * 0.6)
	if _static.stream and not _static.playing:
		_static.play()


func _play(p: AudioStreamPlayer3D, folder: String, was: String, level: float) -> String:
	if folder != "" and CR.is_station(folder):
		if CR.play(p, folder):
			if not (_fixed_db and p == _ch):
				_level(p, level)
			return folder
		return ""
	if CR.is_station(was):
		CR.release(p)
		if p.playing:
			p.stop()
		if folder == "":
			return ""
	return super._play(p, folder, was, level)


func aim_value(what: String) -> String:
	var s: String = super.aim_value(what)
	if what == "Tune" and _heard != "" and CR.is_station(_heard):
		s += "  -  " + _heard
	return s


func tune_to(name_: String) -> void:
	if CR.is_station(name_):
		var st: Dictionary = CR.station(name_)
		if bool(st.get("fm", true)):
			_apply(MENU_VOLUME, true, inverse_lerp(FM_MIN, FM_MAX, float(st.get("freq", 95.0))))
		else:
			_apply(MENU_VOLUME, false, inverse_lerp(AM_MIN, AM_MAX, float(st.get("freq", 1000.0))))
		_fixed_db = true
		return
	super.tune_to(name_)


func get_net_state() -> Array:
	if _heard != "" and CR.is_station(_heard):
		# the station name and our stream's position travel in the radio's normal net state
		var pos: float = snappedf(CR.position_of(_ch), 0.1)
		return [volume, fm, snappedf(dial, 0.0001), _heard, "", pos, 0, 0]
	return super.get_net_state()


func apply_net_state(state: Array, age: = 0.0) -> void:
	if state.size() < 8 or Time.get_ticks_msec() < _local_until:
		return
	var heard: String = str(state[3])
	if CR.is_station(heard):
		_apply(clampi(int(state[0]), 0, VOLUME_STEPS), bool(state[1]), clampf(float(state[2]), 0.0, 1.0))
		CR.note_host_state(heard, float(state[5]) + age)
		CR.drop_host_sync(heard)
		return
	CR.drop_host_sync()
	super.apply_net_state(state, age)
