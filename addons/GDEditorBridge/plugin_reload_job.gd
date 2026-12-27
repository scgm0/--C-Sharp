@tool
extends Node

## Deferred job for the "reload plugin" and "restart editor" actions.
##
## It is mounted on the editor base control and invoked one frame after the HTTP response has
## been written, so the plugin that is answering the request can be reloaded without losing the
## reply. The job holds no state that outlives a frame and always frees itself.

## Recursion bound for the plugin file scan. Real addon trees are far shallower; the cap exists
## because a directory junction or symlink that points back at one of its own ancestors makes the
## tree cyclic (a real risk for addons on Windows), and the walk would then never end.
const MAX_SCAN_DEPTH := 32

var plugin_ids: Array = []
var save_before_restart: bool = true


func restart_editor() -> void:
	print("[GDEditorBridge] restart editor save=%s" % save_before_restart)
	# Free BEFORE the restart call: EditorInterface.restart_editor() can take the editor tree
	# down before it returns (and on some platforms it never returns), so a queue_free() placed
	# after it might never run. queue_free() only deletes the node at the end of the frame, so
	# the restart request is still issued either way.
	queue_free()
	EditorInterface.restart_editor(save_before_restart)


func run() -> void:
	# Free BEFORE the loop: this node is a child of the editor base control and nothing else ever
	# removes it, so an abort anywhere in the loop below would leak it into the editor tree
	# forever. queue_free() takes effect at the end of the frame, which keeps the node usable for
	# the whole loop while making the deletion impossible to skip.
	queue_free()
	for plugin_id in plugin_ids:
		var id := str(plugin_id)
		print("[GDEditorBridge] reload begin: %s" % id)
		var result: Variant = cycle(id)
		if not (result is Dictionary):
			push_warning("[GDEditorBridge] reload failed: %s (the reload job returned no result)" % id)
			continue
		var report: Dictionary = result
		if report.get("ok", false):
			var scripts: Array = report.get("scripts_reloaded", [])
			print("[GDEditorBridge] reload end: %s scripts=%d" % [id, scripts.size()])
		else:
			push_warning("[GDEditorBridge] reload failed: %s %s" % [id, str(report.get("errors", []))])


## Disables the plugin (when it was enabled), reloads every .gd file of its addon folder with the
## plugin.cfg main script last, and then restores the enabled state the plugin had on entry: a
## plugin the user disabled on purpose is reloaded but is NOT switched on. The returned dictionary
## keeps its historical keys: id, ok, scripts_reloaded, errors, csharp_present, enabled.
func cycle(plugin_id: String) -> Dictionary:
	var root := "res://addons/%s" % plugin_id
	if DirAccess.open(root) == null:
		return {
			"id": plugin_id,
			"ok": false,
			"scripts_reloaded": [],
			"errors": ["Addon folder not found: %s" % root],
			"csharp_present": false,
			"enabled": EditorInterface.is_plugin_enabled(plugin_id),
		}
	var scripts := PackedStringArray()
	_collect_files(root, ".gd", scripts)
	var ordered := _order_scripts(scripts, _plugin_script_path(plugin_id))
	var csharp_files := PackedStringArray()
	_collect_files(root, ".cs", csharp_files)
	# The state is restored to exactly this value below, so remember it before touching it.
	var was_enabled := EditorInterface.is_plugin_enabled(plugin_id)
	if was_enabled:
		EditorInterface.set_plugin_enabled(plugin_id, false)
	var reloaded: Array = []
	var errors: Array = []
	for path in ordered:
		var err := _reload_gdscript(path)
		if err.is_empty():
			reloaded.append(path)
		else:
			# Every entry below names the script path, so the caller can tell an ordering
			# artifact (see _order_scripts) from a genuinely broken file.
			errors.append(err)
	var enabled := EditorInterface.is_plugin_enabled(plugin_id)
	if was_enabled and not enabled:
		if csharp_files.size() > 0:
			# The engine disables an addon whose C# assembly could not be loaded without
			# reporting an error, so this message is the only place the caller learns about it.
			var hint := "The addon contains %d C# file(s), so the assembly has to be rebuilt (POST /v1/build-csharp, or `dotnet build` in the project) before the plugin can be enabled again - the editor otherwise leaves the addon disabled silently." % csharp_files.size()
			errors.append("Plugin did not re-enable after reload: %s. %s" % [plugin_id, hint])
		else:
			errors.append("Plugin did not enable after reload: %s" % plugin_id)
	return {
		"id": plugin_id,
		"ok": errors.is_empty(),
		"scripts_reloaded": reloaded,
		"errors": errors,
		"csharp_present": csharp_files.size() > 0,
		"enabled": enabled,
	}


## Returns the main script declared by the plugin's plugin.cfg, or "" when there is none.
static func _plugin_script_path(plugin_id: String) -> String:
	var cfg_path := "res://addons/%s/plugin.cfg" % plugin_id
	var cfg := ConfigFile.new()
	if cfg.load(cfg_path) != OK:
		return ""
	var script_name := str(cfg.get_value("plugin", "script", ""))
	if script_name.is_empty():
		return ""
	return cfg_path.get_base_dir().path_join(script_name)


## Orders the scripts for reload: every other script first, the plugin.cfg main script last, so the
## entry point is recompiled once the scripts it depends on are in place.
##
## Dependency order among the remaining scripts is BEST-EFFORT only: they keep the order in which
## DirAccess enumerates them, and a class_name / preload cycle between two of them can still
## surface as a parse error while one of them is reloaded. That is why every reload failure is
## reported together with its script path - such a parse error is an ordering artifact, not
## evidence of a broken file.
static func _order_scripts(scripts: PackedStringArray, main_script: String) -> PackedStringArray:
	var ordered := PackedStringArray()
	for path in scripts:
		if path != main_script:
			ordered.append(path)
	if not main_script.is_empty() and scripts.has(main_script):
		ordered.append(main_script)
	return ordered


## Collects every file below `root` whose name ends with `suffix` into `into`, skipping
## dot-directories. Depth is bounded by MAX_SCAN_DEPTH so a junction/symlink cycle inside an addon
## terminates instead of recursing forever.
static func _collect_files(root: String, suffix: String, into: PackedStringArray) -> void:
	_collect_files_at(root, suffix, into, 0)


static func _collect_files_at(root: String, suffix: String, into: PackedStringArray, depth: int) -> void:
	if depth > MAX_SCAN_DEPTH:
		push_warning("[GDEditorBridge] plugin file scan stopped at depth %d (possible directory cycle): %s" % [MAX_SCAN_DEPTH, root])
		return
	var dir := DirAccess.open(root)
	if dir == null:
		return
	dir.list_dir_begin()
	var name := dir.get_next()
	while name != "":
		if name.begins_with("."):
			name = dir.get_next()
			continue
		var path := root.path_join(name)
		if dir.current_is_dir():
			_collect_files_at(path, suffix, into, depth + 1)
		elif name.ends_with(suffix):
			into.append(path)
		name = dir.get_next()
	dir.list_dir_end()


## Reloads one GDScript in place. Returns "" on success, otherwise a message that names the script,
## so the caller can report exactly which file of the addon failed.
##
## Ordering constraint: the file is read BEFORE source_code is touched, and the source_code
## assignment stays adjacent to reload(). Script.reload() compiles whatever source_code currently
## holds, and FileAccess.get_file_as_string() returns "" (while pushing an error) when the read
## fails - assigning that would replace the live, already compiled script resource with an empty
## one, which is exactly the corruption this ordering prevents.
static func _reload_gdscript(path: String) -> String:
	if not FileAccess.file_exists(path):
		return "Missing script: %s" % path
	# A Variant, never a `Script`-typed local: load() returns whatever resource the path holds, and
	# assigning a resource that is not a Script (a .tscn that ended up inside the addon, say) to a
	# variable declared as `Script` makes the ENGINE report "Trying to assign value of type
	# 'PackedScene' to a variable of type 'Script'" on every call. The value does still land in the
	# variable, so the documented "" for a .tscn came out right by accident - as a side effect of an
	# assignment the engine had just rejected - and each call added a script error to the run output.
	# Kept in a Variant, the explicit `is GDScript` test below decides, and no assignment in this
	# function can error.
	var loaded: Variant = load(path)
	if loaded == null:
		return "Could not load: %s" % path
	if not (loaded is GDScript):
		# Historical behaviour: a non-GDScript resource is not reloaded and not reported.
		return ""
	var script := loaded as GDScript
	var source_code := FileAccess.get_file_as_string(path)
	if source_code.is_empty():
		return "Could not read the script source (empty file or read error); the live script was left untouched: %s" % path
	script.source_code = source_code
	# keep_state = true: GDScript::reload() otherwise drops the state of every live instance and
	# the editor's own reload paths always preserve it.
	var err := script.reload(true)
	if err != OK:
		if err == ERR_ALREADY_IN_USE:
			return "Cannot reload %s: the script still has live instances (%s). Something other than this job still holds it (autoload, another plugin, or an editor-side holder); release the holder or reload the editor." % [path, error_string(err)]
		return "GDScript.reload failed (%s): %s. Script order is best-effort (see _order_scripts), so a class_name/preload cycle can surface here as a parse error even though the file itself is valid." % [error_string(err), path]
	return ""
