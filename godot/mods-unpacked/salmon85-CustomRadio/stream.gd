extends RefCounted
## One playing stream: runs ffmpeg (or yt-dlp then ffmpeg) in a worker thread, reads raw
## stereo float PCM from its stdout and feeds it into the player's AudioStreamGenerator.

const LOGS := preload("res://mods-unpacked/salmon85-CustomRadio/logs.gd")

const RATE := 44100
const CHANNELS := 2
const BYTES_PER_FRAME := 8
const MAX_RING := 2 * 1024 * 1024
const READ_CHUNK := 16384

enum State { FRESH, WAITING, STARTING, PLAYING, DEAD }

var player: AudioStreamPlayer3D = null
var station_name := ""
var station: Dictionary = {}
var state: int = State.FRESH
var error := ""

var stream: AudioStreamGenerator = null
var _thread: Thread = null
var _pid := -1
var _mu := Mutex.new()
var _ring := PackedByteArray()
var _ring_head := 0
var _stop := false
var _input := ""
var _resolved := ""
var _pre := PackedStringArray()
var _ffmpeg := ""
var _ytdlp := ""
var _begun := false
var _seek := 0.0
var _seekable := false

var bytes_in := 0
var frames_pushed := 0
var started_ms := 0
var restarted_ms := 0


func ensure_generator() -> void:
	if player == null:
		return
	if stream == null:
		stream = AudioStreamGenerator.new()
		stream.mix_rate = RATE
		stream.buffer_length = 0.5
	if player.stream != stream:
		player.stream = stream
	if not player.playing:
		player.play()
		started_ms = Time.get_ticks_msec()


func begun() -> bool:
	return _begun


func begin(input_url: String, ffmpeg_path: String, ytdlp_path: String, pre_args: PackedStringArray, seekable: bool = false, seek_seconds: float = 0.0) -> void:
	if _begun:
		return
	_begun = true
	_input = input_url
	_ffmpeg = ffmpeg_path
	_ytdlp = ytdlp_path
	_pre = pre_args
	_seekable = seekable
	_seek = maxf(seek_seconds, 0.0)
	_stop = false
	started_ms = Time.get_ticks_msec()
	state = State.STARTING
	_thread = Thread.new()
	_thread.start(_run)


## Seconds into the (seekable) content this stream is now, 0 when the source is live or unknown.
func position() -> float:
	if state == State.FRESH or state == State.DEAD or not _seekable:
		return 0.0
	return _seek + float(Time.get_ticks_msec() - started_ms) / 1000.0


## Jump the stream to another position without stopping the player (used to follow the host).
func restart(seek_pos: float) -> void:
	if not _begun or state == State.DEAD:
		return
	_kill_process()
	_seek = maxf(seek_pos, 0.0)
	started_ms = Time.get_ticks_msec()
	restarted_ms = started_ms
	_stop = false
	state = State.STARTING
	_thread = Thread.new()
	_thread.start(_run)


func _fail(msg: String) -> void:
	error = msg
	state = State.DEAD
	LOGS.log("stream '%s' failed: %s" % [station_name, msg])


func _run() -> void:
	var first := true
	while not _stop:
		var src := _input
		if _ext_of_url(src) == "m3u":
			if _resolved == "":
				var text := fetch_text(src)
				if text == "":
					_fail("could not read playlist " + src)
					return
				_resolved = first_url(text)
				if _resolved == "":
					_fail("no url in playlist " + src)
					return
			src = _resolved
		if is_youtube(src):
			# YouTube audio is fetched once into user://CustomRadio/cache and then played
			# from disk, so ffmpeg can loop it seamlessly like any local file.
			if _ytdlp == "":
				_fail("yt-dlp is missing")
				return
			var cached := _yt_cache_lookup(src)
			if cached == "":
				cached = _yt_download(src)
				if cached == "":
					return
			src = cached
		var args := PackedStringArray(["-hide_banner", "-nostdin", "-loglevel", "error"])
		args.append_array(_pre)
		if _seekable:
			# reconnects pick the content up where it is now; ffmpeg loops -ss around file ends
			var seek := _seek if first else position()
			if seek > 0.05:
				args.append_array(["-ss", "%.3f" % seek])
		first = false
		args.append_array(["-i", src, "-vn", "-sn", "-dn", "-f", "f32le", "-acodec", "pcm_f32le", "-ac", str(CHANNELS), "-ar", str(RATE), "-"])
		var res: Dictionary = OS.execute_with_pipe(_ffmpeg, args, false)
		if res.is_empty():
			_fail("could not start ffmpeg: " + _ffmpeg)
			return
		_pid = int(res.get("pid", -1))
		var pipe := res.get("stdio") as FileAccess
		if pipe == null:
			_fail("ffmpeg has no stdout pipe")
			return
		# Godot opens these pipes non-blocking on both Linux and Windows, so an empty
		# read only means "nothing yet". get_length() tells how much is waiting, and
		# the process check tells when the stream is really over.
		while not _stop:
			_mu.lock()
			var pending: int = _ring.size() - _ring_head
			_mu.unlock()
			if pending > MAX_RING:
				OS.delay_msec(15)
				continue
			var avail: int = pipe.get_length()
			if avail <= 0:
				if _pid > 0 and not OS.is_process_running(_pid):
					# one last look after the process ended, then this connection is done
					var rest: PackedByteArray = pipe.get_buffer(READ_CHUNK)
					if rest.is_empty():
						break
					avail = rest.size()
					_mu.lock()
					_ring.append_array(rest)
					_mu.unlock()
					bytes_in += rest.size()
					continue
				OS.delay_msec(5)
				continue
			var chunk: PackedByteArray = pipe.get_buffer(mini(avail, READ_CHUNK))
			if chunk.is_empty():
				OS.delay_msec(5)
				continue
			_mu.lock()
			_ring.append_array(chunk)
			_mu.unlock()
			bytes_in += chunk.size()
		if _stop:
			break
		# the stream ended (or a relay dropped the connection): start it again shortly
		OS.delay_msec(400)


func pump() -> void:
	if state == State.DEAD or state == State.FRESH:
		return
	if not is_instance_valid(player):
		stop()
		return
	var pb := player.get_stream_playback() as AudioStreamGeneratorPlayback
	if pb == null:
		return
	var avail := pb.get_frames_available()
	if avail <= 0:
		return
	_mu.lock()
	var have: int = _ring.size() - _ring_head
	var take: int = mini(have, avail * BYTES_PER_FRAME)
	take -= take % BYTES_PER_FRAME
	var chunk := PackedByteArray()
	if take > 0:
		chunk = _ring.slice(_ring_head, _ring_head + take)
		_ring_head += take
		if _ring_head >= 65536:
			_ring = _ring.slice(_ring_head)
			_ring_head = 0
	_mu.unlock()
	if take <= 0:
		return
	var fa := chunk.to_float32_array()
	var n := fa.size() >> 1
	if n <= 0:
		return
	var frames := PackedVector2Array()
	frames.resize(n)
	for i in n:
		frames[i] = Vector2(fa[i * 2], fa[i * 2 + 1])
	pb.push_buffer(frames)
	frames_pushed += n
	if state == State.STARTING and frames_pushed > 0:
		state = State.PLAYING


func stop() -> void:
	_kill_process()
	_mu.lock()
	_ring = PackedByteArray()
	_ring_head = 0
	_mu.unlock()
	if is_instance_valid(player) and stream != null and player.stream == stream:
		player.stop()
	state = State.FRESH


func _kill_process() -> void:
	_stop = true
	if _pid > 0:
		if OS.is_process_running(_pid):
			OS.kill(_pid)
		_pid = -1
	if _thread != null:
		if _thread.is_started():
			_thread.wait_to_finish()
		_thread = null


func _yt_cache_dir() -> String:
	return ProjectSettings.globalize_path("user://CustomRadio/cache")


func _yt_cache_lookup(url: String) -> String:
	var dir := _yt_cache_dir()
	if not DirAccess.dir_exists_absolute(dir):
		return ""
	var prefix := "yt_" + str(hash(url)) + "."
	for f in DirAccess.get_files_at(dir):
		if str(f).begins_with(prefix):
			var full := dir.path_join(str(f))
			var fa := FileAccess.open(full, FileAccess.READ)
			if fa != null:
				var sz := fa.get_length()
				fa.close()
				if sz > 50000:
					return full
	return ""


func _yt_download(url: String) -> String:
	DirAccess.make_dir_recursive_absolute(_yt_cache_dir())
	var tmpl := _yt_cache_dir() + "/yt_" + str(hash(url)) + ".%(ext)s"
	var out: Array = []
	var code := OS.execute(_ytdlp, ["-f", "bestaudio/best", "--no-playlist", "--no-warnings", "-o", tmpl, url], out, true)
	var got := _yt_cache_lookup(url)
	if code != 0 or got == "":
		var err_text := str(out[0]) if not out.is_empty() else ""
		_fail("yt-dlp could not get " + url + " (exit %d): %s" % [code, err_text.strip_edges().right(300)])
		return ""
	LOGS.log("cached " + url + " as " + got.get_file())
	return got


static func is_youtube(u: String) -> bool:
	var l := u.to_lower()
	return l.contains("youtube.com/") or l.contains("youtu.be/") or l.contains("youtube.com")


static func _ext_of_url(u: String) -> String:
	if not (u.begins_with("http://") or u.begins_with("https://")):
		return ""
	var path := u
	var q := path.find("?")
	if q >= 0:
		path = path.substr(0, q)
	return path.get_extension().to_lower()


static func first_url(text: String) -> String:
	for raw in text.split("\n"):
		var line := raw.strip_edges()
		if line == "" or line.begins_with("#"):
			continue
		if line.begins_with("http://") or line.begins_with("https://"):
			return line
	return ""


static func _split_url(url: String) -> Dictionary:
	var rest := url
	var tls := false
	if rest.begins_with("https://"):
		tls = true
		rest = rest.substr(8)
	elif rest.begins_with("http://"):
		rest = rest.substr(7)
	else:
		return {}
	var slash := rest.find("/")
	var hostport := rest if slash < 0 else rest.substr(0, slash)
	var path := "/" if slash < 0 else rest.substr(slash)
	var port := 443 if tls else 80
	var colon := hostport.rfind(":")
	if colon > 0:
		port = int(hostport.substr(colon + 1))
		hostport = hostport.substr(0, colon)
	if hostport == "":
		return {}
	return {"host": hostport, "port": port, "path": path, "tls": tls}


## Blocking HTTP GET (used on the worker thread to read .m3u playlists). Follows redirects.
func fetch_text(url: String) -> String:
	var u := url
	for _hop in 5:
		var parts := _split_url(u)
		if parts.is_empty():
			return ""
		var tls := bool(parts["tls"])
		var c := HTTPClient.new()
		var err := c.connect_to_host(str(parts["host"]), int(parts["port"]), TLSOptions.client() if tls else null)
		if err != OK:
			return ""
		var t0 := Time.get_ticks_msec()
		while c.get_status() in [HTTPClient.STATUS_RESOLVING, HTTPClient.STATUS_CONNECTING]:
			c.poll()
			if Time.get_ticks_msec() - t0 > 10000:
				c.close()
				return ""
			OS.delay_msec(10)
		if c.get_status() != HTTPClient.STATUS_CONNECTED:
			c.close()
			return ""
		err = c.request(HTTPClient.METHOD_GET, str(parts["path"]), PackedStringArray(["User-Agent: CustomRadio/1.0"]))
		if err != OK:
			c.close()
			return ""
		while c.get_status() == HTTPClient.STATUS_REQUESTING:
			c.poll()
			if Time.get_ticks_msec() - t0 > 10000:
				c.close()
				return ""
			OS.delay_msec(10)
		if not c.has_response():
			c.close()
			return ""
		var code := c.get_response_code()
		var headers := c.get_response_headers_as_dictionary()
		if code in [301, 302, 303, 307, 308]:
			var loc := ""
			for k in headers.keys():
				if str(k).to_lower() == "location":
					loc = str(headers[k])
					break
			c.close()
			if loc == "":
				return ""
			if loc.begins_with("http://") or loc.begins_with("https://"):
				u = loc
			else:
				var base := _split_url(u)
				if base.is_empty():
					return ""
				var scheme := "https://" if bool(base["tls"]) else "http://"
				u = scheme + str(base["host"]) + ("" if int(base["port"]) == (443 if bool(base["tls"]) else 80) else ":" + str(base["port"])) + (loc if loc.begins_with("/") else "/" + loc)
			continue
		var body := PackedByteArray()
		while c.get_status() == HTTPClient.STATUS_BODY:
			c.poll()
			var chunk := c.read_response_body_chunk()
			if chunk.is_empty():
				OS.delay_msec(5)
				continue
			body.append_array(chunk)
			if body.size() > 65536:
				break
		c.close()
		if code != 200:
			return ""
		return body.get_string_from_utf8()
	return ""
