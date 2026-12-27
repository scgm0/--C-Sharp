---
name: gd-editor-bridge
description: >-
  Drives the live Godot editor through GDEditorBridge, a plain localhost HTTP/1.1 JSON API
  (there is no MCP server and no log file).

  Reads the discovery file the plugin publishes, then inspects the scene or editor tree,
  screenshots, plays/stops scenes, reads the editor error ring, converts UIDs, executes
  GDScript, reloads plugins, restarts the editor, rescans the filesystem, foregrounds the
  editor window, builds C#, walks the asset dependency graph, and drives editor-use
  (zones, window layout, press-control).

  Use when: Godot editor, live scene tree, editor screenshot, filesystem refresh,
    FileSystem dock stale, confirmation dialog, editor-use, editor zones,
    trigger-editorfs-scan, foreground-editor, build-csharp, C# build, ALC unload,
    assembly reload, asset dependencies, referenced by, referencing, running scene
    screenshot, play scene, stop play, editor errors, inspect nodes, open scene, GDEditorBridge, gd-editor-bridge.json, localhost editor HTTP.

argument-hint: 'Read the discovery file, then GET /health. For C# run agent/scripts/build-csharp.sh (Git Bash) or build-csharp.ps1 (PowerShell) - never a blind sleep'
user-invocable: true
---

# GDEditorBridge (live editor HTTP)

The addon binds a loopback HTTP listener when the editor starts and publishes a
self-describing discovery file next to it. Read that file once and you know the URL, the
port, the pid, the auth scheme, the capability flags, the endpoint list and the whole
configuration surface.

## Discover the address

The plugin writes the same JSON document to **two** places (atomically: temp file +
rename, so a reader never sees a truncated file):

1. `user://gd-editor-bridge.json` - the primary location. As a Windows path that is
   `%APPDATA%\Godot\app_userdata\<application/config/name>\gd-editor-bridge.json`.
2. `res://.godot/gd-editor-bridge.json` - a mirror inside the project. This is the
   deterministic one to read: it sits under the project directory the editor has open.

The plugin removes both files on a clean editor exit. Only the process whose `pid` the file
names can remove them. Thus one editor instance cannot delete the live file of a sibling
instance.

The payload (`GDEditorBridge` 1.0.0, pretty-printed, two-space indent):

```json
{
  "name": "GDEditorBridge",
  "version": "1.0.0",
  "url": "http://127.0.0.1:17871",
  "host": "127.0.0.1",
  "port": 17871,
  "pid": 12345,
  "started": "2025-01-01T00:00:00Z",
  "started_unix": 1735689600,
  "project_dir": "C:/path/to/project",
  "project_name": "MyGame",
  "godot_version": "4.7.1.stable.mono.official...",
  "transport": "http-json",
  "auth": {
    "required": false,
    "header": "X-GDEditorBridge-Token",
    "token": "",
    "exempt_paths": ["/", "/health"],
    "note": "send the token in this header on every request except the exempt paths"
  },
  "capabilities": { "csharp_build": true, "alc_probe": true, "editor_use": true },
  "endpoints": ["GET /", "GET /health", "GET|POST /v1/tree", "..."],
  "config": { "prefix": "gd_editor_bridge/", "settings": { "port": { "type": "int", "default": 17871 }, "...": {} } }
}
```

Read `url` (never assume a port), `auth`, `capabilities`, `endpoints` and `config`.

- If **neither** file exists, the editor is not serving. Ask the developer to open the
  project in Godot.

  The toolbar button shows `HTTP :<port>` for a running listener or `HTTP failed` /
  `HTTP off` otherwise. Clicking the button copies the base URL (and, when authentication is
  on, a second line `Header: token`) to the clipboard.

- Send `GET {url}/health` before anything else. It repeats `port`, `url`, `started`,
  `started_unix`, `pid`, `godot` and adds live state: `edited_scene`, `playing`,
  `instance_pid`, `instance_running`, `filesystem_scanning` and a richer `capabilities`
  block (`csharp_build`, `csharp_project`, `csharp_csproj`, `alc_probe`, `editor_use`,
  `log_available`).

  The `capabilities` block of the discovery file carries the three cheap flags only.

- If the discovery file exists but `/health` fails, the file is stale. Do not fall back to
  a remembered port. Re-read the file.

- The port defaults to 17871 and the plugin tries `gd_editor_bridge/port` ..
  `gd_editor_bridge/port_range_end` (default 17871-17880) until one binds. It also retries
  the bind every `gd_editor_bridge/bind_retry_seconds` (10 s) after a failure.

- After `POST /v1/reload-editor`, or after a plugin self-reload: remember the old
  `started_unix`, wait until the discovery file exists again, then `GET /health`. The new
  server is up only when `started_unix` is **greater** than the value from before the
  restart. The same URL/port is not enough.

  (Some deferred replies still print an old address-file name in their `note` field. The
  file is `gd-editor-bridge.json`.)

## Security: tokens, Host, Origin

- **Authentication is optional and off by default.** When `gd_editor_bridge/auth_token` is set,
  every request except the exact paths `GET /` and
  `GET /health` must carry the token in the header named by
  `gd_editor_bridge/auth_header` (default `X-GDEditorBridge-Token`), taken from
  `auth.header` in the discovery file. `Authorization: Bearer <token>` works as
  well.

  Missing token -> **401**. Wrong token -> **403**. The shipped scripts read the token from
  the discovery file and send it for you.

- **`Host` is required and must be allow-listed.** The addon matches
  `gd_editor_bridge/allowed_hosts` (default `127.0.0.1,localhost`) against the `Host` header
  of the request, with the port stripped. A missing or unknown host is **403** ("Missing
  Host header" / "Host is not allowed: ...").

  Binding to another interface with `bind_host` only works if you also add that name to
  `allowed_hosts`.

- **The addon refuses cross-origin requests.** Any request with an `Origin` header that is
  not in `gd_editor_bridge/allow_origins` (default: empty, i.e. reject everything) gets
  **403**.

  CLI clients send no `Origin`, so this rule does not affect them. **The addon never sends an
  `Access-Control-*` header.** `OPTIONS` answers 204 with an `Allow` header, so a browser
  preflight fails on purpose. Do not try to drive this API from a web page.

- **Bodies are JSON only.** A declared content type whose base is not `application/json`
  -> **415**. A body that is present but is not a JSON object (malformed, an array, a
  scalar) -> **400 "Invalid JSON body"**.

  A `POST`/`PUT` without `Content-Length` -> **411**. `Transfer-Encoding: chunked` ->
  **400**.

- **The addon rejects unknown parameters.** Every route has an allow-list of accepted
  parameter keys. The query and the body share this list, and a body key wins over a query
  key of the same name.

  A key that is not on the list is a **400** that names the accepted keys for that path,
  e.g.
  `Unknown parameter(s): maxlines. Accepted parameters for /v1/errors: max_lines, filter`.

  For a path with an empty list the message ends in `: none`. The addon special-cases
  `with_windows`: it accepts the key only on `/v1/open-scene`, `/v1/play`,
  `/v1/play-instance`, `/v1/reload-editor`, `/v1/editor-use/show-window-layout` and `/v1/editor-use/press-control`.

- Limits: 1 MiB request cap (**413**), 8 concurrent clients by default
  (`gd_editor_bridge/max_clients`, 1-64) with **503 + `Retry-After: 1`** when every client slot is
  busy, 15 s idle timeout (**408**). One request per connection, `Connection: close`, no
  TLS, no keep-alive.

The addon reads the configuration surface and never writes it. To override a default,
add the key to `project.godot` of the host project. The discovery file carries the same
list:

```text
gd_editor_bridge/port                      int     17871
gd_editor_bridge/port_range_end            int     17880
gd_editor_bridge/bind_host                 String  127.0.0.1
gd_editor_bridge/allowed_hosts             String  127.0.0.1,localhost
gd_editor_bridge/bind_retry_seconds        float   10.0
gd_editor_bridge/max_clients               int     8
gd_editor_bridge/client_timeout_seconds    float   15.0
gd_editor_bridge/auth_token                String  ""  (empty = auth off)
gd_editor_bridge/auth_header               String  X-GDEditorBridge-Token
gd_editor_bridge/allow_origins             String  ""  (empty = reject all cross-origin)
gd_editor_bridge/verbose_log               bool    false
gd_editor_bridge/log/ring_size             int     2000
gd_editor_bridge/build/enabled             bool    true
gd_editor_bridge/build/csproj              String  ""  (empty = auto-detect)
gd_editor_bridge/build/configuration       String  Debug
gd_editor_bridge/build/timeout_seconds     float   300.0
gd_editor_bridge/build/alc_timeout_seconds float   45.0
gd_editor_bridge/build/alc_probe           bool    true
gd_editor_bridge/editor_use/enabled        bool    true
gd_editor_bridge/kill_instance_on_disable  bool    true
```

`editor_use/enabled = false` removes the whole `/v1/editor-use/*` group: those paths answer
**404**, not 403.

## How to call

JSON in, JSON out, UTF-8. Each call prints one line to the Output dock of the editor:
`[GDEditorBridge] METHOD /path args -> <status> <summary>` (the addon redacts the
execute-script source and its return value to `len=.. hash=..` unless
`gd_editor_bridge/verbose_log` is true). Do not expect screenshot bytes in that line.

`POST /v1/execute-script` is deliberately full-trust local code execution: only send
GDScript you intend to run inside the editor process.

The `run(plugin)` call of `POST /v1/execute-script` must be synchronous - an `await` inside `run()` aborts the handler frame
on a debug build, which surfaces as HTTP 400 `{"ok": false, "error": "request failed"}`
(or HTTP 500 "Request handler failed" if nothing answered) plus a script error in the log
ring. Never use it to answer a request.

**Windows PowerShell host:** do not use `curl` (it is an alias of `Invoke-WebRequest`,
which has no `-sS`, cannot take a body with `-d`, and makes you hand JSON to the PowerShell
parser) and do not use `Invoke-WebRequest` for JSON. Use `Invoke-RestMethod` with a real
hashtable plus `ConvertTo-Json`. `curl.exe` is fine for **GET**s only.

```powershell
# project root = the folder that contains project.godot
$disc = Get-Content -Raw -LiteralPath '.godot\gd-editor-bridge.json' | ConvertFrom-Json
$base = [string] $disc.url
$auth = @{}
if ($disc.auth.required) { $auth[[string] $disc.auth.header] = [string] $disc.auth.token }

function Get-Bridge([string] $Path) { Invoke-RestMethod -Uri "$base$Path" -Method Get -Headers $auth }
function Post-Bridge([string] $Path, $Body = @{}) {
    Invoke-RestMethod -Uri "$base$Path" -Method Post -Headers $auth `
        -ContentType 'application/json; charset=utf-8' -Body ($Body | ConvertTo-Json -Depth 8 -Compress)
}

Get-Bridge '/health'
Post-Bridge '/v1/trigger-editorfs-scan'
Post-Bridge '/v1/foreground-editor'
Get-Bridge '/v1/editor-use/zones'
Post-Bridge '/v1/editor-use/show-window-layout' @{ zone = 'inspector' }
Get-Bridge '/v1/tree?from=&depth=1&select=name,path,class,child_count&take=40'
Post-Bridge '/v1/tree/query' @{
    scope = 'edited_scene'; from = ''; depth = 8; take = 20
    select = 'name,path,class'
    where = @(@{ field = 'name'; op = 'eq'; value = 'Player' })
}

# execute-script: here-string body, never a one-line JSON string with embedded quotes
$source = @'
extends RefCounted
func run(plugin):
	return { "ok": true }
'@
Post-Bridge '/v1/execute-script' @{ source = $source }
```

Note for Windows PowerShell 5.1: `Invoke-RestMethod` throws on 4xx/5xx. A failed C# build
(and any other failure) still carries its JSON body - read it from
`$_.ErrorDetails.Message` instead of treating the throw as "no answer".

A `GET`-only `curl.exe` call is also handy, because it prints 4xx bodies without throwing
(for example `curl.exe -sS --max-time 5 "$base/health"`).

**Git Bash host (bash + `curl.exe`, no python, no jq):** source the helper that ships with
the addon. It locates the project (walking up from `$PWD`, then from its own directory),
reads the discovery file, and adds the token header automatically.

```bash
# any path works: the helper resolves the project and the discovery file itself
. addons/GDEditorBridge/agent/scripts/gd-editor-bridge-http.sh

gdbe_health
gdbe_get '/v1/editor-use/windows'
gdbe_get '/v1/editor-use/zones'
gdbe_post '/v1/trigger-editorfs-scan' '{}'
gdbe_post '/v1/foreground-editor' '{}'
gdbe_post '/v1/editor-use/show-window-layout' '{"zone":"inspector"}'
gdbe_get '/v1/tree?from=&depth=1&select=name,path,class,child_count&take=40'
gdbe_post '/v1/tree/query' '{"scope":"edited_scene","from":"","depth":8,"take":20,"select":"name,path,class","where":[{"field":"name","op":"eq","value":"Player"}]}'

# execute-script: GDScript source on stdin (wrapped into {"source": ...} for you; never a
# one-line JSON string with embedded quotes)
gdbe_execute_script <<'EOF'
extends RefCounted
func run(plugin):
    return { "ok": true }
EOF
```

`gdbe_base` / `gdbe_get` / `gdbe_post` / `gdbe_health` / `gdbe_execute_script` / `gdbe_str`
/ `gdbe_bool` / `gdbe_token` / `gdbe_auth_header` / `gdbe_discovery` / `gdbe_project_root`
are pure bash + `curl.exe` (no `python`, no `jq`). Always single-quote JSON bodies at the
call site. `gdbe_post` always needs a body - send `'{}'` for a POST that takes no
parameter, because the addon answers a POST without `Content-Length` with 411.

**After any agent-side write under `res://`, call `POST /v1/trigger-editorfs-scan` before
expecting the FileSystem dock to see those files.**

That endpoint only runs `EditorFileSystem.scan()` (`scanning`, `importing`, `progress` come
back). It does not foreground Godot, reload open scenes, rebuild C#, or restart plugins. Use
`POST /v1/foreground-editor` when you need the editor window in front.

Do not use a screenshot to diagnose a stale FileSystem dock. If `scanning` is still true,
scan again rather than assuming the dock is up to date. `GET /health` also reports
`filesystem_scanning`.

## Agent wait rules (C# build - do not invent a poll)

`POST /v1/build-csharp` returns immediately (`status: "running"`). There is no long-poll
and no push. A later `GET /v1/build-csharp` is the only status check.

**Use the shipped helper as one blocking Shell call.** It POSTs, then GET-loops *in this
process* until a terminal status, prints the snapshot JSON and exits. Pick the variant that
matches your terminal.

PowerShell host:

```powershell
.\addons\GDEditorBridge\agent\scripts\build-csharp.ps1
.\addons\GDEditorBridge\agent\scripts\build-csharp.ps1 -NoIncremental
.\addons\GDEditorBridge\agent\scripts\build-csharp.ps1 -StatusOnly
```

Git Bash host (pure bash + `curl.exe`, no python, no PowerShell wrapper):

```bash
bash addons/GDEditorBridge/agent/scripts/build-csharp.sh
bash addons/GDEditorBridge/agent/scripts/build-csharp.sh -NoIncremental
bash addons/GDEditorBridge/agent/scripts/build-csharp.sh -StatusOnly
```

- Size that Shell `block_until_ms` to the **script** (~3-6 min typical). The timeout of
  the script is 360 s, and it never sleeps blindly - it polls the HTTP job. Do not
  fire-and-forget this script.

- Read the printed JSON: `status` plus `ok` are the gate. The helper exits `0` only for
  `succeeded`. `-StatusOnly` always exits `0` after printing the current snapshot.

- A **failed** build answers HTTP **400** with the snapshot as the body (`ok: false`), so
  read the body - never treat a 400 as "the bridge is broken". `build_failed` and
  `alc_failed` also exit non-zero from the helper.

- `409 busy` is already handled: a second POST attaches to the already-running job (the
  helper keeps going and GETs that job).

**Banned (this is what makes an agent turn look like a poll that never ends):**

- a blind sleep "to wait for the build" (any shell equivalent of `AwaitShell` without a
  `shell_id`, `sleep 300`, "check again later")
- `POST /v1/build-csharp` and then end the turn / hope
- an agent-side `GET /v1/build-csharp` every second across many tool turns when one
  blocking helper call can do it
- PowerShell `curl` / `Invoke-WebRequest` with a JSON body

### Build status and `alc`

`GET|POST /v1/build-csharp` accepted parameter: `no_incremental` (the POST sends it).
The snapshot carries `ok`, `status`, `aborted`, `exit_code`, `elapsed_ms`, `errors`,
`warnings`, `errors_source`, `warnings_source`, `csproj`, `assembly`, `configuration`,
`dll_path`, `dll_absolute`, `log_path`, `log_absolute`, `tail` (last 40 lines),
`alc{status, suggest_reload_editor, message?, source?, phase?, unloaded_alc?, loaded_alc?}`,
plus `pid` and `note` when they apply.

- `idle` - no job in this editor session.

- `running` - still compiling, **or** the compile finished and the assembly-reload settle
  is in progress.

- `succeeded` - compile ok, the assembly the engine loads exists.

- `build_failed` - `errors` / `warnings` / `log_path` / `tail`. Read the log. Do **not**
  reload the editor.

- `alc_failed` - compile ok but the reload failed. `alc.suggest_reload_editor` is true
  only for the genuine case of "the assembly was loaded into the ALC that should have been
  unloaded". That is the one case where `POST /v1/reload-editor` is the fix.

- `cancelled` - the plugin was disabled or the editor closed mid-job. This is not a build
  result (`ok` stays true and the addon sets `aborted`).

`alc.status` values: `pending`, `unknown`, `unloaded`, `loaded`, `reloaded`, `failed`,
`unchanged`. **`unknown` is a normal outcome, not a failure**: it means nothing in this
project produces an ALC marker and the engine writes none itself, so the reload is not
observable (a stock project is exactly this case). The job does not wait and does not fail
there - the compile result is what matters, and the addon suggests no editor restart.

Only `reloaded` / `unchanged` (on `succeeded`) and the `suggest_reload_editor` flag (on
`alc_failed`) say anything about the reload.

Do **not** call `POST /v1/reload-editor` after a plain `succeeded`: Godot reloads the
collectible ALC by itself after a compile.

Use it for `alc_failed` with `suggest_reload_editor`, or when the Output dock shows
`.NET: Giving up on assembly
reloading`. A plugin reload does not fix that.

## Walk the tree (do not dump everything)

Default `depth=1` means "the start node plus one level below". `take` defaults to 50, and
the addon caps it at 200. The addon caps `depth` at 64, and one request visits at most
20000 nodes.

The reply is `items[]` plus `from`, `scope`, `depth`, `skipped`, `take`, `returned`,
`matched`, `truncated`, `nodes_visited`, `collection_truncated`, `depth_limited`,
`order_by_type` and optional `warnings[]`.

Descend with another call that uses the `path` of a child. Every row carries
`has_children` / `child_count`.

```http
GET /v1/tree?from=&depth=1&select=name,path,class,child_count&take=40
GET /v1/tree?from=UI/Panels&depth=1&of_type=Control&take=40
GET /v1/node?path=UI/Panels/Foo&select=properties
```

`POST /v1/tree/query` body (`GET /v1/tree` takes the same keys as query parameters):

- `scope`: `edited_scene` (default) or `editor_ui`

- `from` (path inside the scope root), `depth`, `select`, `order_by`, `skip`, `take`

- `where`: an AND list of `{ "field", "op", "value" }` (the addon also accepts a JSON
  *string* that holds that array)

- `op`: `eq` `neq` `contains` `regex` `is` `inherits` `gt` `lt` `is_null` `exists`.
  `regex` is a substring search - wrap the pattern in `^...$` for an exact match.

- `of_type=TYPE` is sugar for `{ "field": "class", "op": "inherits", "value": TYPE }`.
  `name_contains=TEXT` is sugar for `{ "field": "name", "op": "contains", "value": TEXT }`

- `select` is a comma-separated string or an array. The default is
  `name,path,class,child_count` (the addon adds `has_children` when you ask for
  `child_count`).

`GET /v1/node` accepts `scope`, `path` (or `from`), `select`, `properties=1` (or
`select=properties`). An unknown node is **404**. A bad scope is **400**.

## Inspect the main editor (zones, not the whole chrome)

`GET /v1/tree?scope=editor_ui` and `show-window-layout` on the main window without a
`zone` are the wrong first step - the editor chrome is huge.

1. `GET /v1/editor-use/zones` - the dock/screen catalogue: `scene`, `import`, `filesystem`,
   `history`, `inspector`, `2d`, `3d`, `script`, `assetlib`, `game`, `output`, `debugger`.
   Each row has `id`, `title`, `class`, `visible`, `path` (the resolved dock node, empty
   when the dock is not currently built).

   The addon accepts and normalises synonyms (`file_system`, `fs`, `files`, `scene_tree`,
   `canvas`, `spatial`, `script_editor`, `asset_lib`, `play`, `log`, `debug`, and the
   `-`/space forms).

2. `POST /v1/editor-use/show-window-layout` `{"zone":"filesystem"}` (a `zone` value
   implies `window_id=main`). An extra window instead uses `{"window_id":"w123"}`.

3. The reply is `layout_id`, `window_id`, `kind`, `title`, `walk`, `from`, `depth`
   (the *effective* value), `depth_requested`, `include_text`, `count`, `truncated`,
   `stopped_by_cap`, a compact YAML-ish `snapshot` string and `elements` keyed by ref.

4. Descend inside that zone with `from` / `depth` / `take` if needed, then press a control.

**Refs are bound to a `layout_id`.** Only one layout is live at a time.

Every `show-window-layout` call mints a new id (`"L1"`, `"L2"`, ...) and replaces the ref
table, so a `press-control` call must pass the `layout_id` returned by the *preceding*
`show-window-layout` for the same window. Without it, with a stale one, or with a different
window you get **409** `stale layout_id; call show-window-layout again` (the reply names the
live id).

An unknown ref is **404**. A ref whose node no longer exists is **409**. Never reuse a ref
across layout calls.

```text
GET  /v1/editor-use/show-window-layout?zone=filesystem      -> layout_id "L7", elements e1..eN
POST /v1/editor-use/press-control {"window_id":"main","ref":"e3","action":"press","layout_id":"L7"}
POST /v1/editor-use/press-control {"window_id":"w123","action":"dismiss"}   # no ref, no layout_id
```

`press-control` details:

- `action` defaults to `press` when `ref` is present. Without `ref`, `action` is required,
  and a **400** lists the valid names: `press`, `set-value`, `toggle`, `dismiss` (case
  insensitive, but the spelling is exact - the addon rejects `set_value`).

- `press` - buttons only. `OptionButton` / `MenuButton` open their popup instead of
  emitting a signal.

  For a toggle-mode button, `press` flips it and the button then emits `pressed`, like a
  real click. A disabled button is **400** `control is disabled`. On anything that is not a
  `BaseButton` you get **400**.

- `toggle` - only a toggle control (`CheckBox`/`CheckButton`, or a toggle-mode button).
  Anything else answers **400** `not a toggle control`.

- `set-value` - needs `value`. Use a number for `Range` (`SpinBox`, `Slider`,
  `EditorSpinSlider`) or a string for `LineEdit` (which emits `text_changed` and
  `text_submitted`, so submit-driven fields actually commit) and `TextEdit`. Anything else
  is **400**.

- `dismiss` - needs neither `ref` nor `layout_id`. It emits the close request of the
  window and, for an `AcceptDialog`, also `canceled`, then hides it. No request can
  dismiss the main editor window (**400**).

- The addon resolves `window_id` as `main` (the alias `editor` works too) or
  `w<instance_id>` as listed by `GET /v1/editor-use/windows`. The window the live layout
  belongs to must match, or you get the same **409** as for a stale id. The addon does not
  accept `zone` here (**400**).

- Compatibility detail: for `press` and `toggle` the endpoint does not use the `value` slot,
  so the addon also accepts a `layout_id` handed over in `value` - prefer the `layout_id`
  key.

- The reply echoes `layout_id`, `ref`, `action`, `role`, `name`, `path`, `visible`,
  `has_window`, `windows` (the extra windows) and, when the control has one, a post-action
  `state` (`{pressed, disabled}` for buttons, `{value}` for ranges) so you can verify that
  the control really changed. A `dismiss` reply carries `dismissed`, `has_window` and
  `windows` but no `ref`, `layout_id` or `state`.

`show-window-layout` details:

- `walk` (alias `walk_type`): `interactable-text` (default, also `interactable_text` /
  `interactabletext`), `interactable` (`interactableonly`, `interactable_only`,
  `interactive`) or `full` (`all`). The addon ignores case and folds `-`/space to `_`.
  `interactable` omits the Label / RichTextLabel text lines.

  The default (`interactable-text`) keeps them, and the addon accepts `full` with the same
  element set in this revision. An unknown walk is **400** and names the three ids.

- `layout_id` is on the allow-list of this route but the endpoint **ignores** it. The
  endpoint produces the value here, and does not consume it, so sending it is harmless. The
  value you carry forward to `press-control` is the one in the reply.

- `include_text` is a **response field only**: it is always `true` here, because the
  allow-list of the HTTP route does not accept an `include_text` key (sending it is a
  **400**) and the endpoint does not forward one. Read the field, do not send it. (It
  exists on the in-process `show_layout()` call, where the default is `true` as well.)

- A failed layout call mints nothing: a bad `walk` (**400**), a missing/unknown `zone`
  (**400**/**404**), a missing `window_id` (**400**) or an unknown `from` (**404**) leave the
  previous `layout_id` live, so a failed re-walk does not invalidate refs you already hold.

- `depth`: `-1` (the default) means "let the bridge choose" - 2 levels below a zone root, 1
  below a `from` node inside a zone, 32 for an extra window. The addon clamps `take` to
  1..80. `truncated` / `stopped_by_cap` mean the walk hit the element cap. The addon bounds
  the heavy work per request, so re-issue with a smaller `from` rather than a huge `depth`.

- `elements[ref]` carries `ref` (`eN`), `role`, `name`, `actions[]`, `path`, `visible`,
  `has_children`, `child_count`. **Use `actions[]`**: it is the per-role list of the
  actions that can succeed.

  `dialog` -> `dismiss`. `checkbox` -> `toggle`, `press`.
  `combobox` -> `press`. `button` -> `press`. `spinbutton`/`slider`/`textbox` ->
  `set-value`. `listbox`/`tree`/`menubar`/`tablist`/`region`/`window` -> none.

  `visible` uses `is_visible_in_tree()`, so a control inside a collapsed dock reads `false`.

- Text lines (`- text "..."` in `snapshot`) never get a ref and only appear in the default
  and `full` walks. `elements` contains ref-bearing role elements only.

- The walk descends into internal children, so the button row of an `AcceptDialog`
  (OK/Cancel/extra actions) is addressable. Press the action you want by its ref instead of
  reaching for desktop automation. The addon skips unnamed scaffolding with no addressable
  descendant.

- `with_windows=1` adds/replaces `has_window` + `windows` (the full window list, main window
  included) in the JSON reply of a 2xx response. The addon accepts the same key on
  `/v1/open-scene`, `/v1/play`, `/v1/play-instance` and `/v1/reload-editor`.

  Without it, a mutating call tells you nothing about dialogs, so ask for it when a modal
  is plausible. `press-control` already reports `has_window` / `windows` in its own payload.

After `trigger-editorfs-scan` on a scene the editor already has open, Godot often raises a
confirmation dialog (the "scene was modified outside Godot" prompt). Godot translates the
title and the buttons into the editor locale, whatever that is, so read them from the
`elements` JSON rather than matching a literal string.

Lay it out and press the reload action (the one that reads from disk) - never the cancel
action. Answering Cancel - including `dismiss` - keeps the in-editor copy and leaves your
file unread, and the next save from the editor overwrites it, so do not dismiss after an
agent-side file change. `press-control` is the supported way to answer in-editor dialogs.
Prefer it over screenshots and desktop computer-use.

`POST /v1/reload-editor` restarts the editor (`save` defaults to `true`, `with_windows`
opt-in). It answers first and then restarts ~50 ms later, so
`{"ok":true,"deferred":true}` is a success.

A save/keep-changes dialog can appear instead. Call `GET /v1/editor-use/windows`, then
decide - do not dismiss blindly. Confirm the new generation with a **newer** `started_unix`.

There is no endpoint that mutates the scene for you (no `add_node`, no `create_script`).
Edit `.tscn` / `.cs` / `.gd` as text, then `POST /v1/trigger-editorfs-scan`.

## Endpoint cheat sheet

`GET /` and `GET /health` answer the same health payload. Both are exempt from
authentication. Parameters in this table are the accepted ones - anything else is a 400.

| Endpoint | Method | Accepted parameters |
| --- | --- | --- |
| `/`, `/health` | GET | none |
| `/v1/tree`, `/v1/tree/query` | GET, POST | `scope`, `from`, `depth`, `skip`, `take`, `order_by`, `select`, `where`, `of_type`, `name_contains` |
| `/v1/node` | GET | `scope`, `path`, `from`, `select`, `properties` |
| `/v1/open-scene` | POST | `path`, `with_windows` |
| `/v1/play` | POST | `target` (`main`\|`current`, default `main`), `with_windows` |
| `/v1/play-instance` | POST | `scene`, `with_windows` |
| `/v1/stop` | POST | none |
| `/v1/screenshot/editor`, `/v1/screenshot/running` | GET | `format`, `max_width`, `png`, `base64` |
| `/v1/errors` | GET | `max_lines`, `filter` |
| `/v1/execute-script` | POST | `source` |
| `/v1/plugins` | GET | none |
| `/v1/reload-plugin` | POST | `plugin`, `plugins`, `all` |
| `/v1/reload-editor` | POST | `save`, `with_windows` |
| `/v1/trigger-editorfs-scan` | POST | none |
| `/v1/foreground-editor` | POST | none |
| `/v1/build-csharp` | GET, POST | `no_incremental` (the POST) |
| `/v1/editor-use/windows` | GET | none |
| `/v1/editor-use/zones` | GET | none |
| `/v1/editor-use/show-window-layout` | GET, POST | `zone`, `window_id`, `from`, `path`, `depth`, `take`, `walk`, `walk_type`, `layout_id`, `with_windows` |
| `/v1/editor-use/press-control` | POST | `window_id`, `ref`, `action`, `value`, `layout_id`, `with_windows` |
| `/v1/deps`, `/v1/dependencies` | GET (`/v1/deps` also POST) | `path`, `uid`, `depth`, `take`, `print`, `refresh` |
| `/v1/uid` | GET | `path` |
| `/v1/path` | GET | `uid` |

Per endpoint:

- **`POST /v1/open-scene`** `{"path":"res://..."}` (a `uid://` id works too). The path must
  resolve to a real `PackedScene`, otherwise **404**.

  The call returns immediately. When unsaved changes exist in the previous scene, the
  editor can then block on a modal save dialog, so ask for `with_windows=1` and check.

- **`POST /v1/play`** `target=main|current` (anything else is **400**). The reply reports
  `accepted` and a `playing` snapshot that can be stale by one frame - `accepted` is the
  real signal. Use `GET /v1/health` (`playing`) or `POST /v1/stop` to observe/finish it.

- **`POST /v1/play-instance`** `{"scene":"res://..."}` spawns a separate process
  (`OS.create_instance`). An empty `scene` falls back to `application/run/main_scene`, and a
  missing/non-scene path is **400**/**404**. The reply has `pid` and `started_unix`.
  `GET /v1/health` reports `instance_pid` / `instance_running`.

- **`POST /v1/stop`** stops an in-editor play and kills the spawned instance. The reply says
  which of the two actually happened.

- **`GET /v1/screenshot/editor`** captures the editor UI.
  **`GET /v1/screenshot/running`** captures the in-editor Play viewport only and answers
  **400** when the editor is not playing or when the embedded game viewport does not exist
  on this Godot version (Godot 4.7 renders the running game without a SubViewport). Thus
  nothing can capture an instance launched with `play-instance`.

  - `format=png|base64|json` (`jpeg`/`jpg` is **400**), `png=1`, `base64=1`, `max_width`
    (0 = native, otherwise the addon clamps it to 16..8192).

  - With nothing explicit you get JSON with `base64`. `format=png`, `png=1` or an
    `Accept: image/png` header returns the raw PNG body (`Content-Type: image/png`) instead.

  - JSON fields: `kind` (`editor`|`running`), `width`, `height` (post-downscale), `mime`,
    `bytes`, `format` (`png`, `base64`, `png+base64`), `base64`, `truncated`. Above 8 MiB
    the addon refuses the capture with **413** and a hint to pass `max_width`.

- **`GET /v1/errors`** `max_lines` (default 200, the addon clamps it to 1..2000) and
  `filter=all|error|warning|script|shader|message`. There is **no log file to tail**: the
  addon installs a `Logger` and this endpoint reads that in-editor ring, so
  `source: "logger"` and `available` tell you whether the addon attached it.

  The reply has `lines` (oldest first, each with `seq`, `unix_ms`, `text`, `type`, `self`,
  and for script errors `func` / `file` / `line` / `backtraces`), `returned`, `matched`,
  `total`, `dropped`, `truncated`, `capacity`.

  `filter=error` means the `Logger` logged the entry as an error. `message` means it did
  not, and `script`/`shader` match the error type. The `self` flag marks the request log
  lines of this bridge.

- **`POST /v1/execute-script`** `{"source":"..."}`. The script must be
  `extends RefCounted` (or nothing) and define `func run(plugin)` returning a JSON-able
  value, which comes back as `result`.

- **`GET /v1/plugins`** lists `res://addons/*` folders: `plugins[{id, enabled, name,
  description}]`, `returned` and `self` (the folder id of this addon).

- **`POST /v1/reload-plugin`** `{"plugin":"FolderName"}` - also accepts `plugins: [...]`,
  `all: true`, `plugin: "*"`, and the literal `self`/`this` for this addon. A disabled or
  unknown plugin is an error (**400**).

  The addon cycles other GDScript plugins in this process (`reloaded`). The addon defers
  itself by ~50 ms (`deferred`, `deferred_sec`), so the HTTP reply arrives before
  the restart.

  After the restart, wait for the discovery file and a **newer** `started_unix`. C# plugins only
  enter/exit (`csharp_present`), and a plugin reload never rebuilds the assembly. (The
  deferred `note` text can still name an old address file. The file is
  `gd-editor-bridge.json`.)

- **`POST /v1/reload-editor`** `{"save":true}` is `EditorInterface.restart_editor` - the
  same thing as *Project > Reload Current Project*. See the dialog and `started_unix` rules
  above. Do not call it for a plain `succeeded` build.

- **`POST /v1/trigger-editorfs-scan`** - `EditorFileSystem.scan()` only. Reply:
  `scanning`, `importing`, `progress`.

- **`POST /v1/foreground-editor`** - moves the editor window to the front
  (`window_move_to_foreground`). It does not open, load or reload anything.

- **`GET /v1/build-csharp`** - the snapshot (see the build section). **`POST`** starts a
  build (`no_incremental`), returns `status: "running"` with `pid`, `csproj`, `assembly`,
  `dll_path`, `log_path`, or **409** `busy`, or **400** when this project has no resolvable
  C# project / `build/enabled` is false.

- **`GET /v1/editor-use/windows`** - `has_window`, `window_id` (`"main"`), `count`,
  `extra_count` and `windows[]` rows `{id, instance_id, kind, title, class, extra}` where
  `kind` is one of `editor`, `file`, `confirmation`, `accept`, `window`. The reply includes
  the main editor window (`extra: false`). Extra windows have ids like `w<digits>`.

- **`GET /v1/editor-use/zones`** - `window_id: "main"`, `count`, `zones[]`.

- **`GET|POST /v1/deps`** (and `GET /v1/dependencies`) - `path` or `uid` (one root),
  `depth` (default 1, max 4), `take` (default 80, max 200), `print` (**default true**: the
  addon writes the human-readable graph to the Output dock, pass `print=0` to skip it),
  `refresh` (force a reverse-index rebuild).

  Reply: `path`, `uid`, `type`, `depth`, `take`, `referencing[]`, `referenced_by[]`,
  `graph`, `scanned`, `truncated`, `referencing_truncated`, `referenced_by_truncated`,
  `depth_limited`, `index_built_at`, `index_age_ms`, `index_cached`. A batch form (`paths`)
  exists inside the addon but is not reachable over HTTP.

- **`GET /v1/uid?path=res://...`** / **`GET /v1/path?uid=uid://...`** - one-hop conversion.
  An unknown path or id is **404**.

Shared status codes: `400` bad/unknown parameter, invalid JSON body, or a failed action with
no more specific code. `401` missing token. `403` Host/Origin/token refusal. `404` unknown
path, node, scene, window, plugin, uid or ref. `405` known path, wrong method (plus an
`Allow` header). `408` idle timeout. `409` busy / stale `layout_id`.

`411` POST without `Content-Length`. `413` request body or screenshot too large. `415`
non-JSON content type. `500` a handler that produced no response. `503` too many concurrent
clients (`Retry-After: 1`).

## Additional resources

- Discovery contract: `user://gd-editor-bridge.json`, mirrored at
  `res://.godot/gd-editor-bridge.json`
- C# build helper (PowerShell host): [`scripts/build-csharp.ps1`](scripts/build-csharp.ps1)
- C# build helper (Git Bash host, pure bash + `curl.exe`, no python):
  [`scripts/build-csharp.sh`](scripts/build-csharp.sh)
- Git Bash HTTP helper library (source it, no python, no jq):
  [`scripts/gd-editor-bridge-http.sh`](scripts/gd-editor-bridge-http.sh)

The whole `agent/` folder carries a `.gdignore`, so the editor never scans these scripts.
