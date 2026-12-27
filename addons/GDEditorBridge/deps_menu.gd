@tool
extends EditorContextMenuPlugin

## FileSystem dock right-click: print the dependency graph of the selected resources to the
## Output. The reverse index is built once for the whole selection (asset_deps.query_many), and
## the asset_deps instance is reused for the whole plugin lifetime.

const ASSET_DEPS := preload("asset_deps.gd")

var _deps = null


func _init() -> void:
	_deps = ASSET_DEPS.new()


func _popup_menu(paths: PackedStringArray) -> void:
	var files := PackedStringArray()
	for path in paths:
		if FileAccess.file_exists(path):
			files.append(path)
	if files.is_empty():
		return
	add_context_menu_item("Print dependency graph (referencing / referenced by)", _print_graphs)


func _print_graphs(paths: PackedStringArray) -> void:
	var files := PackedStringArray()
	for path in paths:
		if FileAccess.file_exists(path):
			files.append(path)
	if files.is_empty():
		return
	var result: Dictionary = _deps.query_many({ "paths": files, "depth": 1 })
	if not result.get("ok", false):
		push_warning("[GDEditorBridge] Dependency graph failed: %s" % str(result.get("error", "")))
		return
	var results: Array = result.get("results", [])
	var total := results.size()
	for i in total:
		var entry: Dictionary = results[i]
		var path := str(entry.get("path", ""))
		if not entry.get("ok", false):
			push_warning("[GDEditorBridge] Dependency graph failed for %s: %s" % [path, str(entry.get("error", ""))])
			continue
		print("===== dependency graph %d/%d: %s =====" % [i + 1, total, path])
		print(str(entry.get("graph", "")))
