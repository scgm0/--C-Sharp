@tool
extends RefCounted

## Actions behind the HTTP endpoints: play/stop, screenshots, opening scenes, the
## editor log ring, UID and dependency lookups, editor script execution, plugin
## reload, editor restart, EditorFileSystem scans, window foregrounding, C#
## builds and editor-use.
##
## Written to be forkable: no path, project name or plugin name of the original
## host project is hardcoded, and EditorInterface is only touched from inside the
## editor.

const CONFIG := preload("config.gd")

## Script that performs a deferred plugin reload / editor restart. Only the file
## name is a constant: its directory is derived at runtime from this script's own
## resource_path (see reload_job_path()). A fork or a vendored copy is routinely
## installed under a different addon folder name, and a hardcoded
## "res://addons/GDEditorBridge/..." would then break reload-plugin(self) and
## reload-editor while every other endpoint kept working - a partial failure that
## is extremely hard to diagnose.
const RELOAD_JOB_FILE := "plugin_reload_job.gd"

const DEFERRED_RELOAD_SEC := 0.05

## Filters understood by the injected bridge log ring.
const LOG_FILTERS := ["all", "error", "warning", "script", "shader", "message"]

## Ceiling for one encoded screenshot. A full-size PNG of a 4K viewport is a few
## megabytes, so anything above this is a mistake; it must be reported instead of
## becoming a huge JSON body.
const MAX_SCREENSHOT_BYTES := 8 * 1024 * 1024

## C# project detection walks the project directory, so its result is cached:
## GET /health is polled often and must not rescan res:// on every request.
const CSHARP_CACHE_MSEC := 5000

## Directory nesting limit of that walk.
const CSHARP_SCAN_DEPTH := 3

var plugin
var instance_pid: int = -1
var editor_use
var asset_deps
var csharp_build

var _log
var _alc_probe
var _reload_job_path: String = ""
var _csproj_cache: String = ""
var _csproj_scanned_at: int = -1000000
var _plugin_ids_cache: PackedStringArray = PackedStringArray()
var _plugin_ids_cached: bool = false


## `host` is the owning EditorPlugin (untyped on purpose: the test seam may hand
## over any Node), `log` the bridge_log.gd ring that plugin.gd installs.
func setup(host, log = null) -> void:
	plugin = host
	_log = log
	editor_use = preload("editor_use.gd").new()
	asset_deps = preload("asset_deps.gd").new()
	csharp_build = preload("csharp_build_job.gd").new()


## Injects the ALC probe. It is also forwarded to the build job when the job
## accepts one, so the job never has to reach for a global.
func set_alc_probe(probe) -> void:
	_alc_probe = probe
	if csharp_build != null and csharp_build.has_method("set_alc_probe"):
		csharp_build.call("set_alc_probe", probe)


## Reaps the externally played scene process.
##
## The engine only releases a child process in OS.kill(): until then the Windows
## process handle and the process_map entry stay alive, even after the child
## exited and its exit code was read. `_reap_process()` therefore always runs.
func poll_instance() -> void:
	if instance_pid == -1:
		return
	if OS.is_process_running(instance_pid):
		return
	var pid := instance_pid
	instance_pid = -1
	_reap_process(pid)


func poll_csharp_build() -> void:
	if csharp_build:
		csharp_build.poll()


func start_csharp_build(merged: Dictionary) -> Dictionary:
	if csharp_build == null:
		return _fail("C# build job is unavailable")
	return csharp_build.start(merged)


func csharp_build_snapshot() -> Dictionary:
	if csharp_build == null:
		return {
			"ok": true,
			"status": "idle",
			"exit_code": null,
			"elapsed_ms": 0,
			"errors": null,
			"warnings": null,
			"log_path": "",
			"tail": [],
			"alc": { "status": "pending", "suggest_reload_editor": false },
		}
	return csharp_build.snapshot()


## Graceful shutdown (plugin disable, addon reload, editor exit).
##
## The build is cancelled unconditionally, but the user's running game is only
## stopped when CONFIG.kill_instance_on_disable() allows it: disabling or
## reloading a plugin must not silently kill a game the user is playing.
func stop_all() -> void:
	if CONFIG.kill_instance_on_disable():
		_stop_instance()
		if EditorInterface.is_playing_scene():
			EditorInterface.stop_playing_scene()
	if csharp_build:
		csharp_build.cancel()


## True when the build job can resolve a C# project in this project.
func has_csharp() -> bool:
	if not CONFIG.build_enabled():
		return false
	if csharp_build != null and csharp_build.has_method("has_csharp"):
		return bool(csharp_build.call("has_csharp"))
	if csharp_build != null and csharp_build.has_method("has_csharp_project"):
		return bool(csharp_build.call("has_csharp_project"))
	return not _resolve_csproj_path().is_empty()


## Capability summary. Cheap enough to be part of every health() response.
##
##   csharp_build    the build feature is enabled by configuration
##   csharp_project  a C# project was actually resolved for this project
##   csharp_csproj   its res:// path ("" when there is none)
##   alc_probe       the assembly-reload probe is mounted
##   editor_use      the editor-use endpoints are enabled
##   log_available   the bridge log ring was injected and installed
func capabilities() -> Dictionary:
	var csproj := _resolve_csproj_path()
	return {
		"csharp_build": CONFIG.build_enabled(),
		"csharp_project": not csproj.is_empty(),
		"csharp_csproj": csproj,
		"alc_probe": _alc_probe != null and bool(_alc_probe.is_mounted()),
		"editor_use": CONFIG.editor_use_enabled(),
		"log_available": _log != null and bool(_log.is_installed()),
	}


func health() -> Dictionary:
	var root := EditorInterface.get_edited_scene_root()
	var scene_path := ""
	if root:
		scene_path = root.scene_file_path
	var fs := _filesystem_status()
	return {
		"ok": true,
		"port": plugin.listen_port if plugin else -1,
		"url": plugin.listen_url if plugin else "",
		"started": plugin.listen_started if plugin else "",
		"started_unix": plugin.listen_started_unix if plugin else -1,
		"pid": plugin.listen_pid if plugin else -1,
		"godot": _godot_version(),
		"edited_scene": scene_path,
		"playing": EditorInterface.is_playing_scene(),
		"instance_pid": instance_pid,
		"instance_running": instance_pid != -1 and OS.is_process_running(instance_pid),
		"filesystem_scanning": fs.get("scanning", false),
		"capabilities": capabilities(),
	}


## Opens a scene in the editor.
##
## The path must resolve to a real PackedScene: the old existence-only check
## accepted a .gd or a .tres and answered ok:true while nothing was opened.
##
## Opening a scene while the current one has unsaved changes can make the editor
## raise a modal "save changes?" dialog. This call returns immediately and the
## editor then blocks on the dialog, so no further request is served until a
## human - or an editor-use press - dismisses it.
func open_scene(path: String) -> Dictionary:
	if path.is_empty():
		return _fail("path is required")
	if not path.begins_with("res://") and not path.begins_with("uid://"):
		return _fail("path must start with res:// or uid://")
	if path.begins_with("uid://"):
		var resolved := uid_to_path(path)
		if not resolved.get("ok", false):
			return resolved
		path = str(resolved["path"])
	if not _is_packed_scene(path):
		return _fail("No PackedScene at path: %s" % path, 404)
	EditorInterface.open_scene_from_path(path)
	return {
		"ok": true,
		"path": path,
		"note": "If the previous scene had unsaved changes the editor may now be blocked on a modal save dialog; this response was already sent.",
	}


## Starts the main scene or the currently edited scene.
##
## `playing` is read immediately after the request and can be stale: the run bar
## flips its state on the next frame, so a false value right after an accepted
## call is normal. `accepted` reports that the request was accepted - it does not
## mean the game is already up.
func play(target: String) -> Dictionary:
	var wanted := target.strip_edges().to_lower()
	if wanted.is_empty():
		wanted = "main"
	if wanted != "main" and wanted != "current":
		return _fail("target must be \"main\" or \"current\" (got \"%s\")" % target)
	if wanted == "current":
		EditorInterface.play_current_scene()
	else:
		EditorInterface.play_main_scene()
	return {
		"ok": true,
		"target": wanted,
		"accepted": true,
		"playing": EditorInterface.is_playing_scene(),
	}


## Spawns a separate game process for `scene`.
##
## The path never reaches OS.create_instance unchecked: it must be a res:// path
## inside this project and a PackedScene must exist there.
func play_instance(scene: String) -> Dictionary:
	_stop_instance()
	var scene_path := scene.strip_edges()
	if scene_path.is_empty():
		scene_path = str(ProjectSettings.get_setting("application/run/main_scene", "")).strip_edges()
	if scene_path.is_empty():
		return _fail("No scene specified and application/run/main_scene is empty")
	if scene_path.begins_with("uid://"):
		var resolved := uid_to_path(scene_path)
		if not resolved.get("ok", false):
			return resolved
		scene_path = str(resolved["path"])
	if not scene_path.begins_with("res://"):
		return _fail("scene must be a res:// path inside this project (got \"%s\")" % scene_path)
	if not _is_packed_scene(scene_path):
		return _fail("No PackedScene at path: %s" % scene_path, 404)
	var pid := OS.create_instance(PackedStringArray([scene_path]))
	if pid == -1:
		return _fail("OS.create_instance failed")
	instance_pid = pid
	return {
		"ok": true,
		"pid": pid,
		"scene": scene_path,
		"started_unix": int(Time.get_unix_time_from_system()),
	}


func stop() -> Dictionary:
	var stopped_editor := false
	if EditorInterface.is_playing_scene():
		EditorInterface.stop_playing_scene()
		stopped_editor = true
	var stopped_pid := instance_pid
	_stop_instance()
	return {
		"ok": true,
		"stopped_editor_play": stopped_editor,
		"stopped_instance_pid": stopped_pid,
	}


## Captures the editor UI.
##
## `merged` may carry max_width / format / png / base64 (see _screenshot_options).
func screenshot_editor(merged: Dictionary = {}) -> Variant:
	var options := _screenshot_options(merged)
	if options.has("error"):
		return _fail(str(options["error"]))
	var control := EditorInterface.get_base_control()
	if control == null:
		return _fail("Editor base control is unavailable")
	return _capture_viewport(control.get_viewport(), "editor", options)


## Captures the viewport of an in-editor running scene.
##
## Godot 4.7 embeds a running game in a Game view that has no SubViewport (the
## child process renders through the embedded display server), and the engine's
## own screenshot path is an asynchronous debugger round trip, so there is
## usually nothing to capture here. The caller gets an explicit ok:false instead
## of an editor screenshot mislabelled as the game.
func screenshot_running(merged: Dictionary = {}) -> Variant:
	var options := _screenshot_options(merged)
	if options.has("error"):
		return _fail(str(options["error"]))
	if not EditorInterface.is_playing_scene():
		return _fail("Editor is not playing a scene (instance play has no in-process viewport)")
	var viewport := _find_game_viewport(EditorInterface.get_base_control())
	if viewport == null:
		return _fail("The embedded game viewport was not found on this Godot version, so there is nothing to capture: Godot 4.7 renders the running game in the Game view without a SubViewport, and the engine's own screenshot path is an asynchronous debugger round trip that an HTTP handler cannot await")
	return _capture_viewport(viewport, "running", options)


## Returns entries from the injected bridge log ring.
##
## The editor writes no log file unless it was started with --log-file (the
## engine installs the file logger only in that case, and debug/file_logging/
## log_path defaults to the *game* log user://logs/godot.log), so the previous
## file-based implementation could never return anything and its fallback path
## pointed at a log file owned by the project this addon was extracted from. The ring
## buffer that plugin.gd installs as a Logger is the real source; no log file
## path is ever read here again.
##
## `filter` is one of all|error|warning|script|shader|message.
func errors(max_lines: int = 200, filter: String = "all") -> Dictionary:
	var wanted := filter.strip_edges().to_lower()
	if wanted.is_empty():
		wanted = "all"
	if not LOG_FILTERS.has(wanted):
		return _fail("filter must be one of %s" % ", ".join(PackedStringArray(LOG_FILTERS)))
	if _log == null:
		return {
			"ok": true,
			"available": false,
			"source": "logger",
			"filter": wanted,
			"lines": [],
			"returned": 0,
			"matched": 0,
			"total": 0,
			"truncated": false,
			"note": "No bridge log is attached to this editor session, so there is nothing to read. The log ring is installed by plugin.gd; without it the editor keeps no log file of its own.",
		}
	return _log.snapshot(max_lines, wanted)


## Runs arbitrary GDScript in the editor process.
##
## This endpoint is the addon's deliberately full-trust local code-execution
## hatch: the caller can already write to the project, so the source is not
## sandboxed in any way. Two rules apply to the script:
##
##   * run(plugin) must be synchronous. A run() that awaits (a coroutine) is
##     UNSUPPORTED on this engine, and the engine rejects it before the check
##     below can see anything. A debug build - every editor binary - raises
##     `Trying to call an async function without "await".` at the call site when an
##     assigned call hands back a GDScriptFunctionState
##     (modules/gdscript/gdscript_vm.cpp, OPCODE_CALL_RET, DEBUG_ENABLED), and it
##     aborts THIS function's frame with the default value of its declared return
##     type: the caller receives an EMPTY dictionary, no GDScriptFunctionState ever
##     reaches _is_coroutine_state(), and the "run() returned a coroutine state"
##     message below is unreachable on 4.7.1. The check is kept because it is
##     correct and costs nothing: a build without that debug check does hand the
##     state back, and then this function rejects it exactly as documented.
##
##     It fails loudly, never silently, and the client is still answered. The
##     engine reports a script error, so the abort lands in the editor output and
##     in the bridge log ring plugin.gd installs (GET /v1/errors, filter script or
##     error). A request whose handler did answer goes through
##     routes.gd._from_action(), which maps this empty payload to HTTP 400
##     {"ok": false, "error": "request failed"}; a handler that aborts without
##     producing a response at all is covered by http_server.gd, which answers
##     HTTP 500 "Request handler failed", because a request is marked handled
##     before it is dispatched and a connection is answered exactly once. Either
##     way the client can never be left hanging.
##
##     Two consequences of that abort are worth knowing. _free_detached(instance)
##     is not reached either, so an "extends Node" run() that awaits leaks its
##     detached instance for the rest of the session; and the coroutine is not
##     cancelled - its pending await keeps the state alive, so the rest of run()
##     would keep running after the response has already been sent. An awaiting
##     run() must therefore never be used to answer a request.
##
##   * the script may extend RefCounted (or nothing). A script that extends Node
##     is instantiated detached and is freed here after run(), so every call does
##     not leak a free-floating Node.
func execute_script(source: String) -> Dictionary:
	if source.strip_edges().is_empty():
		return _fail("source is required")
	var script := GDScript.new()
	script.source_code = source
	var reload_err := script.reload()
	if reload_err != OK:
		return _fail("GDScript.reload failed: %s" % error_string(reload_err))
	var instance: Variant = script.new()
	if instance == null:
		return _fail("Could not instantiate script")
	if not instance.has_method("run"):
		_free_detached(instance)
		return _fail("Script must define func run(plugin)")
	var result: Variant = instance.call("run", plugin)
	if _is_coroutine_state(result):
		# Defensive branch: unreachable on a debug build, which raises at the call
		# site instead of handing the state back (see the doc comment above). The
		# instance is intentionally NOT freed here: the suspended coroutine still
		# references it and would resume on a dangling object. The caller gets an
		# error and must write a synchronous run().
		return _fail("run() returned a coroutine state; run() must not await")
	_free_detached(instance)
	return {
		"ok": true,
		"result": _jsonify(result),
	}


func plugins() -> Dictionary:
	_plugin_ids(true)
	var items: Array = []
	for plugin_id in _plugin_ids(false):
		var path := "res://addons/%s/plugin.cfg" % plugin_id
		var cfg := ConfigFile.new()
		var load_err := cfg.load(path)
		var item := {
			"id": plugin_id,
			"enabled": EditorInterface.is_plugin_enabled(plugin_id),
			"name": plugin_id,
			"description": "",
		}
		if load_err != OK:
			# A plugin.cfg that is present but unreadable/unparsable is reported
			# instead of silently degrading to the folder name.
			item["error"] = "cannot read %s (%s)" % [path, error_string(load_err)]
		else:
			item["name"] = str(cfg.get_value("plugin", "name", plugin_id))
			item["description"] = str(cfg.get_value("plugin", "description", ""))
		items.append(item)
	return {
		"ok": true,
		"plugins": items,
		"returned": items.size(),
		"self": _self_plugin_id(),
	}


func reload_plugin(merged: Dictionary) -> Dictionary:
	# One scan for the whole request: every target is canonicalized against it.
	_plugin_ids(true)
	var requested: Variant = _parse_reload_targets(merged)
	if requested is String:
		return _fail(str(requested))
	var targets: PackedStringArray = requested
	if targets.is_empty():
		return _fail("plugin is required (addon folder name, self, or * for all enabled)")
	var immediate: PackedStringArray = PackedStringArray()
	var deferred: PackedStringArray = PackedStringArray()
	var unknown: PackedStringArray = PackedStringArray()
	var disabled: PackedStringArray = PackedStringArray()
	var self_id := _self_plugin_id()
	for raw_id in targets:
		var raw := str(raw_id).strip_edges()
		var plugin_id := _canonicalize_plugin_id(raw)
		if raw.to_lower() == "self" or raw.to_lower() == "this":
			plugin_id = self_id
		if not _is_safe_plugin_id(plugin_id) or not FileAccess.file_exists("res://addons/%s/plugin.cfg" % plugin_id):
			unknown.append(str(raw_id))
			continue
		if not EditorInterface.is_plugin_enabled(plugin_id):
			disabled.append(plugin_id)
			continue
		if plugin_id == self_id:
			if not deferred.has(plugin_id):
				deferred.append(plugin_id)
		elif not immediate.has(plugin_id):
			immediate.append(plugin_id)
	if not unknown.is_empty():
		return _fail("Unknown plugin(s): %s. Use GET /v1/plugins" % ", ".join(unknown))
	if not disabled.is_empty():
		return _fail("Plugin(s) not enabled: %s" % ", ".join(disabled))
	var job: Variant = _instantiate_reload_job([])
	if job == null:
		return _fail("Could not instantiate reload job from %s" % reload_job_path())
	var results: Array = []
	for plugin_id in immediate:
		results.append(job.cycle(plugin_id))
	_free_detached(job)
	if not deferred.is_empty():
		var scheduled := _schedule_deferred_reload(deferred)
		if not scheduled.get("ok", false):
			return scheduled
	var failed: PackedStringArray = PackedStringArray()
	for result in results:
		if result is Dictionary and not result.get("ok", false):
			failed.append(str(result.get("id", "?")))
	if not failed.is_empty():
		var payload_fail := {
			"ok": false,
			"error": "Reload failed: %s" % ", ".join(failed),
			"reloaded": _to_string_array(immediate),
			"deferred": _to_string_array(deferred),
			"results": results,
		}
		if not deferred.is_empty():
			payload_fail["deferred_sec"] = DEFERRED_RELOAD_SEC
			payload_fail["note"] = "GDEditorBridge will still restart after this response; re-read the discovery file (user://gd-editor-bridge.json, mirrored at res://.godot/gd-editor-bridge.json) and GET /health"
		return payload_fail
	var payload := {
		"ok": true,
		"reloaded": _to_string_array(immediate),
		"deferred": _to_string_array(deferred),
		"results": results,
	}
	if not deferred.is_empty():
		payload["deferred_sec"] = DEFERRED_RELOAD_SEC
		payload["note"] = "GDEditorBridge will restart after this response; re-read the discovery file (user://gd-editor-bridge.json, mirrored at res://.godot/gd-editor-bridge.json) and GET /health"
	return payload


func reload_editor(merged: Dictionary) -> Dictionary:
	var save := _coerce_bool(merged.get("save", true), true)
	var job: Variant = _instantiate_reload_job([])
	if job == null:
		return _fail("Could not instantiate reload job from %s" % reload_job_path())
	job.save_before_restart = save
	var scheduled := _schedule_job_method(job, "restart_editor")
	if not scheduled.get("ok", false):
		return scheduled
	return {
		"ok": true,
		"deferred": true,
		"deferred_sec": DEFERRED_RELOAD_SEC,
		"save": save,
		"note": "Editor will restart after this response; wait for the discovery file (user://gd-editor-bridge.json, mirrored at res://.godot/gd-editor-bridge.json), then GET /health and require a newer started_unix",
	}


func trigger_editorfs_scan() -> Dictionary:
	var fs := EditorInterface.get_resource_filesystem()
	if fs == null:
		return _fail("EditorFileSystem is unavailable")
	fs.scan()
	return {
		"ok": true,
		"scanning": fs.is_scanning(),
		"importing": fs.is_importing(),
		"progress": fs.get_scanning_progress(),
	}


func foreground_editor() -> Dictionary:
	var control := EditorInterface.get_base_control()
	if control:
		var win := control.get_window()
		if win:
			DisplayServer.window_move_to_foreground(win.get_window_id())
		else:
			DisplayServer.window_move_to_foreground()
	else:
		DisplayServer.window_move_to_foreground()
	return { "ok": true }


func editor_windows() -> Dictionary:
	var summary: Dictionary = editor_use.summarize()
	summary["ok"] = true
	return summary


func editor_zones() -> Dictionary:
	return editor_use.list_zones()


func show_window_layout(merged: Dictionary) -> Dictionary:
	var zone := str(merged.get("zone", "")).strip_edges()
	var window_id := str(merged.get("window_id", "")).strip_edges()
	if window_id.is_empty() and not zone.is_empty():
		window_id = "main"
	if window_id.is_empty():
		return _fail("window_id is required (or pass zone for the main editor)")
	var from := str(merged.get("from", merged.get("path", "")))
	var depth := -1
	if merged.has("depth"):
		depth = int(merged.get("depth", -1))
	var take := 80
	if merged.has("take"):
		take = int(merged.get("take", 80))
	var walk := str(merged.get("walk", merged.get("walk_type", "")))
	return editor_use.show_layout(window_id, from, depth, take, zone, walk)


## editor_use.press_control(window_id, ref, action, value) - the frozen
## signature has no room for layout_id, which editor_use.gd binds refs to. An
## extra positional argument would be a hard runtime error on an editor_use that
## keeps the 4-parameter form, so `layout_id` is NOT forwarded here; the caller
## has to go through editor_use (or editor_use has to grow a 5th optional
## parameter) to get the stale-layout 409.
func press_control(merged: Dictionary) -> Dictionary:
	var window_id := str(merged.get("window_id", "")).strip_edges()
	var ref := str(merged.get("ref", "")).strip_edges()
	var action := str(merged.get("action", "")).strip_edges()
	if window_id.is_empty():
		return _fail("window_id is required")
	if action.is_empty():
		action = "press" if not ref.is_empty() else ""
	if action.is_empty():
		return _fail("action is required (press, set-value, toggle, dismiss)")
	if action.to_lower() != "dismiss" and ref.is_empty():
		return _fail("ref is required")
	# editor_use binds every ref to the layout that produced it, so the caller's layout_id has to
	# be forwarded: without it press_control answers 409 instead of pressing whatever currently
	# occupies that ref slot.
	return editor_use.press_control(
		window_id, ref, action, merged.get("value"), str(merged.get("layout_id", ""))
	)


func dependency_graph(merged: Dictionary) -> Dictionary:
	return asset_deps.query(merged)


func path_to_uid(path: String) -> Dictionary:
	if path.is_empty():
		return _fail("path is required")
	var id := ResourceLoader.get_resource_uid(path)
	if id == ResourceUID.INVALID_ID:
		return _fail("No UID for path: %s" % path, 404)
	return {
		"ok": true,
		"path": path,
		"uid": ResourceUID.id_to_text(id),
	}


func uid_to_path(uid: String) -> Dictionary:
	if uid.is_empty():
		return _fail("uid is required")
	var id := ResourceUID.text_to_id(uid)
	if id == ResourceUID.INVALID_ID or not ResourceUID.has_id(id):
		return _fail("Unknown UID: %s" % uid, 404)
	return {
		"ok": true,
		"uid": uid,
		"path": ResourceUID.get_id_path(id),
	}


## res:// path of the deferred reload job, derived - lazily, once - from this
## addon's own directory instead of a hardcoded addon path (finding M20).
func reload_job_path() -> String:
	if _reload_job_path.is_empty():
		var dir := _addon_dir()
		_reload_job_path = dir.path_join(RELOAD_JOB_FILE) if not dir.is_empty() else RELOAD_JOB_FILE
	return _reload_job_path


## Directory this addon is installed in, taken from the script resources
## themselves so a renamed addon folder keeps working.
func _addon_dir() -> String:
	var own: Script = get_script()
	if own != null and not own.resource_path.is_empty():
		return own.resource_path.get_base_dir()
	if plugin != null:
		var host_script: Script = plugin.get_script()
		if host_script != null and not host_script.resource_path.is_empty():
			return host_script.resource_path.get_base_dir()
	return ""


func _parse_reload_targets(merged: Dictionary) -> Variant:
	var want_all := merged.get("all", false)
	if want_all is String:
		want_all = str(want_all).strip_edges().to_lower() in ["1", "true", "yes", "on"]
	var plugin_raw: Variant = merged.get("plugin", merged.get("plugins", ""))
	var plugin_text := str(plugin_raw).strip_edges().to_lower()
	if want_all or plugin_text == "*" or plugin_text == "all":
		return _enabled_plugin_ids()
	var names := PackedStringArray()
	if plugin_raw is Array:
		for item in plugin_raw:
			var value := str(item).strip_edges()
			if not value.is_empty():
				names.append(value)
	else:
		var raw := str(plugin_raw).strip_edges()
		if raw.is_empty():
			return names
		if raw.contains(","):
			for part in raw.split(","):
				var value := part.strip_edges()
				if not value.is_empty():
					names.append(value)
		else:
			names.append(raw)
	# A duplicated target ("alpha,alpha") is listed once: reload_plugin() used to be the only place
	# that collapsed it, which is why the parser alone did not satisfy "a target appears once".
	return _dedupe_targets(names)


## Drops repeated targets, keeping the position of the first occurrence.
##
## The comparison is exact on purpose: the parser preserves the caller's spelling so that
## _canonicalize_plugin_id() can match it case-insensitively, so "Alpha" and "alpha" are still two
## spellings at this point (reload_plugin() deduplicates the canonical ids afterwards).
## PackedStringArray is a value type, hence the array is returned instead of being mutated.
func _dedupe_targets(targets: PackedStringArray) -> PackedStringArray:
	var unique := PackedStringArray()
	for target in targets:
		if not unique.has(target):
			unique.append(target)
	return unique


func _enabled_plugin_ids() -> PackedStringArray:
	var ids := PackedStringArray()
	for plugin_id in _plugin_ids(false):
		if EditorInterface.is_plugin_enabled(plugin_id):
			ids.append(plugin_id)
	return ids


## Discovered plugin ids, cached for the duration of one request. reload-plugin
## canonicalizes every requested target and then re-checks it, so rescanning
## addons/ per target was O(n^2) filesystem work.
##
## `root` is the additive seam of _scan_plugin_ids(), threaded through unchanged: no production call
## site passes it, and the cache is only ever filled from the default root. A scan of another root is
## returned directly and never cached, so a fixture tree cannot become the list that
## _canonicalize_plugin_id(), plugins() and _enabled_plugin_ids() read.
func _plugin_ids(refresh: bool = false, root: String = "res://addons") -> PackedStringArray:
	if root != "res://addons":
		return _scan_plugin_ids(root)
	if refresh or not _plugin_ids_cached:
		_plugin_ids_cache = _scan_plugin_ids(root)
		_plugin_ids_cached = true
	return _plugin_ids_cache


## Plugin ids under `root`: every direct subfolder holding a plugin.cfg, plus the same one level
## deeper ("folder/nested"), with dot-folders skipped at both levels.
##
## The directory is a parameter for the same reason the reload job and the deferred host are: a test
## has to be able to point the scanner at a fixture tree. The default is the production directory, so
## every existing call keeps scanning res://addons exactly as before.
func _scan_plugin_ids(root: String = "res://addons") -> PackedStringArray:
	var ids := PackedStringArray()
	var addons := DirAccess.open(root)
	if addons == null:
		return ids
	addons.list_dir_begin()
	var folder := addons.get_next()
	while folder != "":
		if addons.current_is_dir() and not folder.begins_with("."):
			var folder_dir := root.path_join(folder)
			if FileAccess.file_exists(folder_dir.path_join("plugin.cfg")):
				ids.append(folder)
			var child_dir := DirAccess.open(folder_dir)
			if child_dir:
				child_dir.list_dir_begin()
				var child := child_dir.get_next()
				while child != "":
					if child_dir.current_is_dir() and not child.begins_with("."):
						var nested := "%s/%s" % [folder, child]
						if FileAccess.file_exists(folder_dir.path_join(child).path_join("plugin.cfg")):
							ids.append(nested)
					child = child_dir.get_next()
				child_dir.list_dir_end()
		folder = addons.get_next()
	addons.list_dir_end()
	return ids


## The addon folder name this file lives in, used to recognize "self"/"this".
## Derived from the script path, never hardcoded: a fork installed as
## res://addons/my-bridge must still recognize its own plugin.cfg entry.
func _self_plugin_id() -> String:
	var dir := _addon_dir()
	if not dir.is_empty():
		var name := dir.get_file()
		if not name.is_empty():
			return name
	return CONFIG.NAME


func _canonicalize_plugin_id(plugin_id: String) -> String:
	for known in _plugin_ids(false):
		if known == plugin_id or known.to_lower() == plugin_id.to_lower():
			return known
	return plugin_id


## A plugin id only ever reaches FileAccess.file_exists() and
## EditorInterface.is_plugin_enabled/set_plugin_enabled - name lookups, never a
## path join - which is why this stays a rejection list. Control characters are
## rejected as well: they cannot occur in a directory name and would corrupt
## every log line or error message they end up in.
func _is_safe_plugin_id(plugin_id: String) -> bool:
	if plugin_id.is_empty() or plugin_id.length() > 128:
		return false
	if plugin_id.contains("..") or plugin_id.contains("\\") or plugin_id.contains(":"):
		return false
	if plugin_id.begins_with("/") or plugin_id.ends_with("/"):
		return false
	for i in plugin_id.length():
		if plugin_id.unicode_at(i) < 0x20:
			return false
	return true


func _instantiate_reload_job(plugin_ids: Array) -> Variant:
	var path := reload_job_path()
	if path.is_empty() or not FileAccess.file_exists(path):
		return null
	var script := GDScript.new()
	script.source_code = FileAccess.get_file_as_string(path)
	var err := script.reload()
	if err != OK:
		return null
	var job: Variant = script.new()
	if job == null:
		return null
	job.plugin_ids = plugin_ids
	return job


func _schedule_deferred_reload(plugin_ids: PackedStringArray, host: Node = null) -> Dictionary:
	var job: Variant = _instantiate_reload_job(_to_string_array(plugin_ids))
	return _schedule_job_method(job, "run", host)


## Adds `job` to the tree and calls `method_name` on it after one deferred
## interval. `host` is the test seam: when it is null - the production path - the
## job is parented to EditorInterface.get_base_control(), exactly as before.
func _schedule_job_method(job: Variant, method_name: String, host: Node = null) -> Dictionary:
	if job == null:
		return _fail("Could not instantiate deferred reload job from %s" % reload_job_path())
	if not (job is Node):
		_free_detached(job)
		return _fail("Reload job is not a Node")
	if not job.has_method(method_name):
		_free_detached(job)
		return _fail("Reload job missing method: %s" % method_name)
	var parent := host
	if parent == null:
		parent = EditorInterface.get_base_control()
	if parent == null:
		_free_detached(job)
		return _fail("Cannot schedule deferred reload: editor base control unavailable")
	var tree := parent.get_tree()
	if tree == null:
		_free_detached(job)
		return _fail("Cannot schedule deferred reload: the host node is not inside a SceneTree")
	parent.add_child(job)
	var timer := tree.create_timer(DEFERRED_RELOAD_SEC)
	timer.timeout.connect(Callable(job, method_name), CONNECT_ONE_SHOT)
	return { "ok": true }


## Frees a detached Node instance (script instance, reload job) that would
## otherwise leak for the rest of the editor session. Anything that was parented
## by user code is left alone.
func _free_detached(value: Variant) -> void:
	if value is Node and is_instance_valid(value) and value.get_parent() == null:
		value.free()


## Releases a finished child process.
##
## OS_Windows::is_process_running() only marks the process_map entry as stopped;
## the entry and the open process/thread handles live until OS_Windows::kill()
## erases the entry and calls CloseHandle() on both. TerminateProcess then fails
## on the already exited process, so the kill is a no-op for the child - but the
## handle release is exactly what is needed. Without it every play-instance (and
## every build) leaks a handle and a process_map entry for the whole session.
func _reap_process(pid: int) -> void:
	if pid < 0:
		return
	if OS.is_process_running(pid):
		return
	OS.kill(pid)


func _stop_instance() -> void:
	var pid := instance_pid
	instance_pid = -1
	if pid == -1:
		return
	if OS.is_process_running(pid):
		OS.kill(pid)
		return
	# Already gone: still release the handle and the process_map entry.
	_reap_process(pid)


## Parses the screenshot options out of a merged request.
##
##   max_width  int  0 = native size, otherwise the image is downscaled
##   format     str  "" | png | base64 | json (jpeg is not supported)
##   png        bool force raw PNG bytes
##   base64     bool force the base64 string
##
## Raw bytes and base64 are never both attached unless both were asked for: a
## response is either a binary body (routes answers with image/png) or JSON. With
## nothing explicit the JSON-friendly base64 form is used.
func _screenshot_options(merged: Dictionary) -> Dictionary:
	var format := str(merged.get("format", "")).strip_edges().to_lower()
	var want_png := _coerce_bool(merged.get("png", false), false)
	var want_base64 := _coerce_bool(merged.get("base64", false), false)
	match format:
		"":
			pass
		"png":
			want_png = true
		"base64", "json":
			want_base64 = true
		"jpeg", "jpg":
			return { "error": "format=jpeg is not supported (use png or base64)" }
		_:
			return { "error": "format must be one of png, base64, json (got \"%s\")" % format }
	if not want_png and not want_base64:
		want_base64 = true
	var max_width := 0
	if merged.has("max_width"):
		max_width = int(merged.get("max_width", 0))
	if max_width > 0:
		max_width = clampi(max_width, 16, 8192)
	return {
		"max_width": max_width,
		"png": want_png,
		"base64": want_base64,
	}


## Renders a viewport into a response payload.
##
## The encoded size is capped: a screenshot that huge is a mistake, and shipping
## it as JSON would stall the client and the editor alike. `options` comes from
## _screenshot_options().
func _capture_viewport(viewport: Viewport, kind: String, options: Dictionary = {}) -> Dictionary:
	if viewport == null:
		return _fail("Viewport is unavailable")
	var texture := viewport.get_texture()
	if texture == null:
		return _fail("Viewport has no texture")
	var image := texture.get_image()
	if image == null or image.is_empty():
		return _fail("Could not capture viewport image")
	image = _encode_screenshot_srgb(viewport, image)
	var max_width := int(options.get("max_width", 0))
	if max_width > 0 and image.get_width() > max_width:
		var height := maxi(int(round(float(image.get_height()) * float(max_width) / float(image.get_width()))), 1)
		image.resize(max_width, height, Image.INTERPOLATE_LANCZOS)
	var png: PackedByteArray = image.save_png_to_buffer()
	var payload := {
		"ok": true,
		"kind": kind,
		"width": image.get_width(),
		"height": image.get_height(),
		"mime": "image/png",
		"bytes": png.size(),
		"truncated": false,
	}
	if png.size() > MAX_SCREENSHOT_BYTES:
		payload["ok"] = false
		payload["http_status"] = 413
		payload["truncated"] = true
		payload["error"] = "Encoded screenshot is %d bytes, above the %d byte cap" % [png.size(), MAX_SCREENSHOT_BYTES]
		payload["note"] = "Pass max_width (for example max_width=1280) to downscale, or capture a smaller viewport"
		return payload
	var want_png := bool(options.get("png", false))
	var want_base64 := bool(options.get("base64", false))
	if want_png:
		payload["png_bytes"] = png
	if want_base64:
		payload["base64"] = Marshalls.raw_to_base64(png)
	payload["format"] = "png+base64" if want_png and want_base64 else ("png" if want_png else "base64")
	return payload


## Returns a display-ready (sRGB) copy of a captured viewport image.
##
## HDR is decided from the image format first: a half/float format carries linear
## values and needs the conversion, and applying it again because
## viewport.use_hdr_2d happens to be true as well would run linear_to_srgb twice
## and wash the screenshot out. use_hdr_2d is only a fallback for an image that
## came back in an 8-bit format. The image is duplicated only when a conversion
## is actually needed - ViewportTexture.get_image() already hands out a copy.
##
## This mirrors SceneDebugger::_msg_rq_screenshot(), which converts to RGBA8 and
## applies linear_to_srgb() when the root viewport uses HDR 2D.
func _encode_screenshot_srgb(viewport: Viewport, image: Image) -> Image:
	var hdr_from_format := _is_hdr_image_format(image.get_format())
	if not hdr_from_format and (viewport == null or not viewport.use_hdr_2d):
		return image
	var encoded := image.duplicate()
	if _is_hdr_image_format(encoded.get_format()):
		encoded.convert(Image.FORMAT_RGBA8)
	encoded.linear_to_srgb()
	return encoded


func _is_hdr_image_format(fmt: int) -> bool:
	return fmt == Image.FORMAT_RGBH or fmt == Image.FORMAT_RGBAH or fmt == Image.FORMAT_RGBF or fmt == Image.FORMAT_RGBAF


## Finds the viewport an in-editor running game is rendered into, or null.
##
## Godot 4.7: an embedded game is NOT a SubViewport. GameView is a VBoxContainer
## (editor/run/game_view_plugin.h) hosting an EmbeddedProcessBase - the child
## process renders through the embedded display server, and the editor only
## draws the result. The engine's own screenshot path is asynchronous:
## SceneDebugger::_msg_rq_screenshot() runs in the *game* process, captures
## SceneTree's root viewport, converts it to RGBA8, saves a PNG into the temp
## directory and answers "game_view:get_screenshot", which
## GameViewDebugger::_msg_get_screenshot() forwards to
## GameView::_instance_rq_screenshot() (registered as
## EditorRun::instance_rq_screenshot_callback). None of that can be awaited from
## inside an HTTP handler.
##
## The old fallback to game_view.get_viewport() therefore returned the editor's
## root viewport and shipped a screenshot of the editor UI labelled
## kind:"running". Returning null lets screenshot_running() report an honest
## ok:false instead.
func _find_game_viewport(from: Node) -> Viewport:
	if from == null:
		return null
	var game_view := _find_by_class(from, "GameView")
	if game_view != null:
		var child_vp := _find_by_class(game_view, "SubViewport")
		if child_vp is Viewport:
			return child_vp
		return _find_named_subviewport(game_view)
	return _find_named_subviewport(from)


func _find_by_class(node: Node, cls: String) -> Node:
	if node.get_class() == cls or node.is_class(cls):
		return node
	for child in node.get_children():
		var found := _find_by_class(child, cls)
		if found:
			return found
	return null


func _find_named_subviewport(node: Node) -> Viewport:
	if node is SubViewport:
		var n := String(node.name).to_lower()
		if n.contains("game") or n.contains("play"):
			return node
	for child in node.get_children():
		var found := _find_named_subviewport(child)
		if found:
			return found
	return null


## res:// path of the C# project this addon can build, or "" when there is none.
##
## gd_editor_bridge/build/csproj wins; otherwise the project directory (bounded
## by CSHARP_SCAN_DEPTH) is scanned for *.csproj. The result is cached for
## CSHARP_CACHE_MSEC because capabilities() runs on every health() call.
func _resolve_csproj_path() -> String:
	if not CONFIG.build_enabled():
		return ""
	var now := Time.get_ticks_msec()
	if now - _csproj_scanned_at < CSHARP_CACHE_MSEC:
		return _csproj_cache
	_csproj_scanned_at = now
	_csproj_cache = ""
	var setting := CONFIG.build_csproj_setting()
	if not setting.is_empty():
		if FileAccess.file_exists(setting):
			_csproj_cache = setting
		return _csproj_cache
	var found := PackedStringArray()
	_scan_for_csproj("res://", found, 0)
	if not found.is_empty():
		_csproj_cache = found[0]
	return _csproj_cache


func _scan_for_csproj(dir_path: String, found: PackedStringArray, depth: int) -> void:
	if depth > CSHARP_SCAN_DEPTH:
		return
	var dir := DirAccess.open(dir_path)
	if dir == null:
		return
	dir.list_dir_begin()
	var entry := dir.get_next()
	while entry != "":
		if entry.begins_with("."):
			entry = dir.get_next()
			continue
		var path := dir_path.path_join(entry)
		if dir.current_is_dir():
			_scan_for_csproj(path, found, depth + 1)
		elif entry.to_lower().ends_with(".csproj"):
			found.append(path)
		if found.size() >= 4:
			dir.list_dir_end()
			return
		entry = dir.get_next()
	dir.list_dir_end()


func _coerce_bool(value: Variant, default_value: bool) -> bool:
	if value == null:
		return default_value
	if value is bool:
		return value
	if value is int or value is float:
		return int(value) != 0
	var text := str(value).strip_edges().to_lower()
	if text in ["1", "true", "yes", "on"]:
		return true
	if text in ["0", "false", "no", "off"]:
		return false
	return default_value


func _filesystem_status() -> Dictionary:
	var fs := EditorInterface.get_resource_filesystem()
	if fs == null:
		return {
			"scanning": false,
			"importing": false,
			"progress": 0.0,
		}
	var progress := float(fs.get_scanning_progress())
	if progress < 0.0:
		# -1 means "not scanning"; a negative percentage only confuses clients.
		progress = 0.0
	return {
		"scanning": fs.is_scanning(),
		"importing": fs.is_importing(),
		"progress": progress,
	}


func _to_string_array(values: PackedStringArray) -> Array:
	var items: Array = []
	for value in values:
		items.append(value)
	return items


func _is_coroutine_state(value: Variant) -> bool:
	if not (value is Object) or value == null:
		return false
	# GDScriptFunctionState is what a call to an awaiting function returns
	# (modules/gdscript/gdscript_function.h). Compared by class name so this does
	# not depend on the class being registered in ClassDB. On a debug build the VM
	# raises at the call site before a script can see the state (see
	# execute_script()), so this is the defensive half of that check.
	return str(value.get_class()) == "GDScriptFunctionState"


func _godot_version() -> String:
	var info: Dictionary = Engine.get_version_info()
	if info.has("string"):
		return str(info["string"])
	return "%s.%s.%s" % [info.get("major", 0), info.get("minor", 0), info.get("patch", 0)]


## True when `path` really holds a PackedScene, cached or not.
##
## Do NOT go back to `ResourceLoader.exists(path, "PackedScene")`, and do not "simplify" this into
## one call. Measured on the official 4.7.1 binary that runs here: the type hint is a lie for
## anything already in the resource cache, because ResourceLoader::exists() answers true as soon as
## ResourceCache::has() matches, before it consults the hint. `exists("res://addons/GDEditorBridge/
## config.gd", "PackedScene")` is therefore true for a GDScript, and `play_instance` would hand a
## script path to OS.create_instance. The untyped exists() is exact, and load() returns the cached
## instance (CACHE_MODE_REUSE), so testing its class is the only check that does not depend on what
## happens to be cached. test/suites/suite_routes.gd pins this behaviour.
func _is_packed_scene(path: String) -> bool:
	if not ResourceLoader.exists(path):
		return false
	return ResourceLoader.load(path) is PackedScene


## Failure payload. `status` is the HTTP status routes.gd should use: the old
## implementation never set http_status, so every failure - including a missing
## resource - was flattened to 400 and clients could not tell bad-arg from
## not-found (finding M27). routes.gd strips the key from the JSON body.
func _fail(message: String, status: int = 400) -> Dictionary:
	return { "ok": false, "error": message, "http_status": status }


func _jsonify(value: Variant) -> Variant:
	match typeof(value):
		TYPE_NIL:
			return null
		TYPE_BOOL, TYPE_INT, TYPE_FLOAT, TYPE_STRING:
			return value
		TYPE_ARRAY:
			var items: Array = []
			for item in value:
				items.append(_jsonify(item))
			return items
		TYPE_DICTIONARY:
			var mapped := {}
			for key in value:
				mapped[str(key)] = _jsonify(value[key])
			return mapped
		TYPE_OBJECT:
			if value == null:
				return null
			if value is Node:
				return { "name": String(value.name), "class": value.get_class() }
			return str(value)
		_:
			return str(value)
