@tool
extends EditorPlugin

## Binds 127.0.0.1 HTTP on editor startup and publishes a self-describing
## discovery file so that any agent, script or CI job can find and drive the
## live editor without configuration.

const CONFIG := preload("config.gd")

const ENDPOINTS := [
	"GET /", "GET /health",
	"GET|POST /v1/tree", "GET|POST /v1/tree/query", "GET /v1/node",
	"POST /v1/open-scene", "POST /v1/play", "POST /v1/play-instance", "POST /v1/stop",
	"GET /v1/screenshot/editor", "GET /v1/screenshot/running",
	"GET /v1/errors", "POST /v1/execute-script",
	"GET /v1/plugins", "POST /v1/reload-plugin", "POST /v1/reload-editor",
	"POST /v1/trigger-editorfs-scan", "POST /v1/foreground-editor",
	"GET|POST /v1/build-csharp",
	"GET /v1/editor-use/windows", "GET /v1/editor-use/zones",
	"GET|POST /v1/editor-use/show-window-layout", "POST /v1/editor-use/press-control",
	"GET|POST /v1/deps", "GET /v1/dependencies", "GET /v1/uid", "GET /v1/path",
]

var listen_port: int = -1
var listen_url: String = ""
var listen_started: String = ""
var listen_started_unix: int = -1
var listen_pid: int = -1
var listen_error: String = ""
var auth_token: String = ""

var _http
var _routes
var _actions
var _deps_menu
var _log
var _probe
var _status_button: Button
var _retry_at_msec: int = -1
var _status_key: String = ""


func _get_plugin_name() -> String:
	return CONFIG.NAME


func _enter_tree() -> void:
	_log = preload("bridge_log.gd").new(CONFIG.log_ring_size())
	_log.install()

	_actions = preload("actions.gd").new()
	_actions.setup(self, _log)

	_routes = preload("routes.gd").new()
	_routes.setup(self, _actions)

	_http = preload("http_server.gd").new()
	_http.setup(_routes)
	_http.auth_token = CONFIG.auth_token()
	_http.auth_header = CONFIG.auth_header()
	_http.allowed_hosts = CONFIG.allowed_hosts()
	_http.allowed_origins = CONFIG.allow_origins()
	_http.max_clients = CONFIG.max_clients()
	_http.client_timeout_sec = CONFIG.client_timeout_seconds()

	_probe = preload("alc_probe.gd").new()
	_probe.set_log(_log)
	_probe.mount(self)
	_actions.set_alc_probe(_probe)

	_deps_menu = preload("deps_menu.gd").new()
	add_context_menu_plugin(EditorContextMenuPlugin.CONTEXT_SLOT_FILESYSTEM, _deps_menu)

	_status_button = Button.new()
	_status_button.flat = true
	_status_button.text = "HTTP ..."
	_status_button.tooltip_text = "%s: starting" % CONFIG.NAME
	_status_button.pressed.connect(_on_status_pressed)
	add_control_to_container(CONTAINER_TOOLBAR, _status_button)

	_start_server()
	set_process(true)


func _exit_tree() -> void:
	set_process(false)
	if _http:
		_http.stop()
		_http = null
	_clear_discovery()
	if _probe:
		_probe.unmount()
		_probe = null
	if _deps_menu:
		remove_context_menu_plugin(_deps_menu)
		_deps_menu = null
	if _actions:
		_actions.stop_all()
		_actions = null
	_routes = null
	if _log:
		_log.uninstall()
		_log = null
	listen_port = -1
	listen_url = ""
	listen_started = ""
	listen_started_unix = -1
	listen_pid = -1
	listen_error = ""
	auth_token = ""
	_retry_at_msec = -1
	_status_key = ""
	if _status_button:
		remove_control_from_container(CONTAINER_TOOLBAR, _status_button)
		_status_button.queue_free()
		_status_button = null


func _process(_delta: float) -> void:
	if _http:
		_http.poll()
	if _actions:
		_actions.poll_instance()
		_actions.poll_csharp_build()
	if listen_port < 0 and _retry_at_msec >= 0 and Time.get_ticks_msec() >= _retry_at_msec:
		_start_server()
	_refresh_status()


func _start_server() -> void:
	auth_token = CONFIG.auth_token()
	var host := CONFIG.bind_host()
	var first := CONFIG.port()
	var last := CONFIG.port_range_end()
	var err := FAILED
	var port := first
	while port <= last:
		err = _http.listen(port, host)
		if err == OK:
			break
		port += 1
	if err != OK:
		listen_error = "cannot bind %s:%d-%d (%s)" % [host, first, last, error_string(err)]
		push_error("[%s] %s" % [CONFIG.NAME, listen_error])
		listen_port = -1
		listen_url = ""
		listen_started = ""
		listen_started_unix = -1
		listen_pid = -1
		_retry_at_msec = Time.get_ticks_msec() + int(CONFIG.bind_retry_seconds() * 1000.0)
		_refresh_status()
		return
	listen_error = ""
	listen_port = port
	listen_url = "http://%s:%d" % [host, port]
	listen_started_unix = int(Time.get_unix_time_from_system())
	listen_started = "%sZ" % Time.get_datetime_string_from_unix_time(listen_started_unix, false)
	listen_pid = OS.get_process_id()
	_retry_at_msec = -1
	_write_discovery()
	print("[%s] listening on %s started=%s pid=%d" % [
		CONFIG.NAME, listen_url, listen_started, listen_pid,
	])
	if not auth_token.is_empty():
		print("[%s] authentication is enabled (%s)" % [CONFIG.NAME, CONFIG.auth_header()])


func _discovery_payload() -> Dictionary:
	return {
		"name": CONFIG.NAME,
		"version": CONFIG.VERSION,
		"url": listen_url,
		"host": CONFIG.bind_host(),
		"port": listen_port,
		"pid": listen_pid,
		"started": listen_started,
		"started_unix": listen_started_unix,
		"project_dir": CONFIG.project_dir(),
		"project_name": CONFIG.project_name(),
		"godot_version": "%s" % Engine.get_version_info().get("string", ""),
		"transport": "http-json",
		"auth": {
			"required": not auth_token.is_empty(),
			"header": CONFIG.auth_header(),
			"token": auth_token,
			"exempt_paths": ["/", "/health"],
			"note": "send the token in this header on every request except the exempt paths",
		},
		"capabilities": {
			"csharp_build": _actions.has_csharp() if _actions else false,
			"alc_probe": _probe != null and _probe.is_mounted(),
			"editor_use": CONFIG.editor_use_enabled(),
		},
		"endpoints": ENDPOINTS,
		"config": CONFIG.describe(),
	}


func _write_discovery() -> void:
	var text := JSON.stringify(_discovery_payload(), "  ")
	for path in [CONFIG.DISCOVERY_USER, CONFIG.DISCOVERY_MIRROR]:
		var failure := _atomic_write(str(path), text)
		if not failure.is_empty():
			push_warning("[%s] discovery write failed: %s" % [CONFIG.NAME, failure])


## Writes to a sibling temp file and renames it, so a reader never observes a
## truncated document. Returns an empty string on success.
func _atomic_write(resource_path: String, text: String) -> String:
	var target := _globalize(resource_path)
	var directory := target.get_base_dir()
	if not directory.is_empty() and not DirAccess.dir_exists_absolute(directory):
		DirAccess.make_dir_recursive_absolute(directory)
	var temporary := target + ".tmp"
	var file := FileAccess.open(temporary, FileAccess.WRITE)
	if file == null:
		return "cannot open %s (%s)" % [temporary, error_string(FileAccess.get_open_error())]
	file.store_string(text)
	file.flush()
	file.close()
	var err := DirAccess.rename_absolute(temporary, target)
	if err != OK:
		return "cannot replace %s (%s)" % [target, error_string(err)]
	return ""


## Removes the discovery files only when they still belong to this process, so
## an instance that never bound a port cannot delete a live sibling's file.
func _clear_discovery() -> void:
	for path in [CONFIG.DISCOVERY_USER, CONFIG.DISCOVERY_MIRROR]:
		var target := _globalize(str(path))
		if not FileAccess.file_exists(target):
			continue
		var owner_pid := _discovery_pid(target)
		if owner_pid != -1 and owner_pid != OS.get_process_id():
			continue
		var err := DirAccess.remove_absolute(target)
		if err != OK:
			push_warning("[%s] could not remove %s (%s)" % [CONFIG.NAME, target, error_string(err)])


func _discovery_pid(global_path: String) -> int:
	var file := FileAccess.open(global_path, FileAccess.READ)
	if file == null:
		return -1
	var parsed: Variant = JSON.parse_string(file.get_as_text())
	file.close()
	if parsed is Dictionary:
		return int((parsed as Dictionary).get("pid", -1))
	return -1


func _globalize(resource_path: String) -> String:
	if resource_path.begins_with("res://") or resource_path.begins_with("user://"):
		return ProjectSettings.globalize_path(resource_path)
	return resource_path


func _refresh_status() -> void:
	if _status_button == null:
		return
	var key := "%d|%s|%s" % [listen_port, listen_url, listen_error]
	if key == _status_key:
		return
	_status_key = key
	if listen_port < 0:
		_status_button.text = "HTTP failed" if not listen_error.is_empty() else "HTTP off"
		_status_button.tooltip_text = "%s\n%s\nclick to retry" % [CONFIG.NAME, listen_error]
		return
	_status_button.text = "HTTP :%d" % listen_port
	var lines := PackedStringArray([
		"%s - %s" % [CONFIG.NAME, listen_url],
		"started %s  pid %d" % [listen_started, listen_pid],
	])
	if not auth_token.is_empty():
		lines.append("auth: %s header" % CONFIG.auth_header())
	lines.append("click to copy the base URL and token")
	_status_button.tooltip_text = "\n".join(lines)


func _on_status_pressed() -> void:
	if listen_port < 0:
		print("[%s] retrying bind" % CONFIG.NAME)
		_start_server()
		return
	var clipboard := listen_url
	if not auth_token.is_empty():
		clipboard = "%s\n%s: %s" % [listen_url, CONFIG.auth_header(), auth_token]
	DisplayServer.clipboard_set(clipboard)
	print("[%s] copied %s" % [CONFIG.NAME, listen_url])
