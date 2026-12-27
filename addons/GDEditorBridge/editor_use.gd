@tool
extends RefCounted

## Editor computer-use helper: lists the main editor window plus the extra Window instances
## (dialogs, popups) and renders an ARIA-style layout snapshot of a window or of one named
## editor zone.
##
## Only ONE layout is live at a time. Every show_layout() call mints a new layout_id and
## replaces the ref table; press_control() accepts a ref only together with the layout_id
## that produced it, so a ref captured from an older (or a different) walk can never press
## a different control by accident.
##
## Payload fields added on top of the historical shape:
##   show_layout     layout_id, include_text, depth (the *effective* value), depth_requested,
##                   count, stopped_by_cap (truncated now mirrors it), elements[].visible
##   press_control   layout_id, role, name, path, visible, state (post-action state)
##   summarize       window_id ("main"), count, extra_count; windows[] now includes the
##                   main window row

const MAIN_WINDOW_ID := "main"
const MAX_LAYOUT_NODES := 80
const WALK_FULL := "full"
const WALK_INTERACTABLE := "interactable"
const WALK_INTERACTABLE_TEXT := "interactable-text"
## depth is the number of levels BELOW the start node, with or without `from` (M25):
## a zone landmark walk defaults to the landmark plus two levels below it, a walk that
## starts at a `from` node to one level below that node, an extra window to 32.
const DEFAULT_ZONE_DEPTH := 2
const DEFAULT_ZONE_FROM_DEPTH := 1
const DEFAULT_WINDOW_DEPTH := 32
const STALE_LAYOUT_ERROR := "stale layout_id; call show-window-layout again"

## Test seam (S2): when set, this node replaces EditorInterface.get_base_control().
var root_override: Node = null

var _last_window_id: String = ""
var _last_zone: String = ""
var _last_walk: String = WALK_INTERACTABLE_TEXT
## The live layout: _layout_id names it, _last_refs maps "eN" -> Node, _last_elements keeps
## the payload mirror (role / name / path / visible) of the very same walk.
var _layout_id: String = ""
var _layout_seq: int = 0
var _last_refs: Dictionary = {}
var _last_elements: Dictionary = {}
var _layout_zone_root: Node = null
var _layout_zone_title: String = ""
var _stopped_by_cap: bool = false

# Zone index cache: rebuilt when the generation changes or the base control is replaced.
var _zone_gen: int = 0
var _zone_cache_gen: int = -1
var _zone_cache_base: Node = null
var _zone_cache_by_class: Dictionary = {}
var _zone_cache_by_title: Dictionary = {}
var _zone_catalog: Array = []
var _filesystem_connected: bool = false

# Per-request caches: cleared by _begin_call() so one request traverses the editor tree once.
var _call_extra_windows: Array = []
var _call_extra_ready: bool = false
var _chrome_memo: Dictionary = {}
var _addressable_memo: Dictionary = {}


## Returns the editor base control, or the injected root when the test seam is set.
func _base() -> Node:
	if root_override != null:
		return root_override if is_instance_valid(root_override) else null
	if not Engine.is_editor_hint():
		# EditorInterface is only valid inside the running editor.
		return null
	return EditorInterface.get_base_control()


## Drops the cached zone index (generation bump, so an in-flight rebuild stays consistent).
func invalidate() -> void:
	_zone_gen += 1


func summarize() -> Dictionary:
	_begin_call()
	var windows := list_windows()
	var extras: Array = []
	for row in windows:
		if str(row.get("id", "")) != MAIN_WINDOW_ID:
			extras.append(row)
	return {
		"has_window": extras.size() > 0,
		"window_id": MAIN_WINDOW_ID,
		"count": windows.size(),
		"extra_count": extras.size(),
		"windows": windows,
	}


func list_windows() -> Array:
	_begin_call()
	var items: Array = []
	var main := _main_window()
	if main != null:
		items.append(_window_row(main))
	items.append_array(_extra_window_rows())
	return items


func list_zones() -> Dictionary:
	_begin_call()
	var base := _base()
	if base == null:
		return {
			"ok": false,
			"error": "Editor base control is unavailable",
		}
	_ensure_zone_index()
	var zones: Array = []
	for spec in _zone_specs():
		var node := _resolve_zone_node(spec)
		if node == null:
			continue
		zones.append(_zone_row(spec, node, base))
	return {
		"ok": true,
		"window_id": MAIN_WINDOW_ID,
		"count": zones.size(),
		"zones": zones,
	}


func show_layout(window_id: String, from: String = "", depth: int = -1, take: int = MAX_LAYOUT_NODES, zone: String = "", walk: String = "", include_text: bool = true) -> Dictionary:
	_begin_call()
	var walk_id := _normalize_walk(walk)
	if walk_id.is_empty():
		return {
			"ok": false,
			"http_status": 400,
			"error": "Unknown walk: %s. Use full, interactable, or interactable-text." % walk.strip_edges(),
			"walks": [WALK_FULL, WALK_INTERACTABLE, WALK_INTERACTABLE_TEXT],
		}
	var win := _resolve_window(window_id)
	if win == null:
		return {
			"ok": false,
			"http_status": 404,
			"error": "Unknown or closed window: %s" % window_id,
		}
	var from_path := from.strip_edges().trim_prefix("/")
	if from_path == ".":
		from_path = ""
	var zone_id := _normalize_zone_id(zone)
	var main := _is_main(win)
	var path_root: Node = win
	var start: Node = win
	if main:
		if zone_id.is_empty():
			var catalog := list_zones()
			return {
				"ok": false,
				"http_status": 400,
				"error": "zone is required for the main editor window. GET /v1/editor-use/zones, then pass zone.",
				"zones": catalog.get("zones", []),
			}
		var zone_root := _find_zone(zone_id)
		if zone_root == null:
			var catalog := list_zones()
			return {
				"ok": false,
				"http_status": 404,
				"error": "Unknown or missing zone: %s" % zone_id,
				"zones": catalog.get("zones", []),
			}
		path_root = zone_root
		start = zone_root
	if not from_path.is_empty():
		start = path_root.get_node_or_null(NodePath(from_path))
		if start == null:
			return {
				"ok": false,
				"http_status": 404,
				"error": "Node not found: %s" % from_path,
			}
	# M25: depth means the same thing in every branch -- levels below the start node -- and
	# the value that was actually used is echoed back.
	var effective_depth := depth
	if effective_depth < 0:
		if main:
			effective_depth = DEFAULT_ZONE_FROM_DEPTH if not from_path.is_empty() else DEFAULT_ZONE_DEPTH
		else:
			effective_depth = DEFAULT_WINDOW_DEPTH
	if effective_depth < 0:
		effective_depth = 0
	var cap := clampi(take, 1, MAX_LAYOUT_NODES)
	_layout_zone_root = path_root if main else null
	_layout_zone_title = _zone_title(zone_id) if main else ""
	var elements: Dictionary = {}
	var node_by_ref: Dictionary = {}
	var lines := PackedStringArray()
	var next_ref: Array = [1]
	_stopped_by_cap = false
	_walk_layout(win, path_root, start, 0, effective_depth, cap, include_text, walk_id, next_ref, lines, elements, node_by_ref)
	_layout_zone_root = null
	_layout_zone_title = ""
	_layout_seq += 1
	_layout_id = "L%d" % _layout_seq
	_last_window_id = _canonical_id(win)
	_last_zone = zone_id if main else ""
	_last_walk = walk_id
	_last_refs = node_by_ref
	_last_elements = elements
	var payload := {
		"ok": true,
		"layout_id": _layout_id,
		"window_id": _last_window_id,
		"kind": _kind(win),
		"title": _title(win),
		"walk": walk_id,
		"from": from_path,
		"depth": effective_depth,
		"depth_requested": depth,
		"include_text": include_text,
		"count": elements.size(),
		"truncated": _stopped_by_cap,
		"stopped_by_cap": _stopped_by_cap,
		"snapshot": "\n".join(lines),
		"elements": elements,
	}
	if main:
		payload["zone"] = zone_id
	return payload


func press_control(window_id: String, ref: String, action: String, value: Variant = null, layout_id: String = "") -> Dictionary:
	_begin_call()
	var win := _resolve_window(window_id)
	if win == null:
		return {
			"ok": false,
			"http_status": 404,
			"error": "Unknown or closed window: %s" % window_id,
		}
	var act := action.strip_edges().to_lower()
	if act == "dismiss":
		# dismiss resolves no ref, so it neither requires nor echoes one.
		if _is_main(win):
			return {
				"ok": false,
				"http_status": 400,
				"error": "Cannot dismiss the main editor window",
			}
		var dismissed := _dismiss(win)
		var after_dismiss := _extra_window_rows()
		return {
			"ok": true,
			"window_id": _canonical_id(win),
			"action": act,
			"dismissed": dismissed,
			"has_window": after_dismiss.size() > 0,
			"windows": after_dismiss,
		}
	if act != "press" and act != "set-value" and act != "toggle":
		return {
			"ok": false,
			"http_status": 400,
			"error": "Unknown action: %s (press, set-value, toggle, dismiss)" % action,
		}
	# B6: a ref is only valid together with the layout_id that produced it, and only for the
	# window that layout belongs to. `layout_id` is a trailing optional parameter (added
	# after the frozen `value` slot); for press/toggle the `value` slot is unused, so an id
	# handed over in that slot is accepted as well.
	var live_id := layout_id.strip_edges()
	if live_id.is_empty() and act != "set-value" and value is String:
		live_id = str(value).strip_edges()
	if live_id.is_empty() or live_id != _layout_id or _last_window_id != _canonical_id(win):
		return {
			"ok": false,
			"http_status": 409,
			"error": STALE_LAYOUT_ERROR,
			"layout_id": _layout_id,
			"window_id": _last_window_id,
		}
	if not _last_refs.has(ref):
		return {
			"ok": false,
			"http_status": 404,
			"error": "Unknown ref: %s (live layout %s); call show-window-layout again" % [ref, _layout_id],
		}
	var stored: Variant = _last_refs[ref]
	if not (stored is Node) or not is_instance_valid(stored):
		return {
			"ok": false,
			"http_status": 409,
			"error": "ref %s was freed; call show-window-layout again" % ref,
		}
	var target: Node = stored
	var failure := ""
	match act:
		"press":
			failure = _press(target)
		"toggle":
			failure = _toggle(target)
		_:
			failure = _set_value(target, value)
	if not failure.is_empty():
		return {
			"ok": false,
			"http_status": 400,
			"error": failure,
			"path": _element_path(ref),
		}
	var element: Dictionary = _last_elements.get(ref, {})
	var extras := _extra_window_rows()
	var reply := {
		"ok": true,
		"window_id": _canonical_id(win),
		"ref": ref,
		"action": act,
		"layout_id": _layout_id,
		"role": str(element.get("role", "")),
		"name": str(element.get("name", "")),
		"path": str(element.get("path", "")),
		"visible": _is_shown(target),
		"has_window": extras.size() > 0,
		"windows": extras,
	}
	var state := _state_of(target)
	if not state.is_empty():
		reply["state"] = state
	return reply


func _begin_call() -> void:
	# Per-request caches: one editor-tree traversal per request instead of two or three.
	_call_extra_windows = []
	_call_extra_ready = false
	_chrome_memo.clear()
	_addressable_memo.clear()


func _element_path(ref: String) -> String:
	var element: Dictionary = _last_elements.get(ref, {})
	return str(element.get("path", ""))


# ---------------------------------------------------------------------------------------
# Zones
# ---------------------------------------------------------------------------------------

## The zone catalogue. Every entry resolves by class name (get_class() is exact even for
## unregistered editor classes); the titles[] lists are only fallbacks.
func _zone_specs() -> Array:
	if _zone_catalog.is_empty():
		_zone_catalog = [
			{ "id": "scene", "title": "Scene", "classes": ["SceneTreeDock"], "titles": ["Scene"] },
			{ "id": "import", "title": "Import", "classes": ["ImportDock"], "titles": ["Import"] },
			{ "id": "filesystem", "title": "FileSystem", "classes": ["FileSystemDock"], "titles": ["FileSystem", "File System"] },
			{ "id": "history", "title": "History", "classes": ["HistoryDock"], "titles": ["History"] },
			{ "id": "inspector", "title": "Inspector", "classes": ["InspectorDock"], "titles": ["Inspector"] },
			{ "id": "2d", "title": "2D", "classes": ["CanvasItemEditor"], "titles": ["2D"] },
			{ "id": "3d", "title": "3D", "classes": ["Node3DEditor"], "titles": ["3D"] },
			{ "id": "script", "title": "Script", "classes": ["ScriptEditor"], "titles": ["Script"] },
			{ "id": "assetlib", "title": "AssetLib", "classes": ["EditorAssetLibrary"], "titles": ["AssetLib", "Asset Library"] },
			{ "id": "game", "title": "Game", "classes": ["GameView"], "titles": ["Game"] },
			{ "id": "output", "title": "Output", "classes": ["EditorLog"], "titles": ["Output"] },
			{ "id": "debugger", "title": "Debugger", "classes": ["EditorDebuggerNode"], "titles": ["Debugger"] },
		]
	return _zone_catalog


func _normalize_zone_id(raw: String) -> String:
	var id := raw.strip_edges().to_lower().replace(" ", "_").replace("-", "_")
	match id:
		"scene_tree", "scene_dock":
			return "scene"
		"file_system", "fs", "files":
			return "filesystem"
		"canvas", "canvas_item":
			return "2d"
		"spatial", "node3d":
			return "3d"
		"script_editor", "scripts":
			return "script"
		"asset_lib", "asset_library":
			return "assetlib"
		"play":
			return "game"
		"log":
			return "output"
		"debug":
			return "debugger"
		_:
			return id


func _zone_title(zone_id: String) -> String:
	for spec in _zone_specs():
		if str(spec["id"]) == zone_id:
			return str(spec["title"])
	return zone_id


func _find_zone(zone_id: String) -> Node:
	if _base() == null:
		return null
	_ensure_zone_index()
	for spec in _zone_specs():
		if str(spec["id"]) == zone_id:
			return _resolve_zone_node(spec)
	return null


func _ensure_zone_index() -> void:
	var base := _base()
	if base == null:
		return
	if _zone_cache_base == base and _zone_cache_gen == _zone_gen:
		return
	_zone_cache_by_class = {}
	_zone_cache_by_title = {}
	_index_editor_nodes(base, _zone_cache_by_class, _zone_cache_by_title)
	_zone_cache_base = base
	_zone_cache_gen = _zone_gen
	_connect_filesystem()


func _connect_filesystem() -> void:
	# The file system change signal is the cheapest available hint that the editor rebuilt
	# its docks, so use it to drop the zone index. A cached dock that was freed under us
	# invalidates the index on its own (see _resolve_zone_node), so a missed invalidation
	# only costs one stale reply.
	if _filesystem_connected or not Engine.is_editor_hint():
		return
	var fs := EditorInterface.get_resource_filesystem()
	if fs == null:
		return
	_filesystem_connected = true
	if not fs.filesystem_changed.is_connected(invalidate):
		fs.filesystem_changed.connect(invalidate)


func _resolve_zone_node(spec: Dictionary) -> Node:
	var from_api := _zone_from_api(str(spec["id"]))
	if from_api != null:
		return from_api
	for cls in spec.get("classes", []):
		if _zone_cache_by_class.has(cls):
			var node: Node = _zone_cache_by_class[cls]
			if is_instance_valid(node):
				return node
			# The cached dock was rebuilt: drop the index so the next request re-scans.
			invalidate()
	for title in spec.get("titles", []):
		var key := str(title).strip_edges().to_lower()
		if _zone_cache_by_title.has(key):
			var titled: Node = _zone_cache_by_title[key]
			if is_instance_valid(titled):
				return titled
			invalidate()
	return null


func _zone_from_api(zone_id: String) -> Node:
	# EditorInterface only exists inside the running editor; calling it from a headless test
	# or a plain game process raises a hard engine error. With the test seam set the injected
	# root is authoritative, so the API is bypassed as well.
	if not Engine.is_editor_hint() or root_override != null:
		return null
	match zone_id:
		"filesystem":
			return EditorInterface.get_file_system_dock()
		"inspector":
			var inspector := EditorInterface.get_inspector()
			if inspector == null:
				return null
			var dock := _ancestor_of_class(inspector, "InspectorDock")
			return dock if dock else inspector
		"script":
			return EditorInterface.get_script_editor()
		"2d":
			var vp2d := EditorInterface.get_editor_viewport_2d()
			if vp2d == null:
				return null
			var canvas := _ancestor_of_class(vp2d, "CanvasItemEditor")
			return canvas if canvas else vp2d.get_parent()
		"3d":
			var vp3d := EditorInterface.get_editor_viewport_3d(0)
			if vp3d == null:
				return null
			var spatial := _ancestor_of_class(vp3d, "Node3DEditor")
			return spatial if spatial else vp3d.get_parent()
		_:
			return null


func _index_editor_nodes(node: Node, by_class: Dictionary, by_title: Dictionary) -> void:
	if node is Window and not _is_main(node):
		return
	var cls := node.get_class()
	if not by_class.has(cls):
		by_class[cls] = node
	if node is TabContainer:
		var tabs: TabContainer = node
		for i in tabs.get_tab_count():
			var title := tabs.get_tab_title(i).strip_edges().to_lower()
			if title.is_empty() or by_title.has(title):
				continue
			var control := tabs.get_tab_control(i)
			if control:
				by_title[title] = control
	var name_key := String(node.name).strip_edges().to_lower()
	if node is Control and not name_key.is_empty() and not name_key.begins_with("@") and not by_title.has(name_key):
		by_title[name_key] = node
	# Internal children are part of the editor tree the walk renders, so index them too.
	for child in node.get_children(true):
		_index_editor_nodes(child, by_class, by_title)


func _ancestor_of_class(node: Node, cls: String) -> Node:
	var current := node
	while current:
		if current.get_class() == cls or current.is_class(cls):
			return current
		current = current.get_parent()
	return null


func _zone_row(spec: Dictionary, node: Node, base: Node) -> Dictionary:
	return {
		"id": str(spec["id"]),
		"title": str(spec["title"]),
		"class": node.get_class(),
		"visible": _is_shown(node),
		"path": _path_of(base, node),
	}


# ---------------------------------------------------------------------------------------
# Windows
# ---------------------------------------------------------------------------------------

func _main_window() -> Window:
	var control := _base()
	if control == null or not control.is_inside_tree():
		return null
	return control.get_window()


func _is_main(win: Window) -> bool:
	var main := _main_window()
	return main != null and win == main


func _canonical_id(win: Window) -> String:
	if _is_main(win):
		return MAIN_WINDOW_ID
	return _window_id(win)


func _extra_window_rows() -> Array:
	var items: Array = []
	for win in _visible_extra_windows():
		items.append(_window_row(win))
	return items


func _visible_extra_windows() -> Array:
	if _call_extra_ready:
		return _call_extra_windows
	_call_extra_ready = true
	_call_extra_windows = []
	var base := _base()
	if base == null or not base.is_inside_tree():
		return _call_extra_windows
	var tree := base.get_tree()
	if tree == null or tree.root == null:
		return _call_extra_windows
	_collect_windows(tree.root, _main_window(), _call_extra_windows)
	return _call_extra_windows


func _collect_windows(node: Node, main: Window, into: Array) -> void:
	if node is Window:
		var win: Window = node
		if win.visible and win != main:
			into.append(win)
	for child in node.get_children():
		_collect_windows(child, main, into)


func _resolve_window(window_id: String) -> Window:
	var id_text := window_id.strip_edges().to_lower()
	if id_text == MAIN_WINDOW_ID or id_text == "editor":
		return _main_window()
	var raw_id := window_id.strip_edges()
	if raw_id.begins_with("w"):
		var raw := raw_id.substr(1)
		if raw.is_valid_int():
			var obj: Object = instance_from_id(int(raw))
			if obj is Window:
				var win: Window = obj
				if is_instance_valid(win) and win.visible:
					return win
	var main := _main_window()
	if main and _window_id(main) == raw_id:
		return main
	for win in _visible_extra_windows():
		if _window_id(win) == raw_id:
			return win
	return null


func _window_id(win: Window) -> String:
	return "w%d" % win.get_instance_id()


func _window_row(win: Window) -> Dictionary:
	var extra := not _is_main(win)
	return {
		"id": _canonical_id(win),
		"instance_id": _window_id(win),
		"kind": _kind(win),
		"title": _title(win),
		"class": win.get_class(),
		"extra": extra,
	}


func _kind(win: Window) -> String:
	if _is_main(win):
		return "editor"
	if win is FileDialog:
		return "file"
	if win is ConfirmationDialog:
		return "confirmation"
	if win is AcceptDialog:
		return "accept"
	return "window"


func _title(win: Window) -> String:
	if not win.title.is_empty():
		return win.title
	if win is AcceptDialog:
		var text := str(win.dialog_text).strip_edges()
		if not text.is_empty():
			return text
	return String(win.name)


# ---------------------------------------------------------------------------------------
# Layout walk
# ---------------------------------------------------------------------------------------

func _normalize_walk(raw: String) -> String:
	var id := raw.strip_edges().to_lower().replace("-", "_").replace(" ", "")
	match id:
		"", "interactable_text", "interactabletext":
			return WALK_INTERACTABLE_TEXT
		"interactable", "interactableonly", "interactable_only", "interactive":
			return WALK_INTERACTABLE
		"full", "all":
			return WALK_FULL
		_:
			return ""


func _walk_layout(
	root_win: Window,
	path_root: Node,
	node: Node,
	rel_depth: int,
	max_depth: int,
	cap: int,
	include_text: bool,
	walk: String,
	next_ref: Array,
	lines: PackedStringArray,
	elements: Dictionary,
	node_by_ref: Dictionary
) -> void:
	if elements.size() >= cap:
		# A real stop inside the guard, not a guess from the final element count (M25).
		_stopped_by_cap = true
		return
	if node != root_win and node is Window:
		return
	if not _is_shown(node):
		return
	var info := {}
	if not _is_layout_chrome(node):
		info = _describe(node, include_text)
		if walk != WALK_FULL:
			if info.get("text_only", false):
				if walk == WALK_INTERACTABLE:
					info = {}
			elif info.get("emit", false) and not _is_interactable_emit(node, info):
				info = {}
	var child_depth := rel_depth
	var descend := true
	if info.get("emit", false):
		if rel_depth > max_depth:
			return
		var ref := "e%d" % int(next_ref[0])
		next_ref[0] = int(next_ref[0]) + 1
		var role := str(info["role"])
		var accessible := _yaml_name(str(info.get("name", "")))
		var line := "%s- %s" % [_indent(rel_depth), role]
		if not accessible.is_empty():
			line += " \"%s\"" % accessible
		for state in info.get("states", []):
			line += " [%s]" % str(state)
		line += " [ref=%s]" % ref
		lines.append(line)
		var child_count := _visible_child_count(node)
		elements[ref] = {
			"ref": ref,
			"role": role,
			"name": str(info.get("name", "")),
			"actions": info.get("actions", []),
			"path": _path_of(path_root, node),
			"visible": _is_shown(node),
			"has_children": child_count > 0,
			"child_count": child_count,
		}
		node_by_ref[ref] = node
		child_depth = rel_depth + 1
		descend = rel_depth < max_depth
	elif info.get("text_only", false):
		var text := _yaml_name(str(info.get("name", "")))
		if not text.is_empty():
			lines.append("%s- text \"%s\"" % [_indent(rel_depth), text])
	if not descend:
		return
	for child in node.get_children(true):
		_walk_layout(
			root_win,
			path_root,
			child,
			child_depth,
			max_depth,
			cap,
			include_text,
			walk,
			next_ref,
			lines,
			elements,
			node_by_ref
		)


func _is_shown(node: Node) -> bool:
	# M23: a control under a collapsed dock / closed panel is not on screen, so ask the tree
	# instead of reading the node's own flag (which stays true for every child).
	if node is Window:
		return (node as Window).visible
	if node is CanvasItem:
		return (node as CanvasItem).is_visible_in_tree()
	return true


func _is_layout_chrome(node: Node) -> bool:
	# Chrome = decorative scaffolding no agent could address. The test is behavioural on
	# purpose: get_class() reports "Control" for every GDScript/C# Control subclass, so the
	# old "get_class() == Control" test made scripted widgets unaddressable (M24). An unnamed
	# node with nothing addressable inside it is scaffolding; anything named, or anything
	# that overrides _gui_input(), is content.
	if not node is Control:
		return false
	var name_key := String(node.name)
	if not name_key.is_empty() and not name_key.begins_with("@"):
		return false
	if node.has_method("_gui_input"):
		return false
	var key := node.get_instance_id()
	if _chrome_memo.has(key):
		return _chrome_memo[key]
	var chrome := not _has_addressable_descendant(node)
	_chrome_memo[key] = chrome
	return chrome


func _has_addressable_descendant(node: Node) -> bool:
	var key := node.get_instance_id()
	if _addressable_memo.has(key):
		return _addressable_memo[key]
	var found := false
	for child in node.get_children(true):
		if not _is_shown(child):
			continue
		if not _emit_role(child).is_empty() or _has_addressable_descendant(child):
			found = true
			break
	_addressable_memo[key] = found
	return found


func _is_interactable_emit(node: Node, info: Dictionary) -> bool:
	# Single place that decides which roles the interactable walks show. Every role in
	# today's catalog is a landmark the caller needs, regions included: they used to be
	# dropped unless the node was the zone root, which hid nested named landmarks.
	var role := str(info.get("role", ""))
	return not role.is_empty()


func _describe(node: Node, include_text: bool) -> Dictionary:
	if _layout_zone_root != null and node == _layout_zone_root:
		return {
			"emit": true,
			"role": "region",
			"name": _layout_zone_title if not _layout_zone_title.is_empty() else String(node.name),
			"actions": [],
		}
	if node == _base():
		var main := _main_window()
		return {
			"emit": true,
			"role": "window",
			"name": _title(main) if main != null else "Editor",
			"actions": [],
		}
	var role := _emit_role(node)
	if not role.is_empty():
		return _role_element(node, role)
	if include_text:
		if node is Label:
			var label_text := str((node as Label).text).strip_edges()
			if not label_text.is_empty():
				return { "text_only": true, "name": label_text }
		elif node is RichTextLabel:
			var rich := str((node as RichTextLabel).get_parsed_text()).strip_edges()
			if rich.is_empty():
				return {}
			if rich.length() > 160:
				rich = rich.substr(0, 157) + "..."
			return { "text_only": true, "name": rich }
	return {}


func _emit_role(node: Node) -> String:
	# The role a node is given a ref with, or "" when the walk cannot address it. Check the
	# narrower classes first (CheckBox before Button, OptionButton before Button,
	# EditorSpinSlider before Slider, ItemList before Tree).
	if node is ConfirmationDialog or node is AcceptDialog:
		return "dialog"
	if node is Window:
		return "window" if _is_main(node) else "dialog"
	if node is CheckBox or node is CheckButton:
		return "checkbox"
	if node is OptionButton:
		return "combobox"
	if node is BaseButton:
		return "button"
	if node is SpinBox or node.get_class() == "EditorSpinSlider":
		return "spinbutton"
	if node is Slider:
		return "slider"
	if node is LineEdit or node is TextEdit:
		return "textbox"
	if node is ItemList:
		return "listbox"
	if node is Tree:
		return "tree"
	if node is MenuBar:
		return "menubar"
	if node is TabBar or node is TabContainer:
		return "tablist"
	if _is_named_region(node):
		return "region"
	return ""


func _role_element(node: Node, role: String) -> Dictionary:
	match role:
		"window":
			return {
				"emit": true,
				"role": role,
				"name": _title(node as Window),
				"actions": [],
			}
		"dialog":
			return {
				"emit": true,
				"role": role,
				"name": _title(node as Window),
				"actions": ["dismiss"],
			}
		"checkbox":
			var states: Array = []
			if (node as BaseButton).button_pressed:
				states.append("checked")
			return {
				"emit": true,
				"role": role,
				"name": _control_name(node),
				"actions": ["toggle", "press"],
				"states": states,
			}
		"combobox":
			return { "emit": true, "role": role, "name": _control_name(node), "actions": ["press"] }
		"button":
			return { "emit": true, "role": role, "name": _control_name(node), "actions": ["press"] }
		"spinbutton", "slider", "textbox":
			return { "emit": true, "role": role, "name": _control_name(node), "actions": ["set-value"] }
		"listbox", "tree", "menubar", "tablist":
			return { "emit": true, "role": role, "name": _control_name(node), "actions": [] }
		"region":
			return { "emit": true, "role": role, "name": String(node.name), "actions": [] }
		_:
			return {}


func _is_named_region(node: Node) -> bool:
	var name_key := String(node.name)
	if name_key.is_empty() or name_key.begins_with("@"):
		return false
	if node is Panel or node is PanelContainer or node is ScrollContainer:
		return true
	if node.get_class().contains("Dock"):
		return true
	# A named Control that implements its own input handling is a widget, not scaffolding:
	# give it a landmark ref. has_method() sees GDScript/C# virtuals but not the engine's
	# unbound GDVIRTUALs, so a plain Control answers false here.
	return node is Control and node.has_method("_gui_input")


func _path_of(root: Node, node: Node) -> String:
	if root == null or node == root:
		return "."
	return str(root.get_path_to(node))


func _visible_child_count(node: Node) -> int:
	var count := 0
	for child in node.get_children(true):
		if _is_shown(child) and not _is_layout_chrome(child):
			count += 1
	return count


func _control_name(node: Node) -> String:
	# Takes a Node because every call site hands over the walk's Node-typed argument.
	if not node is Control:
		return String(node.name)
	var control: Control = node
	# TextureButton is a BaseButton but has no `text` (the caption lives on Button / LinkButton).
	var caption := ""
	if node is Button:
		caption = (node as Button).text
	elif node is LinkButton:
		caption = (node as LinkButton).text
	caption = caption.strip_edges()
	if not caption.is_empty():
		return caption
	if node is LineEdit:
		var placeholder := str((node as LineEdit).placeholder_text).strip_edges()
		if not placeholder.is_empty():
			return placeholder
	if not control.tooltip_text.is_empty():
		return str(control.tooltip_text)
	return String(node.name)


func _indent(depth: int) -> String:
	return "  ".repeat(maxi(depth, 0))


func _yaml_name(text: String) -> String:
	# The snapshot is read as text by the caller, so escape everything that could forge a
	# line, a state tag or a [ref=...] tag inside a caption.
	return text.replace("\\", "\\\\").replace("\"", "'").replace("\n", " ").replace("\r", " ").replace("[", "\\[").replace("]", "\\]").strip_edges()


# ---------------------------------------------------------------------------------------
# Actions
# ---------------------------------------------------------------------------------------

func _press(node: Object) -> String:
	# Per-type dispatch, because one call cannot press every kind of button.
	#
	# IMPORTANT, verified against the OFFICIAL Godot 4.7.1 build (not a source tree):
	# `BaseButton.press()` is NOT exposed to scripts in 4.7.1 -- ClassDB.class_has_method(
	# "BaseButton", "press") is false and calling it aborts the function, which then returns the
	# "" that means success while nothing happened. Any engine source tree that does bind it is
	# newer than the 4.7.1 release. What 4.7.1 actually offers, measured on the running engine:
	#   * `pressed.emit()` runs a connected `pressed` handler (this is what a plain editor button
	#     reacts to), and -- importantly -- it does NOT run the `disabled` check, so the guard
	#     below has to exist or a greyed-out button would be driven;
	#   * `set_pressed(v)` on a toggle button flips the state AND emits `toggled`, but emits no
	#     `pressed`; on a non-toggle button it is a silent no-op, which is why `toggle` is
	#     refused there instead of pretending to work;
	#   * `OptionButton.show_popup()` and `MenuButton.show_popup()` are bound, and OptionButton's
	#     own documentation says to prefer show_popup() over get_popup().popup(), so the popup
	#     branches do not go through the signal at all.
	if not node is BaseButton:
		return "press is only available on a button; walk the layout and use a button ref"
	var button: BaseButton = node
	if button.disabled:
		return "control is disabled"
	if node is OptionButton:
		(node as OptionButton).show_popup()
		return ""
	if node is MenuButton:
		(node as MenuButton).show_popup()
		return ""
	if button.toggle_mode:
		# A real click on a toggle emits `toggled` and then `pressed`; set_pressed() covers the
		# first, so the second is emitted here to stay faithful to a click.
		if not _flip(button):
			return "toggle did not change the control state"
		button.pressed.emit()
		return ""
	button.pressed.emit()
	return ""


func _toggle(node: Object) -> String:
	if not node is BaseButton:
		return "toggle is not available on this control; use a checkbox ref"
	var button: BaseButton = node
	if not button.toggle_mode:
		# set_pressed() on a non-toggle button is a silent no-op in 4.7.1, so reporting success
		# here would be a lie (the old code did exactly that).
		return "not a toggle control"
	if not _flip(button):
		return "toggle did not change the control state"
	return ""


## Flips a toggle button through the engine setter and reports whether the state really moved.
func _flip(button: BaseButton) -> bool:
	var before := button.button_pressed
	button.set_pressed(not before)
	return button.button_pressed != before


func _set_value(node: Object, value: Variant) -> String:
	var text := "" if value == null else str(value)
	if node is Range:
		# Covers EditorSpinSlider, Slider and SpinBox. Assigning Range.value emits
		# value_changed itself, so nothing else is needed here.
		if not text.is_valid_float():
			return "set-value requires a number"
		(node as Range).value = float(text)
		return ""
	if node is LineEdit:
		var edit: LineEdit = node
		edit.text = text
		# Submit-driven editor fields only apply the value once the change is announced
		# (M22), otherwise the text appears and is never committed.
		edit.text_changed.emit(text)
		edit.text_submitted.emit(text)
		return ""
	if node is TextEdit:
		var multi: TextEdit = node
		multi.text = text
		multi.text_changed.emit()
		return ""
	return "set-value is not available on this control"


func _state_of(node: Object) -> Dictionary:
	# Post-action state, so a caller can verify the control really changed.
	if node is BaseButton:
		return {
			"pressed": (node as BaseButton).button_pressed,
			"disabled": (node as BaseButton).disabled,
		}
	if node is Range:
		return { "value": (node as Range).value }
	return {}


func _dismiss(win: Window) -> bool:
	# Window.close_requested is the signal the engine emits when a window is closed and what
	# dialogs/plugins connect their cleanup to; hide() alone skipped it. Emit the request
	# first, keep AcceptDialog.canceled for backwards compatibility, and hide as a fallback
	# so a window without a close handler still goes away.
	win.close_requested.emit()
	if win is AcceptDialog:
		(win as AcceptDialog).canceled.emit()
	if win.visible:
		win.hide()
	return not win.visible
