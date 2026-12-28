extends RefCounted
## Tiny logger shared by the mod's scripts: prints to the console and appends to user://CustomRadio/log.txt.

const DIR := "user://CustomRadio"
const FILE := "user://CustomRadio/log.txt"

static var _dir_done := false


static func log(msg: String) -> void:
	print("[CustomRadio] ", msg)
	if not _dir_done:
		_dir_done = true
		DirAccess.make_dir_recursive_absolute(ProjectSettings.globalize_path(DIR))
	var f := FileAccess.open(FILE, FileAccess.READ_WRITE)
	if f == null:
		f = FileAccess.open(FILE, FileAccess.WRITE)
	if f == null:
		return
	f.seek_end()
	f.store_line("%s  %s" % [Time.get_time_string_from_system(), msg])
	f.close()
