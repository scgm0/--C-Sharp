#!/usr/bin/env bash
# gd-editor-bridge-http.sh - Git Bash helper for GDEditorBridge (live editor HTTP).
#
# Pure bash + curl.exe. No python, no Invoke-RestMethod, no jq.
# Source this file, then use the functions below:
#
#   . addons/GDEditorBridge/agent/scripts/gd-editor-bridge-http.sh
#   gdbe_health
#   gdbe_get /v1/errors
#   gdbe_post /v1/trigger-editorfs-scan '{}'
#   gdbe_execute_script <<'EOF'
#   extends RefCounted
#   func run(plugin):
#       return { "ok": true }
#   EOF
#
# Everything is taken from the discovery file the plugin publishes
# (user://gd-editor-bridge.json, mirrored at res://.godot/gd-editor-bridge.json):
# the base URL and, when gd_editor_bridge/auth_token is set, the token. gdbe_get
# and gdbe_post add the token header automatically, so authentication needs no
# extra argument here. The directory this file lives in is also a project-root
# search start, so a copied addon keeps working unchanged.
#
# JSON bodies must be single-quoted at the call site (protects braces from the
# shell). Multi-line GDScript goes through gdbe_execute_script (it wraps and
# escapes the source for you). curl.exe is the real curl under Git Bash.

# --- discovery file ---------------------------------------------------------

_GDBE_SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"

# Walk up from a directory until a Godot project root is found.
_gdbe_root_from() {
    local dir="$1" parent
    while [ -n "$dir" ]; do
        if [ -f "$dir/project.godot" ] || [ -f "$dir/.godot/gd-editor-bridge.json" ]; then
            printf '%s\n' "$dir"
            return 0
        fi
        parent="$(dirname -- "$dir")"
        [ "$parent" = "$dir" ] && break
        dir="$parent"
    done
    return 1
}

# Project root: $PWD first, then this script's own project. The addon lives at
# <project>/addons/<addon>/agent/scripts, so three levels up is the project root.
gdbe_project_root() {
    local root start
    if root="$(_gdbe_root_from "$PWD")"; then
        printf '%s\n' "$root"
        return 0
    fi
    for start in "$_GDBE_SCRIPT_DIR" "$_GDBE_SCRIPT_DIR/../../.."; do
        if root="$(_gdbe_root_from "$start")"; then
            printf '%s\n' "$root"
            return 0
        fi
    done
    echo "No Godot project found (no project.godot above either $PWD or $_GDBE_SCRIPT_DIR)." >&2
    return 1
}

# Path of the discovery file, or an error. Order:
#   1. $GD_EDITOR_BRIDGE_DISCOVERY when set (explicit override)
#   2. <project root>/.godot/gd-editor-bridge.json      (the res:// mirror)
#   3. %APPDATA%/Godot/app_userdata/<project name>/gd-editor-bridge.json
#      (best effort: user:// is the primary location, and its folder is named
#       after application/config/name, which is read from project.godot here)
# The resolved path is cached but re-checked, so an editor restart that rewrites
# the file keeps working while a removed file is re-resolved from scratch.
gdbe_discovery() {
    local root name appdata candidate
    if [ -n "${_GDBE_DISCOVERY_FILE:-}" ] && [ -f "$_GDBE_DISCOVERY_FILE" ]; then
        printf '%s\n' "$_GDBE_DISCOVERY_FILE"
        return 0
    fi
    if [ -n "${GD_EDITOR_BRIDGE_DISCOVERY:-}" ]; then
        if [ -f "$GD_EDITOR_BRIDGE_DISCOVERY" ]; then
            _GDBE_DISCOVERY_FILE="$GD_EDITOR_BRIDGE_DISCOVERY"
            printf '%s\n' "$GD_EDITOR_BRIDGE_DISCOVERY"
            return 0
        fi
        echo "GD_EDITOR_BRIDGE_DISCOVERY=$GD_EDITOR_BRIDGE_DISCOVERY does not exist." >&2
        return 1
    fi
    root="$(gdbe_project_root)" || return 1
    candidate="$root/.godot/gd-editor-bridge.json"
    if [ -f "$candidate" ]; then
        _GDBE_DISCOVERY_FILE="$candidate"
        printf '%s\n' "$candidate"
        return 0
    fi
    name="$(sed -n 's/^[[:space:]]*config\/name[[:space:]]*=[[:space:]]*"\(.*\)".*/\1/p' \
        "$root/project.godot" | head -1)"
    appdata="$(printf '%s' "${APPDATA:-}" | tr '\\' '/')"
    if [ -n "$appdata" ] && [ -n "$name" ]; then
        candidate="$appdata/Godot/app_userdata/$name/gd-editor-bridge.json"
        if [ -f "$candidate" ]; then
            _GDBE_DISCOVERY_FILE="$candidate"
            printf '%s\n' "$candidate"
            return 0
        fi
    fi
    echo "No discovery file: looked at $root/.godot/gd-editor-bridge.json" >&2
    if [ -n "$appdata" ] && [ -n "$name" ]; then
        echo "and at $appdata/Godot/app_userdata/$name/gd-editor-bridge.json." >&2
    fi
    echo "Open this project in the Godot editor (the toolbar shows HTTP :port)." >&2
    return 1
}

# --- discovery fields (text scan over the pretty-printed JSON) --------------

_gdbe_field() {
    local key="$1" file
    file="$(gdbe_discovery)" || return 1
    sed -n "s/^[[:space:]]*\"$key\"[[:space:]]*:[[:space:]]*\"\([^\"]*\)\".*/\1/p" "$file" | head -1
}

# Base URL, e.g. http://127.0.0.1:17871. Never hardcode the port:
# gd_editor_bridge/port .. port_range_end bound the range (17871-17880 by default)
# and bind_host may move the listener off loopback entirely.
gdbe_base() {
    local base
    base="$(_gdbe_field url)" || return 1
    if ! printf '%s' "$base" | grep -Eq '^https?://[^[:space:]]+:[0-9]+$'; then
        echo "The discovery file does not carry a usable url: '$base'" >&2
        return 1
    fi
    printf '%s' "$base"
}

# Token, or "" when gd_editor_bridge/auth_token is unset (the default).
gdbe_token() { _gdbe_field token 2>/dev/null || true; }

# Header the token must be sent in (gd_editor_bridge/auth_header).
gdbe_auth_header() {
    local name
    name="$(_gdbe_field header 2>/dev/null || true)"
    [ -n "$name" ] || name="X-GDEditorBridge-Token"
    printf '%s' "$name"
}

# "Name: token" when authentication is on, nothing when it is off.
_gdbe_auth_arg() {
    local token
    token="$(gdbe_token)"
    [ -n "$token" ] || return 0
    printf '%s: %s' "$(gdbe_auth_header)" "$token"
}

# --- HTTP -------------------------------------------------------------------

# GET and print the raw JSON body (no status line). curl.exe exits 0 on 4xx/5xx
# too, so a 400/409 body still reaches the caller - which is what the build
# helper relies on for a failed build.
gdbe_get() {
    local path="$1" base auth
    base="$(gdbe_base)" || return 1
    auth="$(_gdbe_auth_arg)"
    if [ -n "$auth" ]; then
        curl.exe -sS --max-time 15 -H "$auth" "${base}${path}"
    else
        curl.exe -sS --max-time 15 "${base}${path}"
    fi
}

# POST a JSON body and print the raw JSON body. The body must be one string arg
# (single-quote it at the call site). Always pass a body - the server answers 411
# to a POST without Content-Length, so use '{}' when the route takes no parameter.
gdbe_post() {
    local path="$1" body="$2" base auth
    base="$(gdbe_base)" || return 1
    auth="$(_gdbe_auth_arg)"
    if [ -n "$auth" ]; then
        curl.exe -sS --max-time 15 -X POST "${base}${path}" \
            -H 'Content-Type: application/json; charset=utf-8' \
            -H "$auth" \
            -d "$body"
    else
        curl.exe -sS --max-time 15 -X POST "${base}${path}" \
            -H 'Content-Type: application/json; charset=utf-8' \
            -d "$body"
    fi
}

# --- tiny JSON extractors (no jq) --------------------------------------------

# First string value of a key, e.g. gdbe_str "$json" status -> succeeded.
# A text scan, not a parser: it takes the FIRST occurrence, which is the top-level
# one for flat keys (the build snapshot also carries a nested alc.status).
gdbe_str() {
    local data="$1" key="$2" hit
    hit="$(printf '%s' "$data" | grep -oE "\"$key\"[[:space:]]*:[[:space:]]*\"[^\"]*\"" | head -n 1 || true)"
    [ -n "$hit" ] || return 0
    hit="${hit#*:}"
    hit="$(printf '%s' "$hit" | tr -d '[:space:]')"
    hit="${hit#\"}"
    printf '%s' "${hit%\"}"
}

# First boolean value of a key, e.g. gdbe_bool "$health" ok -> true
gdbe_bool() {
    local data="$1" key="$2" hit
    hit="$(printf '%s' "$data" | grep -oE "\"$key\"[[:space:]]*:[[:space:]]*(true|false)" | head -n 1 || true)"
    [ -n "$hit" ] || return 0
    printf '%s' "$(printf '%s' "${hit##*:}" | tr -d '[:space:]')"
}

# --- convenience -------------------------------------------------------------

gdbe_health() { gdbe_get /health; }

# Escape a string into a JSON string literal (so it can be embedded in a body).
# Order matters: backslash first, then quotes, then control characters.
gdbe_json_escape() {
    local s="$1"
    s="${s//\\/\\\\}"
    s="${s//\"/\\\"}"
    s="${s//$'\t'/\\t}"
    s="${s//$'\r'/\\r}"
    s="${s//$'\n'/\\n}"
    printf '%s' "$s"
}

# POST /v1/execute-script with GDScript source read from stdin. Wraps the source
# into {"source": ...} for you (escaping newlines and quotes).
#   gdbe_execute_script <<'EOF'
#   extends RefCounted
#   func run(plugin):
#       return { "ok": true }
#   EOF
gdbe_execute_script() {
    local source body
    source="$(cat)"
    body="{\"source\":\"$(gdbe_json_escape "$source")\"}"
    gdbe_post /v1/execute-script "$body"
}
