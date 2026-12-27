@tool
extends RefCounted

## Read-only accessor layer for every GDEditorBridge setting.
##
## An addon must not mutate the host project, so nothing here ever calls
## ProjectSettings.set_setting(). To override a default, add the key to the host
## project's project.godot. Every key, its type and its default are listed below;
## the same block is included in the discovery file so that an agent can learn
## the full configuration surface from a single read.
##
##   gd_editor_bridge/port                      int     17871
##   gd_editor_bridge/port_range_end            int     17880
##   gd_editor_bridge/bind_host                 String  127.0.0.1
##   gd_editor_bridge/allowed_hosts             String  127.0.0.1,localhost
##   gd_editor_bridge/bind_retry_seconds        float   10.0
##   gd_editor_bridge/max_clients               int     8
##   gd_editor_bridge/client_timeout_seconds    float   15.0
##   gd_editor_bridge/auth_token                String  ""   (empty = auth off)
##   gd_editor_bridge/auth_header               String  X-GDEditorBridge-Token
##   gd_editor_bridge/allow_origins             String  ""   (empty = reject all)
##   gd_editor_bridge/verbose_log               bool    false
##   gd_editor_bridge/log/ring_size             int     2000
##   gd_editor_bridge/build/enabled             bool    true
##   gd_editor_bridge/build/csproj              String  ""   (empty = auto-detect)
##   gd_editor_bridge/build/configuration       String  Debug
##   gd_editor_bridge/build/timeout_seconds     float   300.0
##   gd_editor_bridge/build/alc_timeout_seconds float   45.0
##   gd_editor_bridge/build/alc_probe           bool    true
##   gd_editor_bridge/editor_use/enabled        bool    true
##   gd_editor_bridge/kill_instance_on_disable  bool    true

const PREFIX := "gd_editor_bridge/"
const NAME := "GDEditorBridge"
const VERSION := "1.0.0"

const DEFAULT_PORT := 17871
const DEFAULT_PORT_RANGE_END := 17880
const DEFAULT_BIND_HOST := "127.0.0.1"
const DEFAULT_ALLOWED_HOSTS := "127.0.0.1,localhost"
const DEFAULT_AUTH_HEADER := "X-GDEditorBridge-Token"

const DISCOVERY_USER := "user://gd-editor-bridge.json"
const DISCOVERY_MIRROR := "res://.godot/gd-editor-bridge.json"
const BUILD_LOG := "res://.godot/gd-editor-bridge-build.log"
const ALC_USER := "user://gd-editor-bridge-alc.json"
const ALC_MIRROR := "res://.godot/gd-editor-bridge-alc.json"
const LEGACY_ALC := "user://epl-alc.json"
## Declared default location of the shipped C# probe. alc_probe.gd derives the real path from
## its own script location so a renamed addon folder keeps working; this constant is the
## documented fallback and what the unobservable-ALC hint text reports.
const PROBE_RES := "res://addons/GDEditorBridge/probe/GdEditorBridgeAlcProbe.cs"


static func raw(key: String, default_value: Variant) -> Variant:
	return ProjectSettings.get_setting(PREFIX + key, default_value)


## The whole surface as data, so the discovery file can describe itself.
static func describe() -> Dictionary:
	return {
		"prefix": PREFIX,
		"settings": {
			"port": {"type": "int", "default": DEFAULT_PORT},
			"port_range_end": {"type": "int", "default": DEFAULT_PORT_RANGE_END},
			"bind_host": {"type": "String", "default": DEFAULT_BIND_HOST},
			"allowed_hosts": {"type": "String", "default": DEFAULT_ALLOWED_HOSTS},
			"bind_retry_seconds": {"type": "float", "default": 10.0},
			"max_clients": {"type": "int", "default": 8},
			"client_timeout_seconds": {"type": "float", "default": 15.0},
			"auth_token": {"type": "String", "default": "", "note": "empty disables authentication"},
			"auth_header": {"type": "String", "default": DEFAULT_AUTH_HEADER},
			"allow_origins": {"type": "String", "default": "", "note": "empty rejects every cross-origin request"},
			"verbose_log": {"type": "bool", "default": false},
			"log/ring_size": {"type": "int", "default": 2000},
			"build/enabled": {"type": "bool", "default": true},
			"build/csproj": {"type": "String", "default": "", "note": "empty auto-detects the single *.csproj in res://"},
			"build/configuration": {"type": "String", "default": "Debug"},
			"build/timeout_seconds": {"type": "float", "default": 300.0},
			"build/alc_timeout_seconds": {"type": "float", "default": 45.0},
			"build/alc_probe": {"type": "bool", "default": true},
			"editor_use/enabled": {"type": "bool", "default": true},
			"kill_instance_on_disable": {"type": "bool", "default": true},
		},
	}


static func port() -> int:
	return maxi(int(raw("port", DEFAULT_PORT)), 0)


static func port_range_end() -> int:
	return maxi(int(raw("port_range_end", DEFAULT_PORT_RANGE_END)), port())


static func bind_host() -> String:
	var host := str(raw("bind_host", DEFAULT_BIND_HOST)).strip_edges()
	return host if not host.is_empty() else DEFAULT_BIND_HOST


static func allowed_hosts() -> PackedStringArray:
	var out := PackedStringArray()
	for part in str(raw("allowed_hosts", DEFAULT_ALLOWED_HOSTS)).split(","):
		var host := part.strip_edges().to_lower()
		if not host.is_empty():
			out.append(host)
	if out.is_empty():
		out.append(DEFAULT_BIND_HOST)
	return out


static func allow_origins() -> PackedStringArray:
	var out := PackedStringArray()
	for part in str(raw("allow_origins", "")).split(","):
		var origin := part.strip_edges().to_lower()
		if not origin.is_empty():
			out.append(origin)
	return out


static func bind_retry_seconds() -> float:
	return maxf(float(raw("bind_retry_seconds", 10.0)), 0.0)


static func max_clients() -> int:
	return clampi(int(raw("max_clients", 8)), 1, 64)


static func client_timeout_seconds() -> float:
	return maxf(float(raw("client_timeout_seconds", 15.0)), 1.0)


static func auth_token() -> String:
	return str(raw("auth_token", "")).strip_edges()


static func auth_header() -> String:
	var header := str(raw("auth_header", DEFAULT_AUTH_HEADER)).strip_edges()
	return header if not header.is_empty() else DEFAULT_AUTH_HEADER


static func verbose_log() -> bool:
	return bool(raw("verbose_log", false))


static func log_ring_size() -> int:
	return clampi(int(raw("log/ring_size", 2000)), 64, 100000)


static func build_enabled() -> bool:
	return bool(raw("build/enabled", true))


static func build_csproj_setting() -> String:
	return str(raw("build/csproj", "")).strip_edges()


static func build_configuration() -> String:
	var configuration := str(raw("build/configuration", "Debug")).strip_edges()
	return configuration if not configuration.is_empty() else "Debug"


static func build_timeout_seconds() -> float:
	return maxf(float(raw("build/timeout_seconds", 300.0)), 5.0)


static func alc_timeout_seconds() -> float:
	return maxf(float(raw("build/alc_timeout_seconds", 45.0)), 1.0)


static func alc_probe_enabled() -> bool:
	return bool(raw("build/alc_probe", true))


static func editor_use_enabled() -> bool:
	return bool(raw("editor_use/enabled", true))


static func kill_instance_on_disable() -> bool:
	return bool(raw("kill_instance_on_disable", true))


## Absolute path of the project directory, without a trailing separator.
static func project_dir() -> String:
	var dir := ProjectSettings.globalize_path("res://")
	return dir.replace("\\", "/").trim_suffix("/")


## Best-effort host project name, used as the `user://` namespace.
static func project_name() -> String:
	var name := str(ProjectSettings.get_setting("application/config/name", ""))
	return name if not name.is_empty() else "unnamed"
