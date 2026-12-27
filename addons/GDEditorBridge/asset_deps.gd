@tool
extends RefCounted

## Resource dependency graph: what a resource references, and what references it.
##
## [method query] resolves one root (a res:// path or a uid:// id), walks the graph in both
## directions and returns the rows plus the human-readable graph text. Passing
## [code]merged.paths[/code] instead queries several roots in one call, so they all share a
## single reverse index build; that is what the FileSystem context menu uses.
##
## The reverse index (dependency -> users) is built by scanning every scene-like file of the
## project, so it is memoized twice: on this instance and in a module-wide cache keyed on a
## cheap signature. The signature mixes an invalidation generation (bumped by the editor
## filesystem signals), the filesystem identity and a file/directory count plus the newest
## scanned mtime, so a rename or a reimport is noticed even when the file count does not move.
## Pass [code]refresh: true[/code] (or [code]?refresh=1[/code] on the HTTP route) to force a
## rebuild. Every reply reports [code]index_built_at[/code], [code]index_age_ms[/code],
## [code]scanned[/code] and [code]index_cached[/code] so a caller can reason about staleness.
##
## [code]fs[/code] is an injection seam for tests. When it is null the resource filesystem is
## [code]EditorInterface.get_resource_filesystem()[/code] inside the editor and the
## [code]DirAccess[/code] fallback outside it. When a filesystem object is injected, every type
## lookup and the index build go through it and [code]EditorInterface[/code] is never touched.

const MAX_DEPTH := 4
const MAX_TAKE := 200
const MAX_INDEX_DEPTH := 32
const SCAN_EXTENSIONS := ["tscn", "tres", "scn", "res"]
## The import cache is never indexed. It is compared in a normalised form, because the path handed
## to the scanner may spell it with backslashes or in any case.
const IMPORT_CACHE_ROOT := "res://.godot/"
const INVALIDATION_SIGNALS := ["filesystem_changed", "resources_reimported"]
const UID_SCAN_HINT := "if the asset exists, run POST /v1/trigger-editorfs-scan and retry"

# Module-wide index cache, shared by every instance of this script.
static var _shared_valid: bool = false
static var _shared_index: Dictionary = {}
static var _shared_signature: String = ""
static var _shared_scanned: int = 0
static var _shared_built_unix_ms: int = 0
static var _shared_built_ticks_ms: int = 0
static var _invalidation_generation: int = 0
static var _fs_hooks: Dictionary = {}

# Per-instance memo: the common case (same instance, unchanged filesystem) does not even have
# to look at the module cache.
var _memo_valid: bool = false
var _memo_index: Dictionary = {}
var _memo_signature: String = ""
var _memo_scanned: int = 0
var _memo_built_unix_ms: int = 0
var _memo_built_ticks_ms: int = 0


func query(merged: Dictionary, fs: Object = null) -> Dictionary:
	var batch: Variant = merged.get("paths", null)
	if batch != null and not merged.has("path") and not merged.has("uid"):
		return query_many(merged, fs)
	var resolved := _resolve_path(str(merged.get("path", "")), str(merged.get("uid", "")))
	if resolved is Dictionary:
		return resolved
	var options := _read_options(merged, true)
	var fs_obj := _resolve_fs(fs)
	var handle := _resolve_index(fs_obj, bool(options["refresh"]))
	var result := _build_result(str(resolved), options, handle, fs_obj)
	if bool(options["print"]):
		print(str(result.get("graph", "")))
	return result


## Queries several roots against ONE reverse index build. [code]merged.paths[/code] holds
## res:// paths or uid:// ids, and the per-root keys ([code]depth[/code], [code]take[/code],
## [code]refresh[/code], [code]print[/code]) are shared by every entry. Each item of
## [code]results[/code] is shaped exactly like the reply of [method query] and carries its own
## [code]ok[/code], so entries that failed to resolve stay visible in input order.
func query_many(merged: Dictionary, fs: Object = null) -> Dictionary:
	var raw: Variant = merged.get("paths", null)
	var paths: Array = []
	if raw is PackedStringArray:
		paths = Array(raw)
	elif raw is Array:
		paths = raw
	if paths.is_empty():
		return { "ok": false, "error": "paths must be a non-empty array of res:// paths or uid:// ids" }
	var options := _read_options(merged, false)
	var fs_obj := _resolve_fs(fs)
	var resolutions: Array = []
	var failed := 0
	for i in paths.size():
		var resolved := _resolve_path(str(paths[i]), "")
		resolutions.append(resolved)
		if resolved is Dictionary:
			failed += 1
	var handle: Dictionary = {}
	if failed < resolutions.size():
		handle = _resolve_index(fs_obj, bool(options["refresh"]))
	var should_print := bool(options["print"])
	var results: Array = []
	for i in resolutions.size():
		var resolved: Variant = resolutions[i]
		if resolved is Dictionary:
			results.append(resolved)
			continue
		var result := _build_result(str(resolved), options, handle, fs_obj)
		results.append(result)
		if should_print:
			print(str(result.get("graph", "")))
	return {
		"ok": true,
		"count": results.size(),
		"failed_count": failed,
		"results": results,
		"scanned": int(handle.get("scanned", 0)),
		"index_built_at": int(handle.get("built_at", 0)),
		"index_age_ms": int(handle.get("age_ms", 0)),
		"index_cached": bool(handle.get("cached", false)),
	}


## Drops the memoized index (this instance and the module-wide cache) and bumps the
## invalidation generation, so the next request rebuilds it. Useful after a known filesystem
## change, and for tests that swap fixtures behind the same filesystem object.
func invalidate_cache() -> void:
	_memo_valid = false
	_memo_index = {}
	_memo_signature = ""
	_shared_valid = false
	_shared_index = {}
	_shared_signature = ""
	_invalidation_generation += 1


func _resolve_path(path: String, uid: String) -> Variant:
	var raw := path.strip_edges()
	if raw.is_empty():
		raw = uid.strip_edges()
	if raw.is_empty():
		return { "ok": false, "error": "path or uid is required" }
	if raw.begins_with("uid://"):
		var resolved_uid := _uid_to_res_path(raw)
		if resolved_uid.is_empty():
			# The in-memory UID cache is not authoritative: the .uid file may exist while the
			# editor filesystem has not indexed it yet, so tell the caller how to recover.
			return {
				"ok": false,
				"http_status": 404,
				"error": "Unknown or not yet indexed UID: %s - %s" % [raw, UID_SCAN_HINT],
			}
		raw = resolved_uid
	elif not raw.begins_with("res://"):
		return { "ok": false, "error": "path must start with res:// or uid://" }
	if not FileAccess.file_exists(raw) and not ResourceLoader.exists(raw):
		return { "ok": false, "http_status": 404, "error": "Asset not found: %s" % raw }
	return raw


func _resolve_fs(fs: Object) -> Object:
	# Default path (fs == null): the editor singleton inside the editor, nothing outside it.
	# An injected object is used verbatim, so a test never reaches EditorInterface.
	if fs != null:
		return fs
	if not Engine.is_editor_hint():
		return null
	return EditorInterface.get_resource_filesystem()


func _read_options(merged: Dictionary, default_print: bool) -> Dictionary:
	# Defaults preserved from the original single-query behaviour: depth 1, take 80, print true.
	var depth := 1
	if merged.has("depth"):
		depth = clampi(int(merged.get("depth", 1)), 1, MAX_DEPTH)
	var take := 80
	if merged.has("take"):
		take = clampi(int(merged.get("take", 80)), 1, MAX_TAKE)
	return {
		"depth": depth,
		"take": take,
		"print": _coerce_bool(merged.get("print", default_print), default_print),
		"refresh": _coerce_bool(merged.get("refresh", false), false),
	}


func _build_result(root_path: String, options: Dictionary, handle: Dictionary, fs: Object) -> Dictionary:
	var index: Dictionary = handle.get("index", {})
	var depth := int(options.get("depth", 1))
	var take := int(options.get("take", 80))
	var outgoing := _walk(root_path, depth, take, true, index, fs)
	var incoming := _walk(root_path, depth, take, false, index, fs)
	var referencing_truncated := bool(outgoing.get("truncated", false))
	var referenced_by_truncated := bool(incoming.get("truncated", false))
	return {
		"ok": true,
		"path": root_path,
		"uid": _uid_of(root_path),
		"type": _type_of(root_path, fs),
		"depth": depth,
		"take": take,
		"referencing": outgoing.get("items", []),
		"referenced_by": incoming.get("items", []),
		"graph": _format_graph(root_path, outgoing, incoming),
		"scanned": int(handle.get("scanned", 0)),
		"truncated": referencing_truncated or referenced_by_truncated,
		"referencing_truncated": referencing_truncated,
		"referenced_by_truncated": referenced_by_truncated,
		"depth_limited": bool(outgoing.get("depth_limited", false)) or bool(incoming.get("depth_limited", false)),
		"index_built_at": int(handle.get("built_at", 0)),
		"index_age_ms": int(handle.get("age_ms", 0)),
		"index_cached": bool(handle.get("cached", false)),
	}


func _walk(root_path: String, depth: int, take: int, outgoing: bool, index: Dictionary, fs: Object) -> Dictionary:
	var items: Array = []
	var seen := { root_path: true }
	var frontier: Array = [root_path]
	var truncated := false
	var remaining := depth
	while remaining > 0:
		remaining -= 1
		var next_frontier: Array = []
		for current in frontier:
			var budget := take - items.size()
			if budget <= 0:
				truncated = true
				break
			var found := _neighbors(str(current), outgoing, index, budget, seen, fs)
			var rows: Array = found.get("rows", [])
			for row in rows:
				var entry: Dictionary = row
				var path := str(entry.get("path", ""))
				if path.is_empty() or seen.has(path):
					continue
				seen[path] = true
				items.append(entry)
				next_frontier.append(path)
			if bool(found.get("dropped", false)):
				truncated = true
				break
		frontier = next_frontier
		if truncated or frontier.is_empty():
			break
	return {
		"items": items,
		"returned": items.size(),
		"truncated": truncated,
		# The walk stopped on the depth limit with unexplored nodes still queued: there may be
		# more of the graph beyond it, which is what "truncated" alone cannot express.
		"depth_limited": not truncated and not frontier.is_empty(),
	}


func _neighbors(path: String, outgoing: bool, index: Dictionary, budget: int, seen: Dictionary, fs: Object) -> Dictionary:
	# Collect the candidate paths first (deduplicated through a Dictionary and filtered by the
	# visited set), then build rows only for as many as the remaining budget allows: every row
	# costs two or three filesystem lookups.
	var candidates: Dictionary = {}
	if outgoing:
		for token in ResourceLoader.get_dependencies(path):
			var dep := _dependency_to_res_path(str(token))
			if dep.is_empty() or dep == path or seen.has(dep):
				continue
			candidates[dep] = true
	else:
		var users: Array = index.get(path, [])
		for user in users:
			var user_path := str(user)
			if user_path.is_empty() or user_path == path or seen.has(user_path):
				continue
			candidates[user_path] = true
	var paths: Array = candidates.keys()
	paths.sort()
	var rows: Array = []
	var dropped := false
	for i in paths.size():
		if rows.size() >= budget:
			dropped = true
			break
		rows.append(_row(str(paths[i]), fs))
	return { "rows": rows, "dropped": dropped }


func _resolve_index(fs: Object, force: bool) -> Dictionary:
	_ensure_invalidation_hooked(fs)
	var signature := _index_signature(fs)
	if not force:
		if _memo_valid and signature == _memo_signature:
			return _index_handle(true)
		if _shared_valid and signature == _shared_signature:
			_adopt_shared_index()
			return _index_handle(true)
	var built := _build_reverse_index(fs)
	var now_unix_ms := int(Time.get_unix_time_from_system() * 1000.0)
	var now_ticks_ms := Time.get_ticks_msec()
	_memo_valid = true
	_memo_index = built.get("index", {})
	_memo_signature = signature
	_memo_scanned = int(built.get("scanned", 0))
	_memo_built_unix_ms = now_unix_ms
	_memo_built_ticks_ms = now_ticks_ms
	_shared_valid = true
	_shared_index = _memo_index
	_shared_signature = signature
	_shared_scanned = _memo_scanned
	_shared_built_unix_ms = now_unix_ms
	_shared_built_ticks_ms = now_ticks_ms
	return _index_handle(false)


func _adopt_shared_index() -> void:
	_memo_valid = true
	_memo_index = _shared_index
	_memo_signature = _shared_signature
	_memo_scanned = _shared_scanned
	_memo_built_unix_ms = _shared_built_unix_ms
	_memo_built_ticks_ms = _shared_built_ticks_ms


func _index_handle(cached: bool) -> Dictionary:
	return {
		"index": _memo_index,
		"scanned": _memo_scanned,
		"built_at": _memo_built_unix_ms,
		"age_ms": maxi(Time.get_ticks_msec() - _memo_built_ticks_ms, 0),
		"cached": cached,
	}


func _index_signature(fs: Object) -> String:
	var counts := _fingerprint(fs)
	var fs_id := 0
	if fs != null:
		fs_id = fs.get_instance_id()
	return "gen=%d|fs=%d|files=%d|dirs=%d|mtime=%d" % [
		_invalidation_generation,
		fs_id,
		int(counts["files"]),
		int(counts["dirs"]),
		int(counts["mtime"]),
	]


func _fingerprint(fs: Object) -> Dictionary:
	# Cheap staleness signature: the editor tree is already in memory, so counting it only reads
	# two counters per directory and never touches a file. (EditorFileSystemDirectory exposes no
	# modification time, which is why the editor side relies on the generation counter for
	# renames that keep the file count.)
	var counts := { "files": 0, "dirs": 0, "mtime": 0 }
	if fs != null:
		if fs.has_method("get_filesystem"):
			var dir: Variant = fs.call("get_filesystem")
			if dir is Object:
				_count_fs_dir(dir, counts, 0)
		return counts
	# Outside the editor the same information comes from a DirAccess walk, which is still far
	# cheaper than parsing every scene-like file.
	_count_dir("res://", counts, 0, null)
	return counts


func _count_fs_dir(dir: Variant, counts: Dictionary, depth: int) -> void:
	if not (dir is Object) or depth > MAX_INDEX_DEPTH:
		return
	if not dir.has_method("get_file_count") or not dir.has_method("get_subdir_count"):
		return
	counts["files"] = int(counts["files"]) + int(dir.call("get_file_count"))
	var subdirs := int(dir.call("get_subdir_count"))
	for i in subdirs:
		var sub: Variant = dir.call("get_subdir", i)
		if not (sub is Object) or not sub.has_method("get_name"):
			continue
		if str(sub.call("get_name")).begins_with("."):
			continue
		counts["dirs"] = int(counts["dirs"]) + 1
		_count_fs_dir(sub, counts, depth + 1)


func _count_dir(path: String, counts: Dictionary, depth: int, visited: Variant) -> void:
	# DirAccess cannot resolve physical links, so a junction loop is stopped by the depth cap
	# while "visited" keeps a directory reached through two routes from being walked twice.
	var visited_dirs: Dictionary = visited if visited is Dictionary else {}
	if depth > MAX_INDEX_DEPTH:
		return
	var key := _canonical_dir(path)
	if visited_dirs.has(key):
		return
	visited_dirs[key] = true
	for name in DirAccess.get_files_at(path):
		var file_name := str(name)
		if file_name.begins_with("."):
			continue
		counts["files"] = int(counts["files"]) + 1
		var full_path := path.path_join(file_name)
		if SCAN_EXTENSIONS.has(full_path.get_extension().to_lower()):
			counts["mtime"] = maxi(int(counts["mtime"]), FileAccess.get_modified_time(full_path))
	for name in DirAccess.get_directories_at(path):
		var dir_name := str(name)
		if dir_name.begins_with("."):
			continue
		counts["dirs"] = int(counts["dirs"]) + 1
		_count_dir(path.path_join(dir_name), counts, depth + 1, visited_dirs)


func _ensure_invalidation_hooked(fs: Object) -> void:
	# EditorFileSystem.filesystem_changed / .resources_reimported fire whenever the project
	# filesystem changes, so they are the cheapest invalidation source. They are hooked once per
	# filesystem object in this process; the stored Callable is only replaced when the previous
	# one died, and the engine silently skips a connection whose target was freed. The hook is
	# only a fast path - the index signature also carries a file/directory fingerprint - so a
	# filesystem that exposes no signals keeps working without it.
	if fs == null:
		return
	var key := fs.get_instance_id()
	var existing: Variant = _fs_hooks.get(key)
	if existing is Callable:
		var existing_callable: Callable = existing
		if existing_callable.is_valid():
			return
	var callable := Callable(self, "_on_filesystem_invalidated")
	var hooked := false
	for signal_name in INVALIDATION_SIGNALS:
		if not fs.has_signal(signal_name):
			continue
		if fs.is_connected(signal_name, callable):
			hooked = true
			continue
		if fs.connect(signal_name, callable) == OK:
			hooked = true
	if hooked:
		_fs_hooks[key] = callable


func _on_filesystem_invalidated(_first: Variant = null, _second: Variant = null) -> void:
	# Connected to filesystem_changed (no argument) and resources_reimported (one argument);
	# the defaults absorb either arity.
	_invalidation_generation += 1


func _build_reverse_index(fs: Object) -> Dictionary:
	# Builds dependency -> [users] for every scene-like file of the project. Only the reverse
	# direction is indexed; the outgoing direction is read live for the nodes actually visited,
	# so a rename that the editor has not rescanned yet is still reported correctly.
	var index := {}
	var scanned := 0
	var dir: Variant = null
	if fs != null and fs.has_method("get_filesystem"):
		dir = fs.call("get_filesystem")
	if dir is Object:
		scanned = _index_fs_dir(dir, index, scanned, 0)
	else:
		scanned = _index_dir("res://", index, scanned, null, 0)
	return { "index": index, "scanned": scanned }


func _index_fs_dir(dir: Variant, index: Dictionary, scanned: int, depth: int = 0) -> int:
	# Duck-typed on purpose: an injected filesystem (tests) may return its own directory object.
	if not (dir is Object) or depth > MAX_INDEX_DEPTH:
		return scanned
	if not dir.has_method("get_file_count"):
		return scanned
	var file_count := int(dir.call("get_file_count"))
	for i in file_count:
		scanned = _index_file(str(dir.call("get_file_path", i)), index, scanned)
	if not dir.has_method("get_subdir_count"):
		return scanned
	var subdir_count := int(dir.call("get_subdir_count"))
	for i in subdir_count:
		var sub: Variant = dir.call("get_subdir", i)
		if not (sub is Object) or not sub.has_method("get_name"):
			continue
		if str(sub.call("get_name")).begins_with("."):
			continue
		scanned = _index_fs_dir(sub, index, scanned, depth + 1)
	return scanned


func _index_dir(path: String, index: Dictionary, scanned: int, visited: Variant = null, depth: int = 0) -> int:
	# Behaviour of the original walk (dot directories skipped, extension filter in _index_file)
	# plus loop protection: the depth cap stops a junction/symlink cycle and "visited" keeps a
	# directory reached through two routes from being scanned twice. A mutable container is
	# deliberately not used as a default argument (defaults are shared between calls).
	var visited_dirs: Dictionary = visited if visited is Dictionary else {}
	if depth > MAX_INDEX_DEPTH:
		return scanned
	var key := _canonical_dir(path)
	if visited_dirs.has(key):
		return scanned
	visited_dirs[key] = true
	for name in DirAccess.get_files_at(path):
		scanned = _index_file(path.path_join(str(name)), index, scanned)
	for name in DirAccess.get_directories_at(path):
		var dir_name := str(name)
		if dir_name.begins_with("."):
			continue
		scanned = _index_dir(path.path_join(dir_name), index, scanned, visited_dirs, depth + 1)
	return scanned


## True for every spelling of the import cache root. The comparison folds the separator style and
## the case first, so "res://.godot\\x.tscn" and "res://.GODOT/x.tscn" are refused exactly like the
## canonical spelling. A res:// path reaches the scanner from a caller or from the editor, and the
## guard must not depend on how that caller spelled the separator.
func _in_import_cache(path: String) -> bool:
	var normalized := path.replace("\\", "/").to_lower()
	return normalized.begins_with(IMPORT_CACHE_ROOT)


func _index_file(path: String, index: Dictionary, scanned: int) -> int:
	if not SCAN_EXTENSIONS.has(path.get_extension().to_lower()):
		return scanned
	# Every spelling of the import cache is refused, not only the canonical "res://.godot/".
	if _in_import_cache(path):
		return scanned
	scanned += 1
	for token in ResourceLoader.get_dependencies(path):
		var dep := _dependency_to_res_path(str(token))
		# Only res:// targets can ever be looked up as a root, so anything unresolved (a raw
		# uid:// token) is not worth an index entry.
		if dep == path or not dep.begins_with("res://"):
			continue
		if not index.has(dep):
			index[dep] = []
		var users: Array = index[dep]
		if not users.has(path):
			users.append(path)
	return scanned


func _dependency_to_res_path(dep_token: String) -> String:
	# Tokens come from ResourceLoader.get_dependencies() and are either a single section (the
	# path) or three "uid://...::<type>::res://fallback" sections. The UID is resolved FIRST:
	# after a rename or a move the fallback path is stale while the UID still points at the live
	# file. The res:// fallback comes second, then the raw token as a last resort.
	var token := dep_token.strip_edges()
	if token.is_empty():
		return ""
	var sections := token.split("::")
	var first := str(sections[0])
	if first.begins_with("uid://"):
		var from_uid := _uid_to_res_path(first)
		if not from_uid.is_empty():
			return from_uid
	if sections.size() >= 3:
		var fallback := str(sections[2])
		if fallback.begins_with("res://"):
			return fallback
	if first.begins_with("res://"):
		return first
	# Unresolvable: keep the raw token so the dependency stays visible instead of vanishing.
	# Rows built from such a token carry "unresolved": true.
	return token


func _uid_to_res_path(uid_text: String) -> String:
	if not _is_uid_text(uid_text):
		return ""
	var id := ResourceUID.text_to_id(uid_text)
	if id == ResourceUID.INVALID_ID:
		return ""
	if ResourceUID.has_id(id):
		return ResourceUID.get_id_path(id)
	# Not in the in-memory cache: uid_to_path() goes through the same lookup but can still
	# resolve it (it triggers the editor UID startup scan), at the price of one engine error
	# print for a UID that is genuinely unknown.
	return ResourceUID.uid_to_path(uid_text)


func _is_uid_text(text: String) -> bool:
	# Well-formedness check so a malformed uid:// never reaches ResourceUID. text_to_id() only
	# accepts the characters below and returns INVALID_ID for anything else.
	if not text.begins_with("uid://") or text == "uid://<invalid>":
		return false
	var body := text.substr(6)
	if body.is_empty():
		return false
	for i in body.length():
		var c := body[i]
		if c >= "0" and c <= "9":
			continue
		if c >= "a" and c <= "z":
			continue
		return false
	return true


func _canonical_dir(path: String) -> String:
	var abs_path := ProjectSettings.globalize_path(path)
	if abs_path.is_empty():
		return path.simplify_path()
	return abs_path.simplify_path()


func _row(path: String, fs: Object) -> Dictionary:
	if not path.begins_with("res://"):
		# A dependency token that could not be resolved to a res:// path (for example a uid://
		# with no known mapping). Report it verbatim; "missing" is set because its existence
		# could not be confirmed.
		return {
			"path": path,
			"uid": "",
			"type": "",
			"missing": true,
			"unresolved": true,
		}
	return {
		"path": path,
		"uid": _uid_of(path),
		"type": _type_of(path, fs),
		"missing": not FileAccess.file_exists(path) and not ResourceLoader.exists(path),
		"unresolved": false,
	}


func _uid_of(path: String) -> String:
	if not path.begins_with("res://"):
		return ""
	var id := ResourceLoader.get_resource_uid(path)
	if id == ResourceUID.INVALID_ID:
		return ""
	return ResourceUID.id_to_text(id)


func _type_of(path: String, fs: Object) -> String:
	if fs == null or not fs.has_method("get_file_type"):
		return ""
	return str(fs.call("get_file_type", path))


func _format_graph(root_path: String, referencing: Dictionary, referenced_by: Dictionary) -> String:
	var lines: PackedStringArray = PackedStringArray()
	lines.append("[GDEditorBridge] Dependency graph %s" % root_path)
	_append_section(lines, "referencing", referencing)
	_append_section(lines, "referenced_by", referenced_by)
	return "\n".join(lines)


func _append_section(lines: PackedStringArray, title: String, section: Dictionary) -> void:
	var items: Array = section.get("items", [])
	var markers := ""
	if section.get("truncated", false):
		markers += " truncated"
	if section.get("depth_limited", false):
		markers += " depth-limited"
	lines.append("%s (%d)%s:" % [title, items.size(), markers])
	if items.is_empty():
		lines.append("  (none)")
		return
	for item in items:
		var path := str(item.get("path", ""))
		var type_name := str(item.get("type", ""))
		var suffix := ""
		if item.get("missing", false):
			suffix += " missing"
		if item.get("unresolved", false):
			suffix += " unresolved"
		if type_name.is_empty():
			lines.append("  %s%s" % [path, suffix])
		else:
			lines.append("  %s  [%s]%s" % [path, type_name, suffix])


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
