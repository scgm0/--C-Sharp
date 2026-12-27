@tool
extends RefCounted

## Mounts the optional C# assembly-reload probe and reads reload markers.
##
## The engine writes nothing to disk when it unloads or reloads the editor's
## .NET assembly ("GodotPlugins.Main" only prints to stdout), so without a
## producer "did the build actually hot-reload?" is unobservable in a stock
## project. This mounts probe/GdEditorBridgeAlcProbe.cs, a tiny C# node that is
## compiled into the host assembly and therefore receives a fresh ALC id on
## every assembly load. Projects without C# simply skip it.
##
## Marker sources, most recent wins:
##   1. res://.godot/gd-editor-bridge-alc.json   this probe (mirror)
##   2. user://gd-editor-bridge-alc.json         this probe
##   3. user://epl-alc.json                      a legacy third-party editor plugin
##   4. the bridge log ring: "[EPL] csharp-<phase> alc=<id>"
##
## All of them normalize to:
##   {"ok": true, "available": true, "source": "...", "alc": "...", "phase": "...", "unix_ms": int}

const CONFIG := preload("config.gd")

const PRODUCER := "gd-editor-bridge"
const PHASES := ["loading", "loaded", "unloading", "unloaded", "load-failed", "deserialized"]

## Probe location relative to this addon's own directory.
const PROBE_RELATIVE := "probe/GdEditorBridgeAlcProbe.cs"

var _probe: Node = null
var _log = null


func set_log(log) -> void:
	_log = log


## res:// path of the shipped C# probe.
##
## Derived from this script's own location, so a fork that renames the addon folder keeps the
## probe working; CONFIG.PROBE_RES is only the declared default.
func probe_path() -> String:
	var own: Script = get_script()
	if own != null and not own.resource_path.is_empty():
		return own.resource_path.get_base_dir().path_join(PROBE_RELATIVE)
	return CONFIG.PROBE_RES


## True when the C# probe script ships and can be loaded in this project.
func probe_available() -> bool:
	return ResourceLoader.exists(probe_path())


func is_mounted() -> bool:
	return _probe != null and is_instance_valid(_probe)


## Instantiates and mounts the probe under `host`. Returns the mounted node, or
## null when the project has no C# or the probe is disabled. Never raises.
func mount(host: Node) -> Node:
	if is_mounted():
		return _probe
	if host == null or not CONFIG.alc_probe_enabled():
		return null
	if not probe_available():
		return null
	var script: Variant = load(probe_path())
	if script == null:
		return null
	var instance: Variant = null
	if script is GDScript:
		return null
	if script is Script:
		instance = (script as Script).new()
	if instance == null or not instance is Node:
		return null
	_probe = instance
	_probe.name = "GDEditorBridgeAlcProbe"
	host.add_child(_probe)
	return _probe


func unmount() -> void:
	if is_mounted():
		_probe.queue_free()
	_probe = null


## Newest marker across every available source, normalized. Never raises.
func status() -> Dictionary:
	var best := {}
	for path in [CONFIG.ALC_MIRROR, CONFIG.ALC_USER, CONFIG.LEGACY_ALC]:
		var candidate := _read_marker(str(path))
		if candidate.is_empty():
			continue
		if best.is_empty() or int(candidate.get("unix_ms", 0)) >= int(best.get("unix_ms", 0)):
			if best.is_empty() or int(candidate["unix_ms"]) > int(best["unix_ms"]):
				best = candidate
	var from_log := _marker_from_log()
	if not from_log.is_empty():
		if best.is_empty() or int(from_log.get("unix_ms", 0)) > int(best.get("unix_ms", 0)):
			best = from_log
	if best.is_empty():
		return {
			"ok": false,
			"available": false,
			"source": "",
			"phase": "",
			"alc": "",
			"unix_ms": 0,
			"probe_available": probe_available(),
			"probe_mounted": is_mounted(),
		}
	best["ok"] = true
	best["available"] = true
	best["probe_available"] = probe_available()
	best["probe_mounted"] = is_mounted()
	return best


func _read_marker(path: String) -> Dictionary:
	if not FileAccess.file_exists(path):
		return {}
	var file := FileAccess.open(path, FileAccess.READ)
	if file == null:
		return {}
	var text := file.get_as_text()
	file.close()
	var parsed: Variant = JSON.parse_string(text)
	if not parsed is Dictionary:
		return {}
	var payload: Dictionary = parsed
	var alc := str(payload.get("alc", "")).strip_edges()
	var phase := str(payload.get("phase", "")).strip_edges()
	if alc.is_empty() or phase.is_empty():
		return {}
	var unix_ms := 0
	if payload.has("unix_ms"):
		unix_ms = int(payload["unix_ms"])
	elif payload.has("unix"):
		unix_ms = int(payload["unix"]) * 1000
	var source := "probe"
	if path == CONFIG.LEGACY_ALC:
		source = "legacy-epl-file"
	return {
		"source": source,
		"path": path,
		"alc": alc,
		"phase": phase,
		"unix_ms": unix_ms,
	}


func _marker_from_log() -> Dictionary:
	if _log == null:
		return {}
	var entry: Dictionary = _log.find_last("[EPL] csharp-")
	if entry.is_empty():
		return {}
	var text := str(entry.get("text", ""))
	var marker := "[EPL] csharp-"
	var idx := text.find(marker)
	if idx < 0:
		return {}
	var rest := text.substr(idx + marker.length())
	var alc_idx := rest.find(" alc=")
	if alc_idx < 0:
		return {}
	var phase := rest.substr(0, alc_idx).strip_edges()
	var alc := rest.substr(alc_idx + 5).strip_edges()
	if phase.is_empty() or alc.is_empty():
		return {}
	return {
		"source": "legacy-epl-log",
		"path": "",
		"alc": alc,
		"phase": phase,
		"unix_ms": int(entry.get("unix_ms", 0)),
	}
