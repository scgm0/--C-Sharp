@tool
extends RefCounted

## LINQ-style query over a node tree: from / where / select / order_by / skip / take, where
## skip/take page the matched nodes. The default depth is 1 (the start node plus one level below).
##
## configure() validates the whole query and returns "" on success or an error string; the parsed
## query is only committed to the instance after every part of it passed, so a failed configure()
## cannot leave half-updated state. execute() then walks the subtree, filters it and projects it.
##
## Invariants that are easy to get wrong:
## - The reply describes the tree as it was at the start of the request. A property getter can free
##   or reparent nodes while the walk runs, so every access is guarded with is_instance_valid() and a
##   node that disappears is reported instead of corrupting the walk or the reply.
## - `depth` counts levels below the start node (depth = 0 keeps only the start node) and is capped
##   at MAX_DEPTH; one request visits at most MAX_NODES nodes.
## - Array.slice(begin, end) is end-exclusive, hence matched.slice(_skip, _skip + _take).
## - The "regex" op is a substring search: wrap the pattern in ^...$ for an exact match. Every pattern
##   is compiled exactly once in configure() and searched over a capped subject string.
## - A comparison that falls back to text (mixed or exotic types) records a warning in the reply
##   instead of silently guessing, and a field that is not a number never compares as 0.
## - `matched` counts the matches found while scanning; it is a lower bound whenever truncated,
##   collection_truncated or depth_limited is true.

const DEFAULT_SELECT := ["name", "path", "class", "child_count"]
const DEFAULT_TAKE := 50
const MAX_TAKE := 200

## Hard per-request work limits: MAX_NODES stops the walk (collection_truncated), MAX_DEPTH stops it
## at the depth boundary (depth_limited).
const MAX_NODES := 20000
const MAX_DEPTH := 64

## Regex matching runs on the editor main thread, so the subject text is capped; a cap that could
## hide a match is reported instead of silently changing the answer.
const MAX_REGEX_SUBJECT_BYTES := 4096
## One property value is at most this many characters of JSON; longer values become a preview.
const MAX_PROPERTY_CHARS := 8192
## Collections are emitted up to this many entries and this many levels deep (a self-referencing
## Array/Dictionary would otherwise recurse forever).
const MAX_JSON_ITEMS := 2048
const MAX_JSON_DEPTH := 16
## PackedByteArray is reported as a length plus the base64 of its first bytes, never as a byte list.
const MAX_BYTE_ARRAY_PREFIX := 256
## At most this many warnings are kept per reply; the rest are counted and summarised.
const MAX_WARNINGS := 32

## Every supported where op; anything else is rejected by configure().
const OPS := ["eq", "neq", "contains", "regex", "is", "inherits", "gt", "lt", "is_null", "exists"]

var _scope: String = "edited_scene"
var _from: String = ""
var _depth: int = 1
var _where: Array = []
var _select: Array = DEFAULT_SELECT.duplicate()
var _order_by: String = ""
var _skip: int = 0
var _take: int = DEFAULT_TAKE
var _root: Node
var _configured: bool = false
var _order_key_type: String = ""
var _warnings: Array = []
var _suppressed_warnings: int = 0
var _warned: Dictionary = {}


func configure(query: Dictionary, root: Node = null) -> String:
	# Everything is validated into locals first; the member fields are only written on success.
	var scope := str(query.get("scope", "edited_scene"))
	if scope != "edited_scene" and scope != "editor_ui":
		return "scope must be edited_scene or editor_ui"

	var from_path := str(query.get("from", ""))
	if from_path == "/" or from_path == ".":
		from_path = ""
	from_path = from_path.trim_prefix("/")
	if _climbs_up(from_path):
		return "from must be a path inside the scope root"

	var depth := int(query.get("depth", 1))
	if depth < 0:
		depth = 0
	if depth > MAX_DEPTH:
		depth = MAX_DEPTH
	var skip := maxi(int(query.get("skip", 0)), 0)
	var take := clampi(int(query.get("take", DEFAULT_TAKE)), 1, MAX_TAKE)
	var order_by := str(query.get("order_by", ""))

	var raw_select: Variant = query.get("select", DEFAULT_SELECT)
	var select_error := _validate_select(raw_select)
	if not select_error.is_empty():
		return select_error

	var predicates: Array = []
	var where_error := _parse_where(query, predicates)
	if not where_error.is_empty():
		return where_error

	var scope_root: Node = null
	if root != null:
		# The injected root replaces the editor scope entirely, so this path never reaches
		# EditorInterface; that is what makes the query usable outside the editor.
		if not is_instance_valid(root):
			return "root must be a valid node"
		scope_root = root
	else:
		scope_root = _resolve_scope_root(scope)
	if scope_root == null:
		if scope == "edited_scene":
			return "No scene is currently open"
		return "Editor UI root is unavailable"

	# Validation passed: commit the request.
	_scope = scope
	_from = from_path
	_depth = depth
	_skip = skip
	_take = take
	_order_by = order_by
	_select = _parse_select(raw_select)
	_where = predicates
	_root = scope_root
	_configured = true
	_order_key_type = ""
	_warnings.clear()
	_suppressed_warnings = 0
	_warned.clear()
	return ""


func execute() -> Dictionary:
	if not _configured:
		return {
			"ok": false,
			"error": "configure() must succeed before execute()",
		}
	var start: Node = _resolve_from(_root, _from)
	if start == null:
		return {
			"ok": false,
			"error": "Node not found: %s" % (_from if not _from.is_empty() else "<scope root>"),
		}
	var matched: Array = []
	var stats: Dictionary = _collect(start, matched)
	var total: int = matched.size()
	if not _order_by.is_empty():
		matched = _ordered(matched)
	var page: Array = matched.slice(_skip, _skip + _take)
	var items: Array = []
	for node in page:
		items.append(_project(node))
	var returned: int = items.size()
	var stopped_early: bool = bool(stats["stopped_early"])
	# truncated is paging only: a short page means more matches were found than are returned, and a
	# page cut short by the walk limit may have more behind it. matched is a lower bound in the
	# latter case as well as whenever the walk hit MAX_NODES or the depth boundary.
	var truncated: bool = _skip + returned < total or stopped_early
	var result := {
		"ok": true,
		"scope": _scope,
		"from": _project(start),
		"depth": _depth,
		"items": items,
		"skipped": _skip,
		"take": _take,
		"returned": returned,
		"matched": total,
		"truncated": truncated,
		"nodes_visited": int(stats["nodes_visited"]),                 # nodes inspected by the walk
		"collection_truncated": bool(stats["collection_truncated"]),  # walk stopped before the end
		"depth_limited": bool(stats["depth_limited"]),                # walk stopped at the depth cap
		"order_by_type": _order_key_type,                             # "numeric", "string" or ""
	}
	var notes: Array = _warnings.duplicate()
	if _suppressed_warnings > 0:
		notes.append("%d further warnings were suppressed" % _suppressed_warnings)
	if not notes.is_empty():
		result["warnings"] = notes
	return result


func resolve_node(scope: String, path: String, root: Node = null) -> Variant:
	_scope = scope
	if root != null:
		# Injected root: never reaches EditorInterface.
		if not is_instance_valid(root):
			return null
		_root = root
	else:
		_root = _resolve_scope_root(scope)
	if _root == null:
		return null
	if path == "/" or path == ".":
		path = ""
	return _resolve_from(_root, path.trim_prefix("/"))


func project_node(node: Node, select: Array, include_properties: bool) -> Dictionary:
	# routes.gd calls this on a fresh instance, so _root is null and the path of `node` is ".".
	_root = _resolve_scope_root() if _root != null else node
	_select = _parse_select(select)
	var row := _project(node)
	if include_properties:
		row["properties"] = _dump_properties(node)
	return row


func _validate_select(raw: Variant) -> String:
	if raw is String or raw is StringName or raw is PackedStringArray or raw is Array:
		return ""
	# A wrong type used to fall back to DEFAULT_SELECT silently, which hid client typos.
	return "select must be a string or an array of field names"


func _parse_select(raw: Variant) -> Array:
	var fields: Array = []
	if raw is PackedStringArray:
		for item in raw:
			fields.append(str(item))
	elif raw is Array:
		for item in raw:
			fields.append(str(item))
	elif raw is String or raw is StringName:
		for item in str(raw).split(","):
			var field := item.strip_edges()
			if not field.is_empty():
				fields.append(field)
	if fields.is_empty():
		fields = DEFAULT_SELECT.duplicate()
	if fields.has("child_count") and not fields.has("has_children"):
		fields.append("has_children")
	return fields


## Parses and validates every predicate into `out`. An empty return means success; otherwise the
## string is the client-facing reason. A present but unusable `where` used to be dropped silently,
## which made the filter vanish and answered every node with ok:true.
func _parse_where(query: Dictionary, out: Array) -> String:
	var raw: Variant = query.get("where", [])
	if raw == null:
		raw = []  # an explicit null means "no filter"
	elif raw is String or raw is StringName:
		var text := str(raw).strip_edges()
		if text.is_empty():
			raw = []
		else:
			var json := JSON.new()
			if json.parse(text) != OK:
				return "where is not valid JSON: %s" % json.get_error_message()
			if not (json.data is Array):
				return "where must be a JSON array of predicate objects"
			raw = json.data
	if not (raw is Array):
		return "where must be an array of predicate objects"
	var index := 0
	for item in raw:
		if not (item is Dictionary):
			return "where[%d] must be an object" % index
		var error := _build_predicate(item, index, out)
		if not error.is_empty():
			return error
		index += 1
	var of_type := str(query.get("of_type", ""))
	if not of_type.is_empty():
		out.append({ "field": "class", "op": "inherits", "value": of_type })
	var name_contains := str(query.get("name_contains", ""))
	if not name_contains.is_empty():
		out.append({ "field": "name", "op": "contains", "value": name_contains })
	return ""


## Validates one predicate and stores the runnable form (with the compiled RegEx) in `out`.
##
## An absent or null "value" is rejected for every op that cannot work without one (contains, regex,
## is, inherits): the value is stringified, and str(null) is the literal text "<null>", so such an op
## used to be accepted and silently searched for (or compared with) that text. eq/neq may compare
## against a null field and is_null/exists ask about the field itself, so those keep accepting a
## missing value.
func _build_predicate(raw: Dictionary, index: int, out: Array) -> String:
	var field := str(raw.get("field", "")).strip_edges()
	if field.is_empty():
		return "where[%d].field must be a non-empty string" % index
	var op := str(raw.get("op", "eq")).strip_edges()
	if not OPS.has(op):
		return "where[%d].op '%s' is not supported (expected one of %s)" % [index, op, ", ".join(PackedStringArray(OPS))]
	var predicate := { "field": field, "op": op, "value": raw.get("value", null) }
	match op:
		"regex":
			var pattern := str(predicate["value"])
			# The null check comes first on purpose: str(null) is the non-empty text "<null>", which
			# would compile as a pattern and search for that literal instead of being rejected.
			if predicate["value"] == null or pattern.is_empty():
				return "where[%d].value must be a non-empty regular expression for op '%s'" % [index, op]
			# Compiled once here instead of once per node and predicate.
			var regex := RegEx.new()
			var code := regex.compile(pattern)
			if code != OK:
				return "where[%d].value is not a valid regular expression: %s" % [index, error_string(code)]
			predicate["regex"] = regex
		"is", "inherits":
			var expected_class := str(predicate["value"]).strip_edges()
			if predicate["value"] == null or expected_class.is_empty():
				return "where[%d].value must be a class name for op '%s'" % [index, op]
			predicate["value"] = expected_class
		"contains":
			# contains needs something to look for, and on a text field the value is stringified too,
			# so a null one is the same hole: it would search for the literal "<null>" instead of
			# being rejected.
			if predicate["value"] == null:
				return "where[%d].value must not be null for op '%s'" % [index, op]
		"gt", "lt":
			var number: Variant = _coerce_number(predicate["value"])
			if number == null:
				return "where[%d].value must be a number for op '%s'" % [index, op]
			predicate["value"] = number
		_:
			pass
	out.append(predicate)
	return ""


## Numbers and numeric strings only: gt/lt must not coerce "abc" to 0.0 and then answer wrongly.
func _coerce_number(value: Variant) -> Variant:
	match typeof(value):
		TYPE_INT, TYPE_FLOAT:
			if typeof(value) == TYPE_FLOAT and (is_nan(float(value)) or is_inf(float(value))):
				return null
			return value
		TYPE_STRING, TYPE_STRING_NAME:
			var text := str(value).strip_edges()
			if not text.is_valid_float():
				return null
			var number := text.to_float()
			if is_nan(number) or is_inf(number):
				return null
			return number
	return null


## The only place in this file that reaches EditorInterface. Returns null outside the editor
## (headless tests, a non-editor main loop) or when the editor has nothing to give us, so every
## caller can fail with a message instead of an engine error.
func _resolve_scope_root(scope: String = "") -> Node:
	if not Engine.is_editor_hint():
		return null
	# Engine.get_singleton("EditorInterface") errors on an editor-only singleton outside the editor,
	# which is why the is_editor_hint() check above has to come first.
	var editor: Variant = Engine.get_singleton("EditorInterface")
	if editor == null:
		return null
	var wanted := _scope if scope.is_empty() else scope
	if wanted == "editor_ui":
		return editor.get_base_control() as Node
	return editor.get_edited_scene_root() as Node


func _resolve_from(root: Node, path: String) -> Node:
	if root == null or not is_instance_valid(root):
		return null
	if path.is_empty():
		return root
	if _climbs_up(path):
		# NodePath would happily walk up; a request must not escape the scope root.
		return null
	return root.get_node_or_null(NodePath(path))


## True for a node path that would climb out of the scope root ("..", "../x", "a/../b", "a/..").
func _climbs_up(path: String) -> bool:
	return path == ".." or path.begins_with("../") or path.contains("/../") or path.ends_with("/..")


## Walks the subtree from `start` and appends every matching node to `out`.
##
## The explicit work list replaces the old recursion (a deeply nested tree would overflow the
## GDScript call stack). Children are pushed in reverse so the visit order stays the old recursive
## pre-order - parent first, then children left to right - which keeps items and paging stable. The
## walk stops as soon as skip + take matches are known, unless order_by needs the full set. Returns
## the walk statistics.
func _collect(start: Node, out: Array) -> Dictionary:
	var visited := 0
	var capped := false
	var depth_limited := false
	var stopped_early := false
	var need_all := not _order_by.is_empty()
	var target := _skip + _take
	var pending: Array = [[start, _depth]]
	while not pending.is_empty():
		if visited >= MAX_NODES:
			capped = true
			break
		var entry: Array = pending.pop_back()
		var node: Node = entry[0]
		if not is_instance_valid(node):
			_warn_once("walk:freed", "a node was freed by another node's property getter while the tree was walked; it was skipped")
			continue
		visited += 1
		if _matches_where(node):
			out.append(node)
			if not need_all and out.size() >= target:
				# The work list still holds unvisited nodes, so more matches may exist; the reply
				# reports truncated in that case.
				stopped_early = not pending.is_empty()
				break
		var remaining: int = entry[1]
		if remaining <= 0:
			if node.get_child_count() > 0:
				depth_limited = true
			continue
		var children: Array = node.get_children()
		for index in range(children.size() - 1, -1, -1):
			pending.append([children[index], remaining - 1])
	return {
		"nodes_visited": visited,
		"collection_truncated": capped or stopped_early,
		"depth_limited": depth_limited,
		"stopped_early": stopped_early,
	}


## Decorate-sort-undecorate: each sort key is read exactly once instead of O(n log n) property
## reads, numeric fields sort numerically (child_count gives 1, 2, 10 instead of 1, 10, 2) and equal
## keys keep the walk order. Sets _order_key_type for the reply.
func _ordered(nodes: Array) -> Array:
	var decorated: Array = []
	var numeric := true
	for index in nodes.size():
		var node: Node = nodes[index]
		if not is_instance_valid(node):
			continue
		var value: Variant = _field_value(node, _order_by)
		var type_value := typeof(value)
		if type_value == TYPE_INT or type_value == TYPE_FLOAT:
			var number := float(value)
			if is_nan(number) or is_inf(number):
				# NaN/Inf have no total order, so they are sorted as text like any other value.
				numeric = false
				_warn_once("order:nonfinite:" + _order_by, "order_by field '%s' holds a non-finite number; it is sorted as text" % _order_by)
		else:
			numeric = false
		decorated.append([value, index, node])
	if decorated.is_empty():
		_order_key_type = ""
		return []
	_order_key_type = "numeric" if numeric else "string"
	for entry in decorated:
		entry[0] = float(entry[0]) if numeric else _safe_str(entry[0])
	decorated.sort_custom(_compare_decorated)
	var ordered: Array = []
	for entry in decorated:
		ordered.append(entry[2])
	return ordered


func _compare_decorated(a: Array, b: Array) -> bool:
	var left: Variant = a[0]
	var right: Variant = b[0]
	if typeof(left) == TYPE_STRING or typeof(right) == TYPE_STRING:
		var left_text := _safe_str(left)
		var right_text := _safe_str(right)
		if left_text == right_text:
			return int(a[1]) < int(b[1])
		return left_text < right_text
	var left_number := float(left)
	var right_number := float(right)
	if left_number == right_number:
		return int(a[1]) < int(b[1])
	return left_number < right_number


func _matches_where(node: Node) -> bool:
	# A getter on a previously matched node can free this one mid-request.
	if not is_instance_valid(node):
		return false
	for predicate in _where:
		if not _match_one(node, predicate):
			return false
	return true


func _match_one(node: Node, predicate: Dictionary) -> bool:
	if not is_instance_valid(node):
		return false
	var field := str(predicate.get("field", ""))
	var op := str(predicate.get("op", "eq"))
	var expected: Variant = predicate.get("value", null)
	var actual: Variant = _field_value(node, field)
	match op:
		"eq":
			return _values_equal(actual, expected, field)
		"neq":
			return not _values_equal(actual, expected, field)
		"contains":
			return _value_contains(actual, expected, field)
		"regex":
			var regex: RegEx = predicate.get("regex")
			if regex == null:
				return false  # unreachable: configure() compiles the pattern or rejects the query
			# Substring search: an exact match needs ^...$ in the pattern.
			return regex.search(_regex_subject(_safe_str(actual), field)) != null
		"is":
			return node.get_class() == str(expected)
		"inherits":
			return node.is_class(str(expected))
		"gt", "lt":
			return _compare_numbers(actual, expected, op, field)
		"is_null":
			return actual == null
		"exists":
			# The explicit opposite of is_null, and the only way to ask whether the field exists.
			return _field_present(node, field)
		_:
			return false


## Typed equality: numbers compare numerically (int/int exactly, so 1 matches 1.0 but without float
## rounding), bools as bools, text as text, null only with null. Anything else keeps the legacy
## str() comparison with a warning, so a mixed comparison is never silently reported as "no match".
func _values_equal(actual: Variant, expected: Variant, field: String) -> bool:
	var type_actual := typeof(actual)
	var type_expected := typeof(expected)
	if type_actual == TYPE_NIL or type_expected == TYPE_NIL:
		return type_actual == TYPE_NIL and type_expected == TYPE_NIL
	if _is_number_type(type_actual) and _is_number_type(type_expected):
		if type_actual == TYPE_INT and type_expected == TYPE_INT:
			return actual == expected
		if is_nan(float(actual)) or is_nan(float(expected)):
			_warn_once("compare:nan:" + field, "field '%s' holds NaN, which equals nothing" % field)
			return false
		return float(actual) == float(expected)
	if type_actual == TYPE_BOOL and type_expected == TYPE_BOOL:
		return actual == expected
	if _is_text_type(type_actual) and _is_text_type(type_expected):
		return str(actual) == str(expected)
	_warn_once("compare:text:%s:%d:%d" % [field, type_actual, type_expected],
		"field '%s': a %s was compared with a %s as text" % [field, type_string(type_actual), type_string(type_expected)])
	return _safe_str(actual) == _safe_str(expected)


func _value_contains(actual: Variant, expected: Variant, field: String) -> bool:
	var type_actual := typeof(actual)
	if _is_text_type(type_actual):
		return str(actual).contains(_safe_str(expected))
	if type_actual == TYPE_ARRAY or _is_packed_array(actual):
		for item in actual:
			if _values_equal(item, expected, field):
				return true
		return false
	_warn_once("compare:contains:" + field, "field '%s': contains on a %s was evaluated as text" % [field, type_string(type_actual)])
	return _safe_str(actual).contains(_safe_str(expected))


## gt/lt refuse a non-numeric field value: float("abc") is 0.0, which used to make every string field
## compare as zero and answer "no match" (or a wrong match) without saying so.
func _compare_numbers(actual: Variant, expected: Variant, op: String, field: String) -> bool:
	var type_actual := typeof(actual)
	if not _is_number_type(type_actual):
		_warn_once("compare:gtlt:%s:%s" % [field, op],
			"field '%s': op '%s' needs a number but the node value is a %s; the node does not match" % [field, op, type_string(type_actual)])
		return false
	if type_actual == TYPE_INT and typeof(expected) == TYPE_INT:
		return (actual > expected) if op == "gt" else (actual < expected)
	var left := float(actual)
	var right := float(expected)
	if is_nan(left) or is_nan(right):
		_warn_once("compare:gtlt-nan:" + field, "field '%s': op '%s' compared NaN; the node does not match" % [field, op])
		return false
	return (left > right) if op == "gt" else (left < right)


## Regex runs on the editor main thread, so a long subject is cut to MAX_REGEX_SUBJECT_BYTES and the
## cut is reported: a silently shortened subject could hide a match.
func _regex_subject(text: String, field: String) -> String:
	if text.to_utf8_buffer().size() <= MAX_REGEX_SUBJECT_BYTES:
		return text
	var low := 0
	var high := mini(text.length(), MAX_REGEX_SUBJECT_BYTES)
	var prefix := ""
	# Find the longest prefix that fits; a character is up to four bytes, hence the halving.
	while low <= high:
		var middle := (low + high) >> 1
		var candidate := text.substr(0, middle)
		if candidate.to_utf8_buffer().size() <= MAX_REGEX_SUBJECT_BYTES:
			prefix = candidate
			low = middle + 1
		else:
			high = middle - 1
	_warn_once("regex:subject:" + field,
		"field '%s' is longer than %d bytes; only its first %d bytes were searched" % [field, MAX_REGEX_SUBJECT_BYTES, prefix.to_utf8_buffer().size()])
	return prefix


func _field_value(node: Node, field: String) -> Variant:
	if node == null or not is_instance_valid(node):
		return null
	match field:
		"name":
			return String(node.name)
		"path":
			return _path_of(node)
		"class", "type":
			return node.get_class()
		"child_count":
			return node.get_child_count()
		"has_children":
			return node.get_child_count() > 0
		_:
			if field.is_empty():
				return null
			if field in node:
				return node.get(field)
			return null


## True when the field name is one this file answers itself. Used by the "exists" op.
func _is_where_field(field: String) -> bool:
	return field == "name" or field == "path" or field == "class" or field == "type" or field == "child_count" or field == "has_children"


## "exists" asks whether the node can answer for the field at all (a synthetic field, a declared
## property, or something `in` recognises), which is a different question than "is_null".
func _field_present(node: Node, field: String) -> bool:
	if field.is_empty() or not is_instance_valid(node):
		return false
	if _is_where_field(field):
		return true
	if field in node:
		return true
	for info in node.get_property_list():
		if typeof(info) == TYPE_DICTIONARY and str(info.get("name", "")) == field:
			return true
	return false


func _path_of(node: Node) -> String:
	if node == null or not is_instance_valid(node):
		return ""
	if _root == null or not is_instance_valid(_root) or node == _root:
		return "."
	if _root.is_ancestor_of(node):
		return str(_root.get_path_to(node))
	# Not below the scope root (for example a Node held in a property value): report the absolute
	# path, which is resolvable, instead of an ambiguous chain of "..".
	return str(node.get_path())


func _project(node: Node) -> Dictionary:
	var row := {}
	if node == null or not is_instance_valid(node):
		_warn_once("project:freed", "a node was freed while the tree was scanned; its row says so")
		row["freed"] = true
		row["path"] = null
		return row
	for field in _select:
		if not is_instance_valid(node):
			row[field] = null
			row["freed"] = true
			continue
		row[field] = _jsonify(_field_value(node, field))
	if not row.has("path"):
		row["path"] = _path_of(node)
	if not row.has("has_children"):
		row["has_children"] = node.get_child_count() > 0
	return row


## Every editor/storage property of the node. The getter of a property can free the node (or another
## one), so each read is guarded, "the value is null" is distinguished from "the getter failed", and
## every value is capped in size.
func _dump_properties(node: Node) -> Dictionary:
	var props := {}
	if node == null or not is_instance_valid(node):
		return props
	for info in node.get_property_list():
		if not is_instance_valid(node):
			_warn_once("properties:freed", "the node was freed while its properties were read")
			break
		if typeof(info) != TYPE_DICTIONARY:
			continue
		var usage: int = int(info.get("usage", 0))
		# The parentheses are redundant for the parser (bitwise AND binds tighter than '==') but the
		# unparenthesized form is easy to misread and easy to break.
		if (usage & (PROPERTY_USAGE_EDITOR | PROPERTY_USAGE_STORAGE)) == 0:
			continue
		var pname := str(info.get("name", ""))
		if pname.is_empty() or pname.begins_with("_"):
			continue
		var value: Variant = node.get(pname)
		if not is_instance_valid(node):
			# The read killed the node: say so instead of reporting a value that cannot be trusted.
			props[pname] = { "error": "the property getter freed the node" }
			_warn_once("properties:getter:" + pname, "the getter of property '%s' freed the node" % pname)
			break
		var declared: int = int(info.get("type", TYPE_NIL))
		if value == null and declared != TYPE_NIL and declared != TYPE_OBJECT:
			# The property list declares a type, so a null here means the getter failed rather than
			# the value being null (only Object-typed properties can legitimately be null).
			props[pname] = { "error": "the getter returned null for a property declared as %s" % type_string(declared) }
			_warn_once("properties:null:" + pname, "the getter of property '%s' returned null for a %s property" % [pname, type_string(declared)])
			continue
		if typeof(value) == TYPE_FLOAT and (is_nan(float(value)) or is_inf(float(value))):
			props[pname] = { "error": "the value is a non-finite number, which has no JSON representation" }
			_warn_once("properties:nonfinite:" + pname, "property '%s' is NaN or Infinity" % pname)
			continue
		# A null that survives the checks above really is a null value: the name comes from
		# get_property_list(), so the property exists.
		props[pname] = _cap_property(pname, _jsonify(value, 0, pname))
	return props


## Caps one serialized property so a single huge value cannot dominate the reply.
func _cap_property(pname: String, encoded: Variant) -> Variant:
	var text := JSON.stringify(encoded)
	if text.length() <= MAX_PROPERTY_CHARS:
		return encoded
	_warn_once("properties:size:" + pname,
		"property '%s' serializes to %d characters, above the %d character cap; only a preview is returned" % [pname, text.length(), MAX_PROPERTY_CHARS])
	return { "truncated": true, "characters": text.length(), "preview": text.substr(0, 256) }


## Converts a Variant into JSON-safe data. Every Variant type of Godot 4.7 is handled; the default
## branch is the only fallback and it records a warning.
func _jsonify(value: Variant, depth: int = 0, label: String = "value") -> Variant:
	if depth >= MAX_JSON_DEPTH:
		_warn_once("json:depth", "a value nested deeper than %d levels was reported as a marker" % MAX_JSON_DEPTH)
		return "<nested deeper than %d levels>" % MAX_JSON_DEPTH
	var type_value := typeof(value)
	if _is_packed_array(value):
		return _jsonify_packed(value, type_value, depth)
	match type_value:
		TYPE_NIL:
			return null
		TYPE_BOOL, TYPE_INT:
			return value
		TYPE_FLOAT:
			return _jsonify_float(value, label)
		TYPE_STRING, TYPE_STRING_NAME, TYPE_NODE_PATH:
			return str(value)
		TYPE_VECTOR2:
			return _jsonify_vec2(value, label)
		TYPE_VECTOR2I:
			return { "x": value.x, "y": value.y }
		TYPE_VECTOR3:
			return _jsonify_vec3(value, label)
		TYPE_VECTOR3I:
			return { "x": value.x, "y": value.y, "z": value.z }
		TYPE_VECTOR4:
			return _jsonify_vec4(value, label)
		TYPE_VECTOR4I:
			return { "x": value.x, "y": value.y, "z": value.z, "w": value.w }
		TYPE_RECT2:
			return { "position": _jsonify_vec2(value.position, label), "size": _jsonify_vec2(value.size, label) }
		TYPE_RECT2I:
			return { "position": { "x": value.position.x, "y": value.position.y }, "size": { "x": value.size.x, "y": value.size.y } }
		TYPE_TRANSFORM2D:
			return { "x": _jsonify_vec2(value.x, label), "y": _jsonify_vec2(value.y, label), "origin": _jsonify_vec2(value.origin, label) }
		TYPE_TRANSFORM3D:
			return { "basis": _jsonify_basis(value.basis, label), "origin": _jsonify_vec3(value.origin, label) }
		TYPE_BASIS:
			return _jsonify_basis(value, label)
		TYPE_PLANE:
			return { "normal": _jsonify_vec3(value.normal, label), "d": _jsonify_float(value.d, label) }
		TYPE_QUATERNION:
			return { "x": _jsonify_float(value.x, label), "y": _jsonify_float(value.y, label), "z": _jsonify_float(value.z, label), "w": _jsonify_float(value.w, label) }
		TYPE_AABB:
			return { "position": _jsonify_vec3(value.position, label), "size": _jsonify_vec3(value.size, label) }
		TYPE_PROJECTION:
			return {
				"x": _jsonify_vec4(value.x, label),
				"y": _jsonify_vec4(value.y, label),
				"z": _jsonify_vec4(value.z, label),
				"w": _jsonify_vec4(value.w, label),
			}
		TYPE_COLOR:
			return { "r": _jsonify_float(value.r, label), "g": _jsonify_float(value.g, label), "b": _jsonify_float(value.b, label), "a": _jsonify_float(value.a, label) }
		TYPE_RID:
			return { "type": "RID", "id": value.get_id(), "valid": value.is_valid() }
		TYPE_OBJECT:
			return _jsonify_object(value)
		TYPE_CALLABLE:
			return _jsonify_callable(value)
		TYPE_SIGNAL:
			return _jsonify_signal(value)
		TYPE_DICTIONARY:
			return _jsonify_dictionary(value, depth)
		TYPE_ARRAY:
			return _jsonify_items(value, depth)
		_:
			_warn_once("json:type:" + str(type_value), "a value of type %s has no JSON mapping; it was reported as text" % type_string(type_value))
			return _safe_str(value)


## NaN and Infinity have no JSON representation: JSON.stringify() writes "nan"/"inf", which no strict
## parser accepts, so they are reported as null with a warning.
func _jsonify_float(number: float, label: String) -> Variant:
	if is_nan(number) or is_inf(number):
		_warn_once("json:nonfinite:" + label,
			"value '%s' is %s, which has no JSON representation; it was reported as null" % [label, "NaN" if is_nan(number) else "Infinity"])
		return null
	return number


func _jsonify_vec2(value: Vector2, label: String) -> Dictionary:
	return { "x": _jsonify_float(value.x, label), "y": _jsonify_float(value.y, label) }


func _jsonify_vec3(value: Vector3, label: String) -> Dictionary:
	return { "x": _jsonify_float(value.x, label), "y": _jsonify_float(value.y, label), "z": _jsonify_float(value.z, label) }


func _jsonify_vec4(value: Vector4, label: String) -> Dictionary:
	return {
		"x": _jsonify_float(value.x, label),
		"y": _jsonify_float(value.y, label),
		"z": _jsonify_float(value.z, label),
		"w": _jsonify_float(value.w, label),
	}


func _jsonify_basis(value: Basis, label: String) -> Dictionary:
	return { "x": _jsonify_vec3(value.x, label), "y": _jsonify_vec3(value.y, label), "z": _jsonify_vec3(value.z, label) }


## Every Packed*Array: the byte array becomes a length plus the base64 of its first bytes (never an
## exploded list of up to millions of numbers), the others become plain lists.
func _jsonify_packed(value: Variant, type_value: int, depth: int) -> Variant:
	if type_value == TYPE_PACKED_BYTE_ARRAY:
		var size: int = value.size()
		if size == 0:
			# Marshalls.raw_to_base64() logs 'Condition "ret.is_empty()" is true' for an empty array.
			# The base64 of nothing is the empty string, so the documented shape is built here and no
			# engine error is provoked on every empty byte array.
			return { "type": "PackedByteArray", "size": 0, "base64_prefix": "" }
		var prefix: PackedByteArray = value.slice(0, mini(size, MAX_BYTE_ARRAY_PREFIX))
		return {
			"type": "PackedByteArray",
			"size": size,
			"base64_prefix": Marshalls.raw_to_base64(prefix),
		}
	return _jsonify_items(value, depth)


func _jsonify_items(collection: Variant, depth: int) -> Variant:
	var count: int = collection.size()
	var limit := mini(count, MAX_JSON_ITEMS)
	var items: Array = []
	for index in limit:
		items.append(_jsonify(collection[index], depth + 1))
	if count > limit:
		_warn_once("json:items", "a collection with %d entries was truncated to %d entries" % [count, MAX_JSON_ITEMS])
		return { "truncated": true, "count": count, "items": items }
	return items


## Text-keyed dictionaries stay a plain JSON object (the shape callers expect). Any other key type
## would be collapsed by str(), so those become an entry list that keeps the key type instead.
func _jsonify_dictionary(value: Dictionary, depth: int) -> Variant:
	var text_keys := true
	for key in value:
		if not _is_text_type(typeof(key)):
			text_keys = false
			break
	if text_keys:
		var mapped := {}
		var seen := {}
		for key in value:
			var key_text := str(key)
			if seen.has(key_text):
				_warn_once("json:dict-key:" + key_text,
					"two dictionary keys collapse to the JSON name '%s'; the later value wins" % key_text)
			seen[key_text] = true
			mapped[key_text] = _jsonify(value[key], depth + 1)
		return mapped
	var entries: Array = []
	var count := value.size()
	var limit := mini(count, MAX_JSON_ITEMS)
	var index := 0
	for key in value:
		if index >= limit:
			break
		entries.append({ "key": _jsonify(key, depth + 1), "value": _jsonify(value[key], depth + 1) })
		index += 1
	if count > limit:
		_warn_once("json:items", "a collection with %d entries was truncated to %d entries" % [count, MAX_JSON_ITEMS])
		return { "type": "Dictionary", "truncated": true, "count": count, "entries": entries }
	return { "type": "Dictionary", "entries": entries }


## TYPE_OBJECT: a Resource keeps its path, a Node reports a resolvable path instead of the unusable
## "Node2D@<...>" form, and any other object reports null plus its class name.
func _jsonify_object(value: Variant) -> Variant:
	if value == null:
		return null
	if not is_instance_valid(value):
		_warn_once("json:freed-object", "a freed object was reported as null")
		return null
	if value is Resource:
		var resource: Resource = value
		var resource_path := resource.resource_path
		if not resource_path.is_empty():
			return resource_path
		# A Resource without a path has no stable identity, and str() would leak its instance id.
		return { "type": resource.get_class(), "path": "" }
	if value is Node:
		var node: Node = value
		return { "type": node.get_class(), "path": _path_of(node) }
	var object: Object = value
	return { "type": object.get_class(), "value": null }


func _jsonify_callable(value: Callable) -> Dictionary:
	var valid := value.is_valid()
	var method := ""
	var target: Variant = null
	if valid:
		method = str(value.get_method())
		var callable_target: Variant = value.get_object()
		if callable_target != null and is_instance_valid(callable_target):
			target = _jsonify_object(callable_target)
	return { "type": "Callable", "valid": valid, "method": method, "object": target }


func _jsonify_signal(value: Signal) -> Dictionary:
	var signal_object: Variant = value.get_object()
	var target: Variant = null
	if signal_object != null and is_instance_valid(signal_object):
		target = _jsonify_object(signal_object)
	return { "type": "Signal", "name": str(value.get_name()), "object": target, "null": value.is_null() }


func _is_number_type(type_value: int) -> bool:
	return type_value == TYPE_INT or type_value == TYPE_FLOAT


func _is_text_type(type_value: int) -> bool:
	return type_value == TYPE_STRING or type_value == TYPE_STRING_NAME or type_value == TYPE_NODE_PATH


## True for every Packed*Array: the packed types are a contiguous range of Variant::Type.
func _is_packed_array(value: Variant) -> bool:
	var type_value := typeof(value)
	return type_value >= TYPE_PACKED_BYTE_ARRAY and type_value <= TYPE_PACKED_VECTOR4_ARRAY


## str() that survives a freed object, whose to_string() would read dead memory.
func _safe_str(value: Variant) -> String:
	if typeof(value) == TYPE_OBJECT:
		if value == null:
			return "<null>"
		if not is_instance_valid(value):
			return "<freed object>"
	return str(value)


func _warn(message: String) -> void:
	if _warnings.size() >= MAX_WARNINGS:
		_suppressed_warnings += 1
		return
	_warnings.append(message)


## Records a warning once per distinct key, so a per-node condition cannot flood the reply.
func _warn_once(key: String, message: String) -> void:
	if _warned.has(key):
		return
	_warned[key] = true
	_warn(message)
