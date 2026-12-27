@tool
extends RefCounted

## Background `dotnet build` job for this project's C# project, including the
## assembly-reload (ALC) handshake. Advanced by poll().
##
## Nothing about the host project is hardcoded: the .csproj is auto-detected (or
## configured), the assembly name is resolved the way the engine resolves it, and
## the output assembly is expected exactly where Godot.NET.Sdk writes it. See
## resolve_project() for the three rules and their citations.
##
## State machine:
##
##   idle -> building -> waiting_alc -> succeeded | build_failed | alc_failed
##                    |-> succeeded            (the build produced no new assembly)
##                    |-> cancelled            (cancel() during building/waiting_alc)
##
## `alc.status` reports what could be observed about the reload:
##   pending     a marker producer exists, waiting for a new marker
##   unknown     no producer exists, so the reload is not observable (not a failure)
##   unloaded    an unload was seen, no load of the replacement ALC yet
##   loaded      a load was seen that did not replace the ALC
##   reloaded    a new ALC reported a completed load (success)
##   failed      a hard reload failure was reported
##   unchanged   the build produced no new assembly, so nothing was reloaded
##
## Test seams (S6): `spawn`, `now` and `process_exit_code` are the only places
## this class launches a process, reads a clock or reads a process exit code, so
## a test can drive the whole machine with doubles.

const CONFIG := preload("config.gd")

# --- job phases -------------------------------------------------------------

const PHASE_IDLE := "idle"
const PHASE_BUILDING := "building"
const PHASE_WAITING_ALC := "waiting_alc"
const PHASE_SUCCEEDED := "succeeded"
const PHASE_BUILD_FAILED := "build_failed"
const PHASE_ALC_FAILED := "alc_failed"
## A cancelled run keeps everything that had been observed; it is never rewritten
## into a build failure (M11).
const PHASE_CANCELLED := "cancelled"

# --- ALC marker states ------------------------------------------------------

const ALC_PENDING := "pending"
const ALC_UNKNOWN := "unknown"
const ALC_UNLOADED := "unloaded"
const ALC_LOADED := "loaded"
const ALC_RELOADED := "reloaded"
const ALC_FAILED := "failed"
const ALC_UNCHANGED := "unchanged"

## Phases that mean "the assembly was (re)loaded"; the marker producer regenerates
## its ALC id on every load, so a load with a *new* id is the success condition.
const ALC_LOAD_PHASES := ["loaded", "deserialized"]
const ALC_UNLOAD_PHASES := ["unloading", "unloaded"]
const ALC_LOAD_FAILED_PHASE := "load-failed"

## Only injected when the editor really loaded the assembly into the ALC it was
## supposed to unload: that is the single case where restarting the editor is the
## fix, and therefore the only case that may suggest POST /v1/reload-editor.
const ALC_NOTE := "The assembly was loaded into the ALC that should have been unloaded, so the new build is not active. Call POST /v1/reload-editor. A save dialog may appear; decide keep vs discard or ask the user. Do not Accept/dismiss blindly."

## Reported (as a note and as alc.message, never as a failure) when nothing in
## this project produces an ALC marker, which is the normal case in a stock
## project because the engine itself writes none (B3). Args: probe path, marker path.
const ALC_UNOBSERVABLE := "the assembly reload is not observable in this project: no producer writes an ALC marker and the engine writes none itself, so the build result is reported without it (alc.status = unknown). To make it observable, keep the shipped probe (%s), make sure gd_editor_bridge/build/alc_probe is enabled (default true) and restart the editor once; the probe then writes %s and this job can wait for a new marker."

## The engine's own .NET messages. They are looked up in the injected bridge log
## ring; the editor never writes a log file (B4/M12), so a file is not an option.
const DOTNET_GIVE_UP := ".NET: Giving up on assembly reloading"
const DOTNET_LOAD_FAILED := ".NET: Failed to load project assembly"
const DOTNET_UNLOAD_FAILED := ".NET: Failed to unload assemblies"
const DOTNET_RECOVERED := ".NET: Assembly reloading succeeded after failures"
const DOTNET_MARKERS := [DOTNET_GIVE_UP, DOTNET_LOAD_FAILED, DOTNET_UNLOAD_FAILED, DOTNET_RECOVERED]

# --- assembly name rules (mirrored from the engine) -------------------------

## Mirrored from `Path::get_csharp_project_name()` in
## h:/repos/godot/modules/mono/utils/path_utils.cpp.
const RESERVED_ASSEMBLY_NAMES := ["GodotSharp", "GodotSharpEditor", "Godot.SourceGenerators"]
const INVALID_ASSEMBLY_CHARS := [":", "*", "?", "\"", "<", ">", "|", "/", "\\", ";", "'", "=", ","]
const CSPROJ_SUFFIX := "csproj"

# --- MSBuild summary markers (M13) ------------------------------------------

## MSBuild prints its summary in the UI language of the machine ("1 Error(s)",
## "1 Fehler"), so the marker table is data, not code: adding a locale
## must not touch the parser. Both tables are matched case-insensitively against
## a single line, and the digit run immediately before the noun is the count. The
## noun may be separated from the number by spaces or sit directly against it.
##
## A bare "error" is safe as a marker: the count is only accepted when digits
## precede the noun, so a diagnostic line such as "Game.cs(3,5): error CS0103"
## cannot be mistaken for a summary.
const SUMMARY_ERROR_MARKERS := [
	"error(s)", "errors", "error",
	"個錯誤", "个错误", "錯誤", "错误",
	"エラー", "오류",
	"fehler",
	"erreurs", "erreur",
	"errori", "errore",
	"erros", "erro",
	"error(es)", "errores",
	"ошибок", "ошибки", "ошибка",
	"fouten",
	"błędów", "błędy",
	"virheet", "virhe",
]

const SUMMARY_WARNING_MARKERS := [
	"warning(s)", "warnings", "warning",
	"個警告", "个警告", "警告",
	"경고",
	"warnung", "warnungen",
	"avertissements", "avertissement",
	"advertencias", "advertencia",
	"предупреждений", "предупреждения", "предупрежд",
	"avvisi", "avviso",
	"avisos", "aviso",
	"waarschuwingen", "waarschuwing",
	"ostrzeżeń", "ostrzeżenia",
	"varoitukset", "varoitus",
]

# --- log reading (M14) ------------------------------------------------------

## How many lines of the log tail a snapshot returns.
const TAIL_LINES := 40
## How many bytes of the log are read at most, ever. Every log read seeks to the
## last TAIL_BYTES and discards the partial first line, so a multi-GB MSBuild log
## or game log is never read on the editor main thread.
const TAIL_BYTES := 65536

# --- test seams (S6) --------------------------------------------------------

## Launches a process; default OS.create_process. Every launch goes through this.
var spawn: Callable = OS.create_process
## Reads the monotonic clock in microseconds; default Time.get_ticks_usec. Every
## clock read in this file goes through this (- no direct Time.get_ticks_usec()
## call site is left), so a test owns the 6-state machine's timing.
var now: Callable = Time.get_ticks_usec
## Additive seam beyond the frozen pair: reads a child's exit code, default
## OS.get_process_exit_code. Without it the artifact check in _poll_build() could
## not be exercised by a test, because a double pid always reports "not running".
var process_exit_code: Callable = Callable()

# --- state ------------------------------------------------------------------

var _phase: String = PHASE_IDLE
var _pid: int = -1
var _started_usec: int = 0
var _finished_usec: int = 0
var _alc_started_usec: int = 0
var _aborted: bool = false

# resolved C# project (cached for the duration of a run)
var _resolved: Dictionary = {}
var _csproj_res: String = ""
var _assembly: String = ""
var _configuration: String = ""
var _dll_res: String = ""
var _dll_absolute: String = ""
var _dll_mtime_before: int = 0

var _exit_code: Variant = null
var _errors: Variant = null
var _warnings: Variant = null
var _errors_source: String = ""
var _warnings_source: String = ""

# ALC marker tracking
var _probe = null
var _log = null
var _alc_status: String = ALC_PENDING
var _alc_message: String = ""
var _alc_marker_start: Dictionary = {}
var _alc_marker_baseline_alc: String = ""
var _alc_marker_baseline_phase: String = ""
var _alc_marker_baseline_unix_ms: int = 0
var _alc_marker_alc: String = ""
var _alc_marker_phase: String = ""
var _alc_marker_unix_ms: int = 0
var _alc_marker_source: String = ""
var _unloaded_alc: String = ""
var _loaded_alc: String = ""
var _saw_unload: bool = false
var _dotnet_gave_up: bool = false
var _dotnet_baseline_unix_ms: int = 0
var _suggest_reload_editor: bool = false
var _note: String = ""

# build log cache (keyed on path+mtime+size, so snapshot() never re-reads)
var _log_cache_token: String = ""
var _log_state_cache: Dictionary = {}


## Injects the bridge log ring (bridge_log.gd) so the job can look up the engine's
## own ".NET: ..." reload diagnostics. Optional: with no log the ALC marker alone
## decides the outcome.
func set_log(log) -> void:
	_log = log


## Injects the ALC marker reader (alc_probe.gd), which normalizes the shipped
## probe, the legacy marker file and the legacy log line into one shape. This job
## never re-implements any of those readers.
func set_alc_probe(probe) -> void:
	_probe = probe


## True when this project has exactly one C# project (or a configured one).
## actions.has_csharp() / capabilities() delegate to this.
func has_csharp() -> bool:
	return bool(resolve_project().get("ok", false))


## Absolute path of the resolved C# project, or "" when this project has none.
func project_path() -> String:
	var resolved := resolve_project()
	if not bool(resolved.get("ok", false)):
		return ""
	return ProjectSettings.globalize_path(str(resolved.get("csproj", "")))


# --- public API -------------------------------------------------------------

func is_running() -> bool:
	return _phase == PHASE_BUILDING or _phase == PHASE_WAITING_ALC


## Starts a build. `merged` may carry {"no_incremental": bool}.
func start(merged: Dictionary) -> Dictionary:
	if is_running():
		return {
			"ok": false,
			"http_status": 409,
			"status": "busy",
			"error": "A C# build is already running",
			"pid": _pid,
			"log_path": CONFIG.BUILD_LOG,
			"log_absolute": _log_path_absolute(),
		}
	var resolved := resolve_project()
	if not bool(resolved.get("ok", false)):
		return {
			"ok": false,
			"http_status": 400,
			"error": str(resolved.get("error", "C# project not found")),
		}
	_reset_job()
	# Cache the resolution for this run: the build must be evaluated against the
	# project it was started with, even if the filesystem changes under it.
	_resolved = resolved
	_csproj_res = str(resolved.get("csproj", ""))
	_assembly = str(resolved.get("assembly", ""))
	_configuration = str(resolved.get("configuration", ""))
	_dll_res = str(resolved.get("dll", ""))
	_dll_absolute = ProjectSettings.globalize_path(_dll_res)
	_dll_mtime_before = _dll_mtime()
	# Baseline for the ALC handshake: the marker that is current *before* the
	# build. The editor may already have reloaded the assembly before the first
	# poll observes the exit code, and _begin_alc_wait() must not mistake that
	# reload for a stale marker (B3).
	_alc_marker_start = _read_alc_marker()
	_started_usec = _now_usec()
	_phase = PHASE_BUILDING
	var args := PackedStringArray()
	args.append("build")
	if _coerce_bool(merged.get("no_incremental", false), false):
		args.append("--no-incremental")
	args.append(ProjectSettings.globalize_path(_csproj_res))
	args.append("/flp:v=m;logfile=%s" % _log_path_absolute().replace("\\", "/"))
	_pid = int(spawn.call("dotnet", args))
	if _pid == -1:
		_finish_build_failed(-1, "could not start 'dotnet': the .NET SDK is not installed or 'dotnet' is not on PATH, and this job invokes the bare name (OS.create_process, so the lookup is PATH-only). Install the .NET SDK or add its directory to PATH, then retry.")
		return snapshot()
	print("[GDEditorBridge] csharp build start pid=%d csproj=%s dll=%s log=%s" % [
		_pid,
		_csproj_res,
		_dll_res,
		CONFIG.BUILD_LOG,
	])
	return {
		"ok": true,
		"status": "running",
		"pid": _pid,
		"csproj": _csproj_res,
		"assembly": _assembly,
		"dll_path": _dll_res,
		"log_path": CONFIG.BUILD_LOG,
		"log_absolute": _log_path_absolute(),
	}


func poll() -> void:
	if _phase == PHASE_BUILDING:
		_poll_build()
	elif _phase == PHASE_WAITING_ALC:
		_poll_alc()


## Stops the job without rewriting its result (M11). A terminal outcome is never
## touched; a running job becomes `cancelled` with `aborted = true` and keeps the
## exit code, the error/warning counts and the ALC payload it had observed.
func cancel() -> void:
	var pid := _pid
	if pid != -1 and OS.is_process_running(pid):
		# OS.kill() terminates the child and reaps it (see _reap()).
		OS.kill(pid)
		if _exit_code == null:
			# Terminated before it reported a code; no real result is overwritten.
			_exit_code = -1
	_pid = -1
	if not is_running():
		return
	_aborted = true
	if _phase == PHASE_BUILDING:
		if _exit_code == null:
			_note = "cancelled: the dotnet build was terminated before it reported an exit code, so the build result is unknown"
		else:
			_note = "cancelled after dotnet exited with code %s; the build result was not evaluated" % str(_exit_code)
	else:
		_note = "cancelled during the ALC wait; the build itself finished with exit code %s" % str(_exit_code)
	_finish(PHASE_CANCELLED)


func snapshot() -> Dictionary:
	var status := _public_status()
	var resolved := resolve_project()
	var log_state := _log_state(_log_path_absolute())
	var dll_res := str(resolved.get("dll", ""))
	var payload := {
		# A cancelled run is not a failure: ok stays true and `aborted` tells the
		# caller what happened. Only build_failed / alc_failed are failures.
		"ok": status in ["idle", "running", "succeeded", "cancelled"],
		"status": status,
		"aborted": _aborted,
		"exit_code": _exit_code,
		"elapsed_ms": _elapsed_ms(),
		"errors": _errors,
		"warnings": _warnings,
		"errors_source": _errors_source,
		"warnings_source": _warnings_source,
		"csproj": str(resolved.get("csproj", "")),
		"assembly": str(resolved.get("assembly", "")),
		"configuration": str(resolved.get("configuration", CONFIG.build_configuration())),
		# The path the engine will load from, so a missing or renamed artifact is
		# diagnosable instead of being reported as a success (B2).
		"dll_path": dll_res,
		"dll_absolute": "" if dll_res.is_empty() else ProjectSettings.globalize_path(dll_res),
		"log_path": CONFIG.BUILD_LOG,
		"log_absolute": _log_path_absolute(),
		"tail": log_state.get("tail", []),
		"alc": _alc_payload(),
	}
	if _pid != -1:
		payload["pid"] = _pid
	if not _note.is_empty():
		payload["note"] = _note
	return payload


func _public_status() -> String:
	if _phase == PHASE_BUILDING or _phase == PHASE_WAITING_ALC:
		return "running"
	return _phase


func _alc_payload() -> Dictionary:
	var payload := {
		"status": _alc_status,
		"suggest_reload_editor": _suggest_reload_editor,
	}
	if not _alc_message.is_empty():
		payload["message"] = _alc_message
	if not _alc_marker_source.is_empty():
		payload["source"] = _alc_marker_source
	if not _alc_marker_phase.is_empty():
		payload["phase"] = _alc_marker_phase
	if not _unloaded_alc.is_empty():
		payload["unloaded_alc"] = _unloaded_alc
	if not _loaded_alc.is_empty():
		payload["loaded_alc"] = _loaded_alc
	return payload


func _elapsed_ms() -> int:
	# "Nothing has run yet" is decided by the phase as well as by the timestamps,
	# so a test clock that legitimately starts at 0 still measures properly.
	if _phase == PHASE_IDLE and _started_usec <= 0 and _finished_usec <= 0:
		return 0
	var end_usec := _finished_usec if _finished_usec > 0 else _now_usec()
	return int((end_usec - _started_usec) / 1000.0)


# --- build phase ------------------------------------------------------------

func _poll_build() -> void:
	if (_now_usec() - _started_usec) / 1000000.0 > CONFIG.build_timeout_seconds():
		if _pid != -1 and OS.is_process_running(_pid):
			# OS.kill() also reaps the handle and the engine's process_map entry.
			OS.kill(_pid)
			_pid = -1
		_finish_build_failed(-1, "the dotnet build timed out after %ss" % int(CONFIG.build_timeout_seconds()))
		return
	if _pid != -1 and OS.is_process_running(_pid):
		return
	var code := -1
	if _pid != -1:
		code = _exit_code_of(_pid)
		_reap(_pid)
		_pid = -1
	_exit_code = code
	var parsed := _parse_build_log(_log_path_absolute())
	_errors = parsed.get("errors", 0)
	_warnings = parsed.get("warnings", 0)
	_errors_source = str(parsed.get("errors_source", ""))
	_warnings_source = str(parsed.get("warnings_source", ""))
	if code != 0:
		_finish_build_failed(code, "")
		return
	# B2: exit code 0 is not proof that an assembly was produced. Verify the file
	# the engine actually loads, and use the mtime only as a freshness hint.
	if not FileAccess.file_exists(_dll_absolute):
		_finish_build_failed(code, "dotnet build exited with code 0 but no assembly was produced at %s. Check gd_editor_bridge/build/configuration (currently %s) against the configuration that is really built, and the resolved assembly name (%s); build once from the Godot editor to see the real error." % [
			_dll_absolute,
			_configuration,
			_assembly,
		])
		return
	if _dll_mtime() == _dll_mtime_before:
		_alc_status = ALC_UNCHANGED
		_suggest_reload_editor = false
		_note = "the build produced no new %s: the assembly was already up to date, so there is nothing to reload" % _dll_absolute.get_file()
		_finish(PHASE_SUCCEEDED)
		return
	_begin_alc_wait()


# --- ALC phase --------------------------------------------------------------

func _begin_alc_wait() -> void:
	_saw_unload = false
	_unloaded_alc = ""
	_loaded_alc = ""
	_dotnet_gave_up = false
	var marker := _read_alc_marker()
	if not bool(marker.get("available", false)):
		# B3: nothing in this project produces a marker, so the reload cannot be
		# observed. Do not wait, do not time out, do not fail: report the build
		# result with alc.status = unknown. Waiting would burn the ALC timeout and
		# turn a perfectly good build into a false negative.
		_alc_status = ALC_UNKNOWN
		_suggest_reload_editor = false
		# Report where the probe really is (the reader derives it from its own script location),
		# so the hint stays correct in a fork that renamed the addon folder.
		var probe_path := CONFIG.PROBE_RES
		if _probe != null and _probe.has_method("probe_path"):
			probe_path = str(_probe.call("probe_path"))
		_alc_message = ALC_UNOBSERVABLE % [probe_path, CONFIG.ALC_USER]
		_note = _alc_message
		_finish(PHASE_SUCCEEDED)
		return
	_dotnet_baseline_unix_ms = _newest_dotnet_event_unix_ms()
	# The baseline is the marker from start(), not the marker read now: the editor
	# reloads the assembly as soon as the DLL changes, which can happen before this
	# first post-build poll.
	var start_available := bool(_alc_marker_start.get("available", false))
	_alc_marker_baseline_alc = str(_alc_marker_start.get("alc", "")).strip_edges() if start_available else ""
	_alc_marker_baseline_phase = str(_alc_marker_start.get("phase", "")).strip_edges() if start_available else ""
	_alc_marker_baseline_unix_ms = int(_alc_marker_start.get("unix_ms", 0)) if start_available else 0
	_alc_marker_alc = _alc_marker_baseline_alc
	_alc_marker_phase = _alc_marker_baseline_phase
	_alc_marker_unix_ms = _alc_marker_baseline_unix_ms
	if start_available and _apply_alc_marker(marker) and _alc_reload_completed():
		# The reload had already completed while the build was finishing.
		_alc_status = ALC_RELOADED
		_suggest_reload_editor = false
		_note = ""
		_finish(PHASE_SUCCEEDED)
		return
	# Otherwise this marker is the baseline to beat.
	_alc_marker_alc = str(marker.get("alc", "")).strip_edges()
	_alc_marker_phase = str(marker.get("phase", "")).strip_edges()
	_alc_marker_unix_ms = int(marker.get("unix_ms", 0))
	_alc_marker_source = str(marker.get("source", ""))
	_alc_marker_baseline_alc = _alc_marker_alc
	_alc_marker_baseline_phase = _alc_marker_phase
	_alc_marker_baseline_unix_ms = _alc_marker_unix_ms
	_alc_started_usec = _now_usec()
	_alc_status = ALC_PENDING
	_phase = PHASE_WAITING_ALC


func _poll_alc() -> void:
	var applied := _apply_alc_marker(_read_alc_marker())
	# 1. The genuine "reloaded into the same ALC" failure: an unload was announced
	#    for ALC X and X came back loaded. This is the one call site that passes
	#    suggest_reload_editor = true: the editor really loaded the assembly into
	#    the ALC it should have unloaded, so only a restart changes the outcome,
	#    and therefore this is the only outcome that may suggest
	#    POST /v1/reload-editor (ALC_NOTE).
	if applied and _alc_loaded_same_alc():
		_finish_alc_failed("the assembly was loaded into the ALC (%s) that should have been unloaded, so the new build is not active." % _alc_marker_alc, true)
		return
	# 2. Success: an ALC the job had never seen reported a completed load.
	if applied and _alc_reload_completed():
		_alc_status = ALC_RELOADED
		_suggest_reload_editor = false
		_note = ""
		_finish(PHASE_SUCCEEDED)
		return
	# 3. Hard failures, from the marker or from the engine's own .NET message.
	var dotnet := _newest_dotnet_event()
	if _dotnet_gave_up:
		_finish_alc_failed(_alc_message if not _alc_message.is_empty() else "the .NET runtime gave up on reloading the assembly")
		return
	if not dotnet.is_empty():
		var text := str(dotnet.get("text", ""))
		if text.contains(DOTNET_GIVE_UP) or text.contains(DOTNET_LOAD_FAILED):
			_finish_alc_failed(text)
			return
		# Diagnostics only: the runtime retried, or recovered,
		# so the marker still decides the outcome.
		if _alc_message.is_empty() and text.contains(DOTNET_UNLOAD_FAILED):
			_alc_message = text
		elif text.contains(DOTNET_RECOVERED) and _alc_message.is_empty():
			_alc_message = text
	if (_now_usec() - _alc_started_usec) / 1000000.0 > CONFIG.alc_timeout_seconds():
		var message := "no assembly reload was observed within %ss" % int(CONFIG.alc_timeout_seconds())
		if _saw_unload:
			message += " (ALC %s was unloaded, but no new ALC was loaded)" % _unloaded_alc
		else:
			message += " (no unload/load cycle was observed)"
		_finish_alc_failed(message)


## The genuine "same ALC" failure: an unload of X followed by a load of X.
func _alc_loaded_same_alc() -> bool:
	if not _saw_unload or _unloaded_alc.is_empty():
		return false
	if not ALC_LOAD_PHASES.has(_alc_marker_phase):
		return false
	return _alc_marker_alc == _unloaded_alc


## Success: an ALC the job had not seen before reported a completed load. This is
## the only condition a stale marker cannot fake, and it works the same way for
## the shipped probe and for the legacy producer.
func _alc_reload_completed() -> bool:
	if _alc_marker_alc.is_empty():
		return false
	if _alc_marker_alc == _alc_marker_baseline_alc:
		return false
	return ALC_LOAD_PHASES.has(_alc_marker_phase)


## A marker is new when *either* its ALC or its phase differs from the last one
## this job saw, or when its millisecond timestamp moved forward. The old code
## compared whole seconds, so two events inside one second - the normal case for a
## hot reload (unload, then deserialized) - were both discarded.
func _is_new_alc_marker(alc: String, phase: String, unix_ms: int) -> bool:
	if unix_ms > 0 and unix_ms > _alc_marker_unix_ms:
		return true
	if alc != _alc_marker_alc:
		return true
	return phase != _alc_marker_phase


## Applies a marker the job has not processed yet; true when something new was
## seen, so the caller never reacts to the same event twice.
func _apply_alc_marker(marker: Dictionary) -> bool:
	if not bool(marker.get("available", false)):
		return false
	var alc := str(marker.get("alc", "")).strip_edges()
	var phase := str(marker.get("phase", "")).strip_edges()
	if alc.is_empty() or phase.is_empty():
		return false
	var unix_ms := int(marker.get("unix_ms", 0))
	if not _is_new_alc_marker(alc, phase, unix_ms):
		return false
	_alc_marker_alc = alc
	_alc_marker_phase = phase
	_alc_marker_unix_ms = unix_ms
	_alc_marker_source = str(marker.get("source", ""))
	if ALC_UNLOAD_PHASES.has(phase):
		_saw_unload = true
		_unloaded_alc = alc
		_loaded_alc = ""
		_alc_status = ALC_UNLOADED
	elif ALC_LOAD_PHASES.has(phase):
		_loaded_alc = alc
		_alc_status = ALC_LOADED
	elif phase == ALC_LOAD_FAILED_PHASE:
		_alc_status = ALC_FAILED
		_alc_message = "the ALC marker reports a failed assembly load (alc=%s)" % alc
		_dotnet_gave_up = true
	return true


## The newest marker across every source, normalized, or {} when the project has
## no producer at all. alc_probe.gd owns the producers (shipped probe, legacy
## marker file, legacy log line); this job must not re-implement them.
func _read_alc_marker() -> Dictionary:
	if _probe == null:
		return {}
	var status: Variant = _probe.status()
	if status is Dictionary:
		return status
	return {}


## Newest .NET reload diagnostic in the injected bridge log ring, ignoring
## anything that predates this build. Empty without a log or without news.
func _newest_dotnet_event() -> Dictionary:
	if _log == null:
		return {}
	var newest := {}
	for marker in DOTNET_MARKERS:
		var entry: Dictionary = _log.find_last(marker)
		if entry.is_empty():
			continue
		var unix_ms := int(entry.get("unix_ms", 0))
		if unix_ms <= _dotnet_baseline_unix_ms:
			continue
		if newest.is_empty() or unix_ms > int(newest.get("unix_ms", 0)):
			newest = entry
	return newest


func _newest_dotnet_event_unix_ms() -> int:
	if _log == null:
		return 0
	var newest := 0
	for marker in DOTNET_MARKERS:
		var entry: Dictionary = _log.find_last(marker)
		if entry.is_empty():
			continue
		newest = maxi(newest, int(entry.get("unix_ms", 0)))
	return newest


# --- terminal transitions ---------------------------------------------------

func _finish_build_failed(code: int, message: String) -> void:
	_exit_code = code
	_alc_status = ALC_PENDING
	_suggest_reload_editor = false
	_note = message
	_finish(PHASE_BUILD_FAILED)


## `suggest_reload_editor` (and with it ALC_NOTE) is only set for the genuine
## same-ALC case: suggesting an editor restart for an unobservable reload was the
## false negative B3 is about.
func _finish_alc_failed(message: String, suggest_reload_editor: bool = false) -> void:
	_alc_status = ALC_FAILED
	_alc_message = message
	_suggest_reload_editor = suggest_reload_editor
	_note = ALC_NOTE if suggest_reload_editor else message
	_finish(PHASE_ALC_FAILED)


func _finish(phase: String) -> void:
	_phase = phase
	_finished_usec = _now_usec()
	if _pid != -1 and not OS.is_process_running(_pid):
		_pid = -1
	print("[GDEditorBridge] csharp build %s exit=%s errors=%s warnings=%s alc=%s" % [
		phase,
		str(_exit_code),
		str(_errors),
		str(_warnings),
		_alc_status,
	])


func _reset_job() -> void:
	_phase = PHASE_IDLE
	_pid = -1
	_started_usec = 0
	_finished_usec = 0
	_alc_started_usec = 0
	_aborted = false
	_resolved = {}
	_csproj_res = ""
	_assembly = ""
	_configuration = ""
	_dll_res = ""
	_dll_absolute = ""
	_dll_mtime_before = 0
	_exit_code = null
	_errors = null
	_warnings = null
	_errors_source = ""
	_warnings_source = ""
	_alc_status = ALC_PENDING
	_alc_message = ""
	_alc_marker_start = {}
	_alc_marker_baseline_alc = ""
	_alc_marker_baseline_phase = ""
	_alc_marker_baseline_unix_ms = 0
	_alc_marker_alc = ""
	_alc_marker_phase = ""
	_alc_marker_unix_ms = 0
	_alc_marker_source = ""
	_unloaded_alc = ""
	_loaded_alc = ""
	_saw_unload = false
	_dotnet_gave_up = false
	_dotnet_baseline_unix_ms = 0
	_suggest_reload_editor = false
	_note = ""
	# The log file is rewritten by the next build, so drop the cached read too.
	_log_cache_token = ""
	_log_state_cache = {}


# --- project resolution (B2) ------------------------------------------------

## Resolves the C# project of THIS project, with no configuration required.
##
##   csproj        gd_editor_bridge/build/csproj when set (it must exist),
##                 otherwise the single *.csproj at the ROOT of res:// (the scan
##                 is never recursive: the csproj of a Godot project sits next to
##                 project.godot, like GodotTools assumes)
##   assembly      <AssemblyName> in the csproj, else dotnet/project/assembly_name,
##                 else the sanitized application/config/name
##   dll           <project data dir>/mono/temp/bin/<Configuration>/<assembly>.dll
##
## Errors are data. The result is cached only while a run is in flight, so an idle
## caller (has_csharp()) always sees the project as it is now.
func resolve_project() -> Dictionary:
	if is_running() and not _resolved.is_empty():
		return _resolved
	_resolved = _resolve_project()
	return _resolved


func _resolve_project() -> Dictionary:
	var configuration := CONFIG.build_configuration()
	var csproj := CONFIG.build_csproj_setting()
	if not csproj.is_empty():
		if not FileAccess.file_exists(csproj):
			return _resolution_error(configuration, "gd_editor_bridge/build/csproj points at a file that does not exist: %s" % csproj)
	else:
		var found := _find_csproj_at_root()
		if found.is_empty():
			return _resolution_error(configuration, "this project has no C# project (*.csproj)")
		if found.size() > 1:
			return _resolution_error(configuration, "several C# projects found; set gd_editor_bridge/build/csproj")
		csproj = found[0]
	var assembly := _csproj_assembly_name(csproj)
	if assembly.is_empty():
		assembly = str(ProjectSettings.get_setting("dotnet/project/assembly_name", "")).strip_edges()
	if assembly.is_empty():
		assembly = _sanitize_assembly_name(str(ProjectSettings.get_setting("application/config/name", "")))
	# Godot.NET.Sdk forces the output of a Godot project to
	# <project dir>/.godot/mono/temp/bin/<Configuration>/<AssemblyName>.dll
	# (modules/mono/editor/Godot.NET.Sdk/Godot.NET.Sdk/Sdk/Sdk.props:20-21), and
	# the engine looks for it in that directory:
	#   modules/mono/godotsharp_dirs.cpp:151  res_temp_assemblies_dir =
	#       <project data path>/mono/temp/bin/<expected build config>
	#   modules/mono/csharp_script.cpp:611-614  assembly_path =
	#       res_temp_assemblies_dir + <assembly name> + ".dll"
	# (in an editor build the expected configuration is always "Debug", which is
	# why gd_editor_bridge/build/configuration should stay "Debug" unless the
	# project is also built with another configuration.)
	var dll := _project_data_dir().path_join("mono").path_join("temp").path_join("bin").path_join(configuration).path_join(assembly + ".dll")
	return {
		"ok": true,
		"csproj": csproj,
		"assembly": assembly,
		"dll": dll,
		"configuration": configuration,
		"error": "",
	}


func _resolution_error(configuration: String, message: String) -> Dictionary:
	return {
		"ok": false,
		"csproj": "",
		"assembly": "",
		"dll": "",
		"configuration": configuration,
		"error": message,
	}


## Non-recursive scan of the root of res://, sorted so the outcome does not
## depend on the filesystem's enumeration order.
func _find_csproj_at_root() -> PackedStringArray:
	var found := PackedStringArray()
	var dir := DirAccess.open("res://")
	if dir == null:
		return found
	dir.list_dir_begin()
	var entry := dir.get_next()
	while not entry.is_empty():
		if not dir.current_is_dir() and entry.get_extension().to_lower() == CSPROJ_SUFFIX:
			found.append("res://" + entry)
		entry = dir.get_next()
	dir.list_dir_end()
	found.sort()
	return found


## ProjectSettings::get_project_data_path() has no GDScript binding, so the name is
## mirrored from core/config/project_settings.cpp:65-67 and :886:
##   "res://" + (use_hidden_project_data_directory ? "." : "") + "godot"
func _project_data_dir() -> String:
	var hidden := bool(ProjectSettings.get_setting("application/config/use_hidden_project_data_directory", true))
	return "res://%sgodot" % ("." if hidden else "")


## Reads <AssemblyName> from the csproj - the property that decides the output
## file name, and therefore the file the engine must find. XML comments are
## stripped first so a commented-out property cannot win.
func _csproj_assembly_name(csproj: String) -> String:
	var text := _strip_xml_comments(_read_text_head(csproj, TAIL_BYTES))
	var marker := "<AssemblyName"
	var open_idx := text.find(marker)
	if open_idx < 0:
		return ""
	var open_end := text.find(">", open_idx + marker.length())
	if open_end < 0:
		return ""
	var close_idx := text.find("</AssemblyName", open_end)
	if close_idx < 0:
		return ""
	return text.substr(open_end + 1, close_idx - open_end - 1).strip_edges()


func _strip_xml_comments(text: String) -> String:
	var out := text
	while true:
		var start := out.find("<!--")
		if start < 0:
			break
		var end := out.find("-->", start)
		if end < 0:
			out = out.substr(0, start)
			break
		out = out.substr(0, start) + out.substr(end + 3)
	return out


## Mirrors Path::get_csharp_project_name() in modules/mono/utils/path_utils.cpp:
## strip, replace the characters that break assembly loading, fall back to
## "UnnamedProject", and dodge the names reserved for Godot's own assemblies.
func _sanitize_assembly_name(name: String) -> String:
	var out := name.strip_edges()
	for ch in INVALID_ASSEMBLY_CHARS:
		out = out.replace(str(ch), "-")
	if out.is_empty():
		out = "UnnamedProject"
	if RESERVED_ASSEMBLY_NAMES.has(out):
		out += "_"
	return out


# --- build log --------------------------------------------------------------

## The build log lives inside the project (M12) and has exactly one path: there is
## no configuration override, so it cannot silently move outside res://.
func _log_path_absolute() -> String:
	return ProjectSettings.globalize_path(CONFIG.BUILD_LOG)


## One physical read of the log per (path, mtime, size), so repeated snapshot()
## calls never re-read and never re-parse it (M14).
func _log_state(path: String) -> Dictionary:
	var token := _log_cache_token_for(path)
	if token == _log_cache_token and not _log_state_cache.is_empty():
		return _log_state_cache
	var text := _read_tail_text(path)
	var lines := _split_lines(text)
	var tail: Array = []
	var first := maxi(0, lines.size() - TAIL_LINES)
	for i in range(first, lines.size()):
		tail.append(lines[i])
	_log_cache_token = token
	_log_state_cache = {
		"text": text,
		"lines": lines,
		"tail": tail,
		"parsed": _parse_build_log_text(text),
	}
	return _log_state_cache


func _log_cache_token_for(path: String) -> String:
	if path.is_empty() or not FileAccess.file_exists(path):
		return "missing"
	var file := FileAccess.open(path, FileAccess.READ)
	if file == null:
		return "unreadable"
	var token := "%s|%d|%d" % [path, int(FileAccess.get_modified_time(path)), int(file.get_length())]
	file.close()
	return token


func _read_tail(path: String) -> Array:
	var tail: Array = _log_state(path).get("tail", [])
	return tail


## The last TAIL_LINES lines of the log, read from a bounded window.
func _read_tail_text(path: String) -> String:
	if path.is_empty() or not FileAccess.file_exists(path):
		return ""
	var file := FileAccess.open(path, FileAccess.READ)
	if file == null:
		return ""
	var length := int(file.get_length())
	var start := maxi(0, length - TAIL_BYTES)
	if length <= start:
		return ""
	# M14: seek to the last TAIL_BYTES instead of reading the whole file. The
	# window starts mid-line, so the partial first line is dropped below.
	file.seek(start)
	var chunk := file.get_buffer(length - start)
	file.close()
	var text := chunk.get_string_from_utf8()
	if start > 0:
		var newline := text.find("\n")
		text = "" if newline < 0 else text.substr(newline + 1)
	return text


## Splits like FileAccess.get_line(): no trailing newline, no trailing "\r".
func _split_lines(text: String) -> PackedStringArray:
	var out := PackedStringArray()
	if text.is_empty():
		return out
	var parts := text.split("\n")
	if parts.size() > 0 and parts[parts.size() - 1].is_empty():
		parts = parts.slice(0, parts.size() - 1)
	for part in parts:
		out.append(part.trim_suffix("\r"))
	return out


func _parse_build_log(path: String) -> Dictionary:
	var parsed: Dictionary = _log_state(path).get("parsed", {})
	return parsed


## Pure parser, so the marker table can be unit tested without a file.
func _parse_build_log_text(text: String) -> Dictionary:
	var summary_errors := -1
	var summary_warnings := -1
	var counted_errors := 0
	var counted_warnings := 0
	for line in _split_lines(text):
		var stripped := line.strip_edges()
		if stripped.is_empty():
			continue
		var line_errors := _parse_summary_count(stripped, SUMMARY_ERROR_MARKERS)
		if line_errors >= 0:
			# MSBuild prints its totals at the end, so the last summary block in
			# the window is the one that is reported.
			summary_errors = line_errors
		var line_warnings := _parse_summary_count(stripped, SUMMARY_WARNING_MARKERS)
		if line_warnings >= 0:
			summary_warnings = line_warnings
		# A line that carried a summary count is not a diagnostic.
		if line_errors < 0 and _is_diagnostic_line(stripped, SUMMARY_ERROR_MARKERS):
			counted_errors += 1
		elif line_warnings < 0 and _is_diagnostic_line(stripped, SUMMARY_WARNING_MARKERS):
			counted_warnings += 1
	return {
		"errors": summary_errors if summary_errors >= 0 else counted_errors,
		"warnings": summary_warnings if summary_warnings >= 0 else counted_warnings,
		"errors_source": "summary" if summary_errors >= 0 else "counted",
		"warnings_source": "summary" if summary_warnings >= 0 else "counted",
	}


## Returns the count printed before `markers`, or -1. The digit run is scanned on
## the same lower-cased string the marker was searched in (M13: the old code
## searched `lower` but sliced the original, so a localized summary could be
## mis-parsed), and spaces between the number and the noun are allowed so that
## both a localized "1 Fehler" and an English "1 error(s)" work.
func _parse_summary_count(line: String, markers: Array) -> int:
	var lower := line.strip_edges().to_lower()
	for marker in markers:
		var idx := lower.find(str(marker).to_lower())
		if idx < 0:
			continue
		var i := idx - 1
		while i >= 0 and lower.substr(i, 1) == " ":
			i -= 1
		var digits := ""
		while i >= 0:
			var ch := lower.substr(i, 1)
			if ch < "0" or ch > "9":
				break
			digits = ch + digits
			i -= 1
		if not digits.is_empty():
			return int(digits)
	return -1


## A compiler diagnostic line such as "Game.cs(3,5): error CS0103: ...".
func _is_diagnostic_line(stripped: String, markers: Array) -> bool:
	var lower := stripped.to_lower()
	for marker in markers:
		if lower.contains(": " + str(marker).to_lower()):
			return true
	return false


# --- small helpers ----------------------------------------------------------

## Freshness hint only: whether an artifact exists is what decides a build
## succeeded (B2), never its mtime.
func _file_mtime(path: String) -> int:
	if path.is_empty() or not FileAccess.file_exists(path):
		return 0
	return int(FileAccess.get_modified_time(path))


func _dll_mtime() -> int:
	return _file_mtime(_dll_absolute)


## Windows keeps a spawned child in the engine's process_map, with an open process
## handle, until OS.kill() is called - get_process_exit_code() only reads the code
## the map already holds (platform/windows/os_windows.cpp: kill() erases the map
## entry and closes hProcess/hThread). So the child is reaped here, after its exit
## code was read. OS.kill() on a pid the engine never spawned would instead
## OpenProcess()+TerminateProcess() whatever owns that pid by now, so it is only
## called for pids the engine really knows about.
func _reap(pid: int) -> void:
	if pid == -1 or OS.get_process_exit_code(pid) == -1:
		return
	OS.kill(pid)


func _now_usec() -> int:
	return int(now.call())


func _exit_code_of(pid: int) -> int:
	if process_exit_code.is_valid():
		return int(process_exit_code.call(pid))
	return OS.get_process_exit_code(pid)


## Reads at most `max_bytes` from the head of a file (never a whole file read).
func _read_text_head(path: String, max_bytes: int) -> String:
	if path.is_empty() or not FileAccess.file_exists(path):
		return ""
	var file := FileAccess.open(path, FileAccess.READ)
	if file == null:
		return ""
	var chunk := file.get_buffer(mini(int(file.get_length()), max_bytes))
	file.close()
	return chunk.get_string_from_utf8()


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
