@tool
extends RefCounted

## GDEditorBridge route table and request dispatcher.
##
## Routes a parsed request either to tree_query.gd (editor tree queries) or to actions.gd, and owns
## four cross-cutting concerns:
##   * validation      - JSON body shape and a per-route allow-list of parameter keys (M26);
##   * status mapping  - action ok/http_status -> HTTP status, with 400 as the documented default
##                       for a failure and no way for a failure to answer 2xx (M27);
##   * routing errors  - 404 for an unknown path, 405 plus an `Allow` header for a known path that
##                       was called with an unsupported method;
##   * request logging - one line per request, with execute-script source and return value redacted
##                       unless gd_editor_bridge/verbose_log is true.
##
## Authentication, Host/Origin checks, client limits and the response header block are owned by
## http_server.gd. This file deliberately emits no Access-Control-* header: the bridge is not a
## browser-facing API.
##
## The two tables below are the single source of truth for the API surface and are meant to be read
## together. Keep them in sync: every path in ACCEPTED_KEYS must exist in ROUTES and vice versa.
##   ROUTES        path -> HTTP method -> handler id
##   ACCEPTED_KEYS path -> accepted parameter keys (query and JSON body share one allow-list)
##
## A response is {status, content_type, json} or {status, content_type, body_bytes}. It may carry an
## optional `headers` Dictionary (used for the 405 `Allow` header); the HTTP layer merges it into the
## response when it understands it, and may ignore it without breaking the body.

const CONFIG := preload("config.gd")

## Scopes accepted by GET /v1/tree (enforced by tree_query.gd) and by GET /v1/node (enforced here).
const VALID_SCOPES := ["edited_scene", "editor_ui"]

## Routes that stop existing when gd_editor_bridge/editor_use/enabled is false.
const EDITOR_USE_PREFIX := "/v1/editor-use/"

## Opt-in window summary (M19). The request must explicitly ask for it, and only these paths can
## actually make a new window appear in the editor tree. Any other path rejects the key with 400.
const WITH_WINDOWS_KEY := "with_windows"
const WINDOW_ROUTES := [
	"/v1/open-scene",
	"/v1/play",
	"/v1/play-instance",
	"/v1/reload-editor",
	"/v1/editor-use/show-window-layout",
	"/v1/editor-use/press-control",
]

## Accepted parameter keys, one entry per path in ROUTES. A key that is not listed for the path is
## rejected with 400 instead of being silently ignored, so a typo such as `maxlines` fails loudly
## (M26). Query keys and JSON body keys are validated against the same list; a body key wins over a
## query key of the same name, exactly as before.
const ACCEPTED_KEYS := {
	"/": [],
	"/health": [],

	# tree_query.gd configure(query): scope/from/depth/skip/take/order_by/select/where/of_type/name_contains
	"/v1/tree": ["scope", "from", "depth", "skip", "take", "order_by", "select", "where", "of_type", "name_contains"],
	"/v1/tree/query": ["scope", "from", "depth", "skip", "take", "order_by", "select", "where", "of_type", "name_contains"],
	# tree_query.resolve_node(scope, path) + project_node(...)
	"/v1/node": ["scope", "path", "from", "select", "properties"],

	# actions.open_scene(path)
	"/v1/open-scene": ["path", WITH_WINDOWS_KEY],
	# actions.play(target) - main or current only
	"/v1/play": ["target", WITH_WINDOWS_KEY],
	# actions.play_instance(scene) - must be an existing res:// PackedScene
	"/v1/play-instance": ["scene", WITH_WINDOWS_KEY],
	# actions.stop()
	"/v1/stop": [],

	# routes._screenshot(): format=png forces the PNG body, Accept: image/png does the same
	"/v1/screenshot/editor": ["format", "max_width", "png", "base64"],
	"/v1/screenshot/running": ["format", "max_width", "png", "base64"],

	# actions.errors(max_lines)
	"/v1/errors": ["max_lines", "filter"],
	# actions.execute_script(source)
	"/v1/execute-script": ["source"],
	# actions.plugins()
	"/v1/plugins": [],
	# actions.reload_plugin(merged) -> _parse_reload_targets(): plugin/plugins/all
	"/v1/reload-plugin": ["plugin", "plugins", "all"],
	# actions.reload_editor(merged): save
	"/v1/reload-editor": ["save", WITH_WINDOWS_KEY],
	# actions.trigger_editorfs_scan()
	"/v1/trigger-editorfs-scan": [],
	# actions.foreground_editor()
	"/v1/foreground-editor": [],
	# actions.start_csharp_build(merged): no_incremental
	"/v1/build-csharp": ["no_incremental"],

	# editor-use routes (404 while gd_editor_bridge/editor_use/enabled is false)
	# actions.editor_windows()
	"/v1/editor-use/windows": [],
	# actions.editor_zones()
	"/v1/editor-use/zones": [],
	# actions.show_window_layout(merged): zone/window_id/from/path/depth/take/walk/walk_type/layout_id
	"/v1/editor-use/show-window-layout": ["zone", "window_id", "from", "path", "depth", "take", "walk", "walk_type", "layout_id", WITH_WINDOWS_KEY],
	# actions.press_control(merged): window_id/ref/action/value/layout_id
	"/v1/editor-use/press-control": ["window_id", "ref", "action", "value", "layout_id", WITH_WINDOWS_KEY],

	# asset_deps.query(merged): path/uid/depth/take/print (+ refresh once the reverse index is cached)
	"/v1/deps": ["path", "uid", "depth", "take", "print", "refresh"],
	"/v1/dependencies": ["path", "uid", "depth", "take", "print", "refresh"],

	# actions.path_to_uid(path)
	"/v1/uid": ["path"],
	# actions.uid_to_path(uid)
	"/v1/path": ["uid"],
}

## Path -> method -> handler id resolved by _dispatch(). A known path with an unknown method
## answers 405 with an `Allow` header listing the methods registered here.
const ROUTES := {
	"/": { "GET": "health" },
	"/health": { "GET": "health" },
	"/v1/tree": { "GET": "tree", "POST": "tree" },
	"/v1/tree/query": { "GET": "tree", "POST": "tree" },
	"/v1/node": { "GET": "node" },
	"/v1/open-scene": { "POST": "open_scene" },
	"/v1/play": { "POST": "play" },
	"/v1/play-instance": { "POST": "play_instance" },
	"/v1/stop": { "POST": "stop" },
	"/v1/screenshot/editor": { "GET": "screenshot_editor" },
	"/v1/screenshot/running": { "GET": "screenshot_running" },
	"/v1/errors": { "GET": "errors" },
	"/v1/execute-script": { "POST": "execute_script" },
	"/v1/plugins": { "GET": "plugins" },
	"/v1/reload-plugin": { "POST": "reload_plugin" },
	"/v1/reload-editor": { "POST": "reload_editor" },
	"/v1/trigger-editorfs-scan": { "POST": "trigger_editorfs_scan" },
	"/v1/foreground-editor": { "POST": "foreground_editor" },
	"/v1/build-csharp": { "GET": "build_snapshot", "POST": "build_start" },
	"/v1/editor-use/windows": { "GET": "editor_windows" },
	"/v1/editor-use/zones": { "GET": "editor_zones" },
	"/v1/editor-use/show-window-layout": { "GET": "show_window_layout", "POST": "show_window_layout" },
	"/v1/editor-use/press-control": { "POST": "press_control" },
	"/v1/deps": { "GET": "deps", "POST": "deps" },
	"/v1/dependencies": { "GET": "deps" },
	"/v1/uid": { "GET": "path_to_uid" },
	"/v1/path": { "GET": "uid_to_path" },
}

var plugin: EditorPlugin
var actions
var _tree_query_script: Script


func setup(host: EditorPlugin, host_actions) -> void:
	plugin = host
	actions = host_actions
	_tree_query_script = preload("tree_query.gd")


func handle_request(request: Dictionary) -> Dictionary:
	var method := str(request.get("method", "GET")).strip_edges().to_upper()
	var path := str(request.get("path", "/"))
	var headers: Dictionary = request.get("headers", {})
	var query: Dictionary = request.get("query", {})
	var body: Dictionary = {}
	var response: Dictionary
	var parsed: Dictionary = _parse_body(str(request.get("body", "")))
	if not bool(parsed.get("ok", false)):
		response = _error(400, str(parsed.get("error", "Invalid JSON body")))
	else:
		body = parsed["body"]
		response = _dispatch_request(method, path, query, body, headers)
	var merged := _merge(query, body)
	_attach_windows(path, merged, response)
	_log_call(method, path, merged, response)
	return response


## Routing, in this order: unknown path -> 404, OPTIONS -> 204 + Allow, editor-use gate -> 404,
## unknown method -> 405 + Allow, unknown parameter key -> 400, then the handler.
func _dispatch_request(method: String, path: String, query: Dictionary, body: Dictionary, headers: Dictionary) -> Dictionary:
	if not ROUTES.has(path):
		return _error(404, "Unknown endpoint: %s %s" % [method, path])
	if method == "OPTIONS":
		return _options(path)
	if path.begins_with(EDITOR_USE_PREFIX) and not CONFIG.editor_use_enabled():
		return _error(404, "Unknown endpoint: %s %s (the editor-use feature is disabled: gd_editor_bridge/editor_use/enabled is false)" % [method, path])
	var route: Dictionary = ROUTES[path]
	if not route.has(method):
		# 405 instead of the old 404: the path is known, the method is not.
		return _error(405, "Method not allowed: %s %s" % [method, path], { "Allow": _allow_header(route) })
	var merged := _merge(query, body)
	var invalid := _validate_keys(path, merged)
	if not invalid.is_empty():
		return _error(400, invalid)
	return _dispatch(str(route[method]), merged, headers)


## 204 for a known path, plus a plain HTTP `Allow` header. No Access-Control-* header is emitted:
## CORS support was removed from the server, so a browser preflight is expected to fail and this
## branch must not pretend otherwise.
func _options(path: String) -> Dictionary:
	return {
		"status": 204,
		"content_type": "text/plain",
		"body_bytes": PackedByteArray(),
		"headers": { "Allow": _allow_header(ROUTES[path]) },
	}


func _dispatch(handler: String, args: Dictionary, headers: Dictionary) -> Dictionary:
	match handler:
		"health":
			return _ok(actions.health())
		"tree":
			return _tree(args)
		"node":
			return _node(args)
		"open_scene":
			return _from_action(actions.open_scene(str(args.get("path", ""))))
		"play":
			return _play(args)
		"play_instance":
			return _play_instance(args)
		"stop":
			return _from_action(actions.stop())
		"screenshot_editor":
			return _screenshot(actions.screenshot_editor(args), args, headers)
		"screenshot_running":
			return _screenshot(actions.screenshot_running(args), args, headers)
		"errors":
			return _from_action(actions.errors(int(args.get("max_lines", 200)), str(args.get("filter", "all"))))
		"execute_script":
			return _from_action(actions.execute_script(str(args.get("source", ""))))
		"plugins":
			return _from_action(actions.plugins())
		"reload_plugin":
			return _from_action(actions.reload_plugin(args))
		"reload_editor":
			return _from_action(actions.reload_editor(args))
		"trigger_editorfs_scan":
			return _from_action(actions.trigger_editorfs_scan())
		"foreground_editor":
			return _from_action(actions.foreground_editor())
		"build_start":
			return _from_action(actions.start_csharp_build(args))
		"build_snapshot":
			# M27: goes through _from_action() so a failed build can no longer answer 200.
			return _from_action(actions.csharp_build_snapshot())
		"editor_windows":
			return _from_action(actions.editor_windows())
		"editor_zones":
			return _from_action(actions.editor_zones())
		"show_window_layout":
			return _from_action(actions.show_window_layout(args))
		"press_control":
			return _from_action(actions.press_control(args))
		"deps":
			return _from_action(actions.dependency_graph(args))
		"path_to_uid":
			return _from_action(actions.path_to_uid(str(args.get("path", ""))))
		"uid_to_path":
			return _from_action(actions.uid_to_path(str(args.get("uid", ""))))
	return _error(500, "Unhandled route handler: %s" % handler)


## Rejects every parameter key that ACCEPTED_KEYS does not list for this path (M26), so a typo
## such as `maxlines` becomes a 400 that names the accepted keys instead of a silently ignored
## parameter.
func _validate_keys(path: String, args: Dictionary) -> String:
	var accepted: Array = ACCEPTED_KEYS.get(path, [])
	var unknown := PackedStringArray()
	for key in args:
		var name := str(key)
		if not accepted.has(name):
			unknown.append(name)
	if unknown.is_empty():
		return ""
	if unknown.size() == 1 and unknown[0] == WITH_WINDOWS_KEY:
		return "Unknown parameter: %s. with_windows is accepted only on: %s" % [
			WITH_WINDOWS_KEY,
			", ".join(PackedStringArray(WINDOW_ROUTES)),
		]
	var listed := "none" if accepted.is_empty() else ", ".join(PackedStringArray(accepted))
	return "Unknown parameter(s): %s. Accepted parameters for %s: %s" % [
		", ".join(unknown),
		path,
		listed,
	]


func _allow_header(route: Dictionary) -> String:
	var methods: Array = ["OPTIONS"]
	for method in route:
		methods.append(str(method))
	methods.sort()
	return ", ".join(PackedStringArray(methods))


func _play(args: Dictionary) -> Dictionary:
	# M26: the target used to be passed through unchecked and echoed back as "main".
	var target := str(args.get("target", "main")).strip_edges().to_lower()
	if target != "main" and target != "current":
		return _error(400, "target must be main or current")
	return _from_action(actions.play(target))


func _play_instance(args: Dictionary) -> Dictionary:
	# M26: validate the path here so an unvalidated string can never reach OS.create_instance.
	var scene := str(args.get("scene", "")).strip_edges()
	if scene.is_empty():
		# Preserve the old "no scene = the project main scene" fallback, but route it through the
		# same validation instead of letting actions.play_instance() resolve it unvalidated.
		scene = str(ProjectSettings.get_setting("application/run/main_scene", "")).strip_edges()
		if scene.is_empty():
			return _error(400, "scene is required and application/run/main_scene is empty")
	if not scene.begins_with("res://"):
		return _error(400, "scene must start with res://")
	if not _is_scene(scene):
		return _error(404, "Scene not found: %s" % scene)
	return _from_action(actions.play_instance(scene))


## True when `path` really holds a PackedScene, cached or not.
##
## Do NOT go back to `ResourceLoader.exists(path, "PackedScene")`. Measured on the 4.7.1 binary that
## runs here (headless probe, engine 4.7.1.stable.mono.official.a13da4feb):
##   exists("res://addons/GDEditorBridge/config.gd", "PackedScene") -> true    (it is a GDScript!)
##   exists("res://test/suites/suite_harness.gd", "PackedScene")    -> true    (also a GDScript)
##   load ("res://addons/GDEditorBridge/config.gd") -> GDScript, `is PackedScene` -> false
##   load ("res://.godot/gdbe-fixtures/routes/route_fixture.tscn") -> PackedScene
## The hint is a lie for anything already in the resource cache: ResourceLoader::exists() answers
## true as soon as ResourceCache::has() matches, before it ever consults the type hint
## (core/io/resource_loader.cpp, "If cached, it probably exists"). ResourceLoader.load() returns the
## cached instance (CACHE_MODE_REUSE), so inspecting its class is the only check that does not depend
## on what happens to be cached: it rejects the scripts above and still accepts a real .tscn.
func _is_scene(path: String) -> bool:
	if not ResourceLoader.exists(path):
		# No hint here on purpose: it is exact. False for a missing path and for a plain file such as
		# res://project.godot, so load() is never called on something that cannot be a resource.
		return false
	return ResourceLoader.load(path) is PackedScene


func _tree(query: Dictionary) -> Dictionary:
	var tree = _tree_query_script.new()
	var err: String = tree.configure(query)
	if not err.is_empty():
		return _error(400, err)
	return _from_action(tree.execute())


func _node(query: Dictionary) -> Dictionary:
	var tree = _tree_query_script.new()
	# M26: /v1/node used to hand an arbitrary scope straight to resolve_node(); it now enforces the
	# same accepted scope values as /v1/tree (which validates them inside tree_query.configure()).
	var scope := str(query.get("scope", "edited_scene"))
	if not VALID_SCOPES.has(scope):
		return _error(400, "scope must be edited_scene or editor_ui")
	var path := str(query.get("path", query.get("from", "")))
	var node: Variant = tree.resolve_node(scope, path)
	if node == null:
		return _error(404, "Node not found: %s" % path)
	var select_raw: Variant = query.get("select", "name,path,class,child_count")
	var select: Array = []
	if select_raw is Array:
		for item in select_raw:
			select.append(str(item))
	else:
		for item in str(select_raw).split(","):
			var field := item.strip_edges()
			if not field.is_empty():
				select.append(field)
	var include_properties := select.has("properties") or str(query.get("properties", "")) == "1"
	var fields: Array = []
	for field in select:
		if field != "properties":
			fields.append(field)
	if fields.is_empty():
		fields = ["name", "path", "class", "child_count"]
	var row: Dictionary = tree.project_node(node, fields, include_properties)
	row["ok"] = true
	row["scope"] = scope
	return _ok(row)


## `result` is deliberately untyped: actions.screenshot_editor()/screenshot_running() are declared
## `-> Variant`, so a typed Dictionary parameter could raise a runtime error instead of answering.
func _screenshot(result, query: Dictionary, headers: Dictionary) -> Dictionary:
	if not (result is Dictionary):
		return _error(400, "screenshot failed")
	var shot: Dictionary = result
	if not bool(shot.get("ok", false)):
		return _error(400, str(shot.get("error", "screenshot failed")))
	var accept := str(headers.get("accept", "")).to_lower()
	var format := str(query.get("format", "")).strip_edges().to_lower()
	var want_png := format == "png" or accept.contains("image/png")
	if want_png and shot.has("png_bytes"):
		return {
			"status": 200,
			"content_type": "image/png",
			"body_bytes": shot["png_bytes"],
		}
	shot.erase("png_bytes")
	return _ok(shot)


## Maps an action result to a response. Status rules (M27), documented on purpose:
##   * ok == true  -> 200.
##   * ok == false -> the action's `http_status` when it set one (404 not found, 409 busy/conflict),
##                    otherwise 400. actions._fail() deliberately does not set `http_status`, so 400
##                    ("bad client argument") is the explicit default here, not an accident of the
##                    pass-through. A value outside 4xx/5xx is clamped to 400 so a failed action can
##                    never answer 2xx/3xx.
func _from_action(result: Dictionary) -> Dictionary:
	if result.get("ok", false):
		return _ok(result)
	var status := int(result.get("http_status", 400))
	if status < 400 or status > 599:
		status = 400
	var payload := { "ok": false, "error": str(result.get("error", "request failed")) }
	for key in result:
		if key == "ok" or key == "error" or key == "http_status":
			continue
		payload[key] = result[key]
	return {
		"status": status,
		"content_type": "application/json; charset=utf-8",
		"json": payload,
	}


## Opt-in window summary (M19).
##
## The old code injected has_window/windows into *every* POST response, 404s included, and paid a
## full editor-tree walk for it. It is now added only when the request explicitly asks with
## `with_windows=1` in the query or body, only on WINDOW_ROUTES, and only to a successful response;
## every other path rejects the key with 400 through _validate_keys().
## The dead `path.begins_with("/v1/screenshot")` exclusion branch is gone: there is no POST
## screenshot route, and the opt-in check makes a method/path exclusion list unnecessary.
func _attach_windows(path: String, args: Dictionary, response: Dictionary) -> void:
	if not WINDOW_ROUTES.has(path) or not _wants_windows(args):
		return
	var status := int(response.get("status", 0))
	if status < 200 or status >= 300:
		return
	if not response.has("json") or not (response["json"] is Dictionary):
		return
	var payload: Dictionary = response["json"]
	var summary: Dictionary = actions.editor_windows()
	payload["has_window"] = summary.get("has_window", false)
	payload["windows"] = summary.get("windows", [])


func _wants_windows(args: Dictionary) -> bool:
	if not args.has(WITH_WINDOWS_KEY):
		return false
	var value: Variant = args[WITH_WINDOWS_KEY]
	if value is bool:
		return value
	if value is int or value is float:
		return int(value) != 0
	return str(value).strip_edges().to_lower() in ["1", "true", "yes", "on"]


## Parses the request body.
##
## Returns { "ok": true, "body": Dictionary } for an absent/empty body (which stays {}) or a JSON
## object, and { "ok": false, "error": "Invalid JSON body" } for a body that is present but is not a
## JSON object: malformed JSON, a JSON array, or a JSON scalar (M26). The old code folded all of
## those into {} and let the action run with default arguments.
func _parse_body(body: String) -> Dictionary:
	var trimmed := body.strip_edges()
	if trimmed.is_empty():
		return { "ok": true, "body": {} }
	var parsed: Variant = JSON.parse_string(trimmed)
	if parsed is Dictionary:
		return { "ok": true, "body": parsed }
	return { "ok": false, "error": "Invalid JSON body" }


func _merge(query: Dictionary, body: Dictionary) -> Dictionary:
	var merged := query.duplicate()
	for key in body:
		merged[key] = body[key]
	return merged


func _ok(payload: Dictionary) -> Dictionary:
	return {
		"status": 200,
		"content_type": "application/json; charset=utf-8",
		"json": payload,
	}


func _error(status: int, message: String, headers: Dictionary = {}) -> Dictionary:
	var response := {
		"status": status,
		"content_type": "application/json; charset=utf-8",
		"json": { "ok": false, "error": message },
	}
	if not headers.is_empty():
		response["headers"] = headers
	return response


## One line per request. The shape below is stable and parsed by external tooling:
##   [GDEditorBridge] METHOD /path args -> status extra
##
## print_rich() is not used any more: the line interpolates client-controlled text, and BBCode would
## let a request forge or break log lines ("[color=...]" and friends). Escaping every "[" as "[lb]"
## would work but keeps a footgun alive for the next edit, so the choice here is to drop print_rich
## entirely and print the plain line. The previous TOMATO colour tag on failures is therefore gone;
## failures are still recognisable by the `-> 4xx/5xx` status and the trailing error text.
func _log_call(method: String, path: String, args: Dictionary, response: Dictionary) -> void:
	var status: int = int(response.get("status", 0))
	print("[GDEditorBridge] %s %s%s -> %d%s" % [
		_one_line(method),
		_one_line(path),
		_format_args(args),
		status,
		_format_result(response),
	])


func _format_args(args: Dictionary) -> String:
	var keys := ["from", "path", "scope", "depth", "of_type", "target", "scene", "uid", "select", "take", "max_lines", "plugin", "save", "window_id", "zone", "ref", "action", "no_incremental"]
	var parts: PackedStringArray = []
	for key in keys:
		if not args.has(key):
			continue
		var value := _one_line(str(args[key]))
		if value.is_empty():
			continue
		if value.length() > 80:
			value = value.substr(0, 77) + "..."
		parts.append("%s=%s" % [key, value])
	if args.has("source"):
		# execute-script source is client-supplied code: never write it to the editor Output unless
		# verbose logging is enabled. Length + hash identifies the same request across lines.
		var source := str(args["source"])
		if CONFIG.verbose_log():
			var preview := _one_line(source).strip_edges()
			if preview.length() > 60:
				preview = preview.substr(0, 57) + "..."
			parts.append("source=%s" % preview)
		else:
			parts.append("source=<redacted %s>" % _fingerprint(source))
	if parts.is_empty():
		return ""
	return " " + " ".join(parts)


func _format_result(response: Dictionary) -> String:
	if response.has("json") and response["json"] is Dictionary:
		var payload: Dictionary = response["json"]
		if payload.has("error"):
			return " %s" % _one_line(str(payload["error"]))
		var bits: PackedStringArray = []
		if payload.has("matched"):
			bits.append("matched=%s" % str(payload["matched"]))
		if payload.has("returned"):
			bits.append("returned=%s" % str(payload["returned"]))
		if payload.has("kind"):
			bits.append(str(payload["kind"]))
		if payload.has("width") and payload.has("height"):
			bits.append("%sx%s" % [str(payload["width"]), str(payload["height"])])
		if payload.has("result"):
			# execute-script's return value comes from client-supplied code: redact it the same way
			# as the source above unless verbose logging is enabled.
			var result := str(payload["result"])
			if CONFIG.verbose_log():
				if result.length() > 40:
					result = result.substr(0, 37) + "..."
				bits.append("result=%s" % result)
			else:
				bits.append("result=<redacted %s>" % _fingerprint(result))
		if payload.has("reloaded"):
			bits.append("reloaded=%s" % str(payload["reloaded"]))
		if payload.has("deferred"):
			var deferred: Variant = payload["deferred"]
			if deferred is Array and not deferred.is_empty():
				bits.append("deferred=%s" % str(deferred))
			elif deferred is bool and deferred:
				bits.append("deferred")
		if payload.has("save"):
			bits.append("save=%s" % str(payload["save"]))
		if payload.has("started_unix"):
			bits.append("started_unix=%s" % str(payload["started_unix"]))
		if payload.has("pid"):
			bits.append("pid=%s" % str(payload["pid"]))
		if payload.has("zone") and not str(payload["zone"]).is_empty():
			bits.append("zone=%s" % str(payload["zone"]))
		if payload.has("zones") and payload["zones"] is Array:
			bits.append("zones=%d" % (payload["zones"] as Array).size())
		if payload.has("has_window") and payload["has_window"]:
			bits.append("has_window")
		if payload.has("status") and not str(payload["status"]).is_empty():
			bits.append("status=%s" % str(payload["status"]))
		if payload.has("errors") and payload["errors"] != null:
			bits.append("errors=%s" % str(payload["errors"]))
		if payload.has("alc") and payload["alc"] is Dictionary:
			var alc: Dictionary = payload["alc"]
			if alc.has("status"):
				bits.append("alc=%s" % str(alc["status"]))
		if payload.has("scanning") and payload["scanning"]:
			bits.append("scanning")
		if payload.has("referencing") and payload["referencing"] is Array:
			bits.append("referencing=%d" % (payload["referencing"] as Array).size())
		if payload.has("referenced_by") and payload["referenced_by"] is Array:
			bits.append("referenced_by=%d" % (payload["referenced_by"] as Array).size())
		if bits.is_empty():
			return ""
		return " " + _one_line(" ".join(bits))
	if response.has("body_bytes"):
		return " %dB" % (response["body_bytes"] as PackedByteArray).size()
	return ""


## Collapses a client-controlled value onto a single line so it cannot forge or break the
## one-line-per-request log format.
func _one_line(text: String) -> String:
	return text.replace("\r", " ").replace("\n", " ")


## Length + short hash of a value that must not reach the editor Output. String.hash() is a content
## hash (not a per-process seed), so equal inputs stay comparable across requests.
func _fingerprint(text: String) -> String:
	return "len=%d hash=%07x" % [text.length(), text.hash() & 0x7fffffff]
