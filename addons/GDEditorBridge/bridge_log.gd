@tool
extends Logger

## Captures the editor's own message/error stream into a bounded ring buffer.
##
## The Godot editor does not write a log file unless it was started with
## --log-file, so before this existed GET /v1/errors could only read a path the
## engine never creates. Installing a Logger makes the editor's error stream
## observable from any project, with no configuration.
##
## Two engine-mandated rules, both enforced here:
##   * _log_message/_log_error are called from arbitrary threads and may run
##     concurrently, so every mutation happens under a Mutex.
##   * calling print()/push_error()/push_warning() from inside these callbacks
##     recurses infinitely, so we never do.
##
## Usage: var log := preload("bridge_log.gd").new(); log.install()
##        log.snapshot(200, "error")  ->  {"ok": true, "lines": [...], ...}
##        log.uninstall()

const TYPE_ERROR := Logger.ERROR_TYPE_ERROR
const TYPE_WARNING := Logger.ERROR_TYPE_WARNING
const TYPE_SCRIPT := Logger.ERROR_TYPE_SCRIPT
const TYPE_SHADER := Logger.ERROR_TYPE_SHADER

const TYPE_NAMES := {
	TYPE_ERROR: "error",
	TYPE_WARNING: "warning",
	TYPE_SCRIPT: "script",
	TYPE_SHADER: "shader",
}

const FILTERS := ["all", "error", "warning", "script", "shader", "message"]

## Messages printed by the bridge itself are recorded but tagged, so a caller
## can exclude its own request log lines.
const SELF_PREFIX := "[GDEditorBridge]"

var _mutex := Mutex.new()
var _entries: Array = []
var _capacity: int = 2000
var _installed: bool = false
var _dropped: int = 0
var _seq: int = 0


func _init(capacity: int = 2000) -> void:
	_capacity = clampi(capacity, 64, 100000)


func install() -> bool:
	if _installed:
		return true
	OS.add_logger(self)
	_installed = true
	return true


func uninstall() -> void:
	if not _installed:
		return
	OS.remove_logger(self)
	_installed = false


func is_installed() -> bool:
	return _installed


## Thread-safe snapshot, oldest first.
func snapshot(max_lines: int = 200, filter: String = "all") -> Dictionary:
	var wanted := filter.strip_edges().to_lower()
	if not FILTERS.has(wanted):
		wanted = "all"
	var take := clampi(max_lines, 1, 2000)
	_mutex.lock()
	var total := _entries.size()
	var picked: Array = []
	for entry in _entries:
		if _matches(entry, wanted):
			picked.append(_public_entry(entry))
	var dropped := _dropped
	_mutex.unlock()
	var matched := picked.size()
	var truncated := matched > take
	if truncated:
		picked = picked.slice(matched - take)
	return {
		"ok": true,
		"available": true,
		"source": "logger",
		"filter": wanted,
		"lines": picked,
		"returned": picked.size(),
		"matched": matched,
		"total": total,
		"dropped": dropped,
		"truncated": truncated,
		"capacity": _capacity,
	}


## Linear scan used by the ALC tracker; returns the newest matching entry or {}.
func find_last(substring: String) -> Dictionary:
	if substring.is_empty():
		return {}
	_mutex.lock()
	var found := {}
	for i in range(_entries.size() - 1, -1, -1):
		var entry: Dictionary = _entries[i]
		if str(entry.get("text", "")).contains(substring):
			found = _public_entry(entry)
			break
	_mutex.unlock()
	return found


func clear() -> void:
	_mutex.lock()
	_entries.clear()
	_dropped = 0
	_mutex.unlock()


func size() -> int:
	_mutex.lock()
	var n := _entries.size()
	_mutex.unlock()
	return n


func _matches(entry: Dictionary, wanted: String) -> bool:
	match wanted:
		"all":
			return true
		"error":
			return bool(entry.get("is_error", false))
		"message":
			return not bool(entry.get("is_error", false))
		_:
			return str(entry.get("type", "")) == wanted


func _public_entry(entry: Dictionary) -> Dictionary:
	var out := entry.duplicate()
	out.erase("is_error")
	return out


func _push(text: String, is_error: bool, type_name: String, extra: Dictionary = {}) -> void:
	_mutex.lock()
	_seq += 1
	var entry := {
		"seq": _seq,
		"unix_ms": int(Time.get_unix_time_from_system() * 1000.0),
		"text": text,
		"is_error": is_error,
		"type": type_name,
		"self": text.begins_with(SELF_PREFIX),
	}
	for key in extra:
		entry[key] = extra[key]
	_entries.append(entry)
	while _entries.size() > _capacity:
		_entries.pop_front()
		_dropped += 1
	_mutex.unlock()


func _log_message(message: String, error: bool) -> void:
	_push(message, error, "message" if not error else "error")


func _log_error(
	function: String,
	file: String,
	line: int,
	code: String,
	rationale: String,
	editor_notify: bool,
	error_type: int,
	script_backtraces: Array,
) -> void:
	var text := code
	if text.is_empty():
		text = rationale
	var extra := {
		"func": function,
		"file": file,
		"line": line,
		"editor_notify": editor_notify,
		"backtraces": script_backtraces.size(),
	}
	_push(text, true, str(TYPE_NAMES.get(error_type, "error")), extra)
