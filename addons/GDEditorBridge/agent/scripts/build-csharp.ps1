# build-csharp.ps1 - Windows PowerShell 5.1 side of the C# build helper (twin of build-csharp.sh).
#
# Starts (or attaches to) POST /v1/build-csharp, then GET-loops in this process until the
# job reaches a terminal status, prints the snapshot JSON and exits 0 only for `succeeded`.
# One blocking command - do NOT wrap this in a blind sleep.
#
# Invoke-RestMethod, never curl and never Invoke-WebRequest: in PowerShell `curl` IS an alias
# of Invoke-WebRequest, whose parameter set is different (`-sS` does not exist), for which `-d`
# is not a body argument, and which makes you hand it JSON through the PowerShell parser (an
# unquoted literal is split at the braces, `@{...}` is not JSON). Invoke-RestMethod takes a
# real hashtable plus ConvertTo-Json, so the body is always valid JSON.
#
# This file is pure ASCII on purpose: Windows PowerShell 5.1 reads a BOM-less script as ANSI,
# so a non-ASCII character (an em dash, a curly quote) would corrupt the file at parse time.
#
# The project and the auth token are resolved by this script itself, so it runs from anywhere
# and works with gd_editor_bridge/auth_token set.
#
# Usage (PowerShell, any directory):
#   .\addons\GDEditorBridge\agent\scripts\build-csharp.ps1
#   .\addons\GDEditorBridge\agent\scripts\build-csharp.ps1 -NoIncremental
#   .\addons\GDEditorBridge\agent\scripts\build-csharp.ps1 -StatusOnly
#   .\addons\GDEditorBridge\agent\scripts\build-csharp.ps1 -TimeoutSeconds 600 -PollSeconds 1

[CmdletBinding()]
param(
    [switch] $NoIncremental,
    [switch] $StatusOnly,
    [int] $PollSeconds = 1,
    [int] $TimeoutSeconds = 360
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# --- project root and discovery file -----------------------------------------

function Get-ProjectRoot {
    # Walk up from this script: the addon lives at <root>\addons\<name>\agent\scripts, so three
    # levels up is the project root even when the addon was copied into another project.
    $dir = $PSScriptRoot
    while ($dir) {
        if ((Test-Path -LiteralPath (Join-Path $dir 'project.godot')) -or
            (Test-Path -LiteralPath (Join-Path $dir '.godot'))) {
            return $dir
        }
        $parent = Split-Path -Parent $dir
        if (-not $parent -or $parent -eq $dir) { break }
        $dir = $parent
    }
    throw 'No Godot project found above this script (no project.godot).'
}

function Get-DiscoveryPath {
    param([string] $ProjectRoot)
    if ($env:GD_EDITOR_BRIDGE_DISCOVERY -and (Test-Path -LiteralPath $env:GD_EDITOR_BRIDGE_DISCOVERY)) {
        return $env:GD_EDITOR_BRIDGE_DISCOVERY
    }
    # The res:// mirror the plugin writes: deterministic inside the project.
    $mirror = Join-Path $ProjectRoot '.godot/gd-editor-bridge.json'
    if (Test-Path -LiteralPath $mirror) { return $mirror }
    # user:// is the primary location, under a folder named after application/config/name.
    # Best effort: only used when the mirror is missing.
    $name = ''
    $godot = Join-Path $ProjectRoot 'project.godot'
    if (Test-Path -LiteralPath $godot) {
        foreach ($line in Get-Content -LiteralPath $godot) {
            if ($line -match '^\s*config/name\s*=\s*"(.*)"') { $name = $Matches[1]; break }
        }
    }
    if ($name) {
        $user = Join-Path $env:APPDATA "Godot/app_userdata/$name/gd-editor-bridge.json"
        if (Test-Path -LiteralPath $user) { return $user }
    }
    throw "No discovery file: looked at $mirror. Open this project in the Godot editor (the toolbar shows HTTP :port)."
}

# --- HTTP ---------------------------------------------------------------------

function Get-Json([string] $Uri) {
    # A failed C# build answers HTTP 400 with the snapshot as its body (a terminal failure must
    # not be able to look like a success) and Invoke-RestMethod throws on 4xx, so the body is
    # recovered from the error instead of being treated as fatal.
    try {
        return Invoke-RestMethod -Uri $Uri -Method Get -Headers $auth
    }
    catch {
        $details = $_.ErrorDetails
        if ($details -and $details.Message) {
            try { return ($details.Message | ConvertFrom-Json) } catch { }
        }
        throw
    }
}

function Post-Json([string] $Uri, [hashtable] $Body) {
    $payload = $Body | ConvertTo-Json -Compress
    try {
        return Invoke-RestMethod -Uri $Uri -Method Post -Headers $auth -ContentType 'application/json; charset=utf-8' -Body $payload
    }
    catch {
        $response = $_.Exception.Response
        $code = if ($response) { [int] $response.StatusCode } else { 0 }
        if ($code -ne 409 -and $code -ne 400) { throw }
        # 409 = a build is already running (attach to it). 400 = this project has no resolvable
        # C# project, or gd_editor_bridge/build/enabled is false. Both fall through to the GET
        # loop below; the body is reported only if that loop finds an idle job.
        $script:postError = "POST /v1/build-csharp answered HTTP $code"
        $details = $_.ErrorDetails
        if ($details -and $details.Message) { $script:postError += ': ' + $details.Message.Trim() }
        return $null
    }
}

function Write-JobJson($Job) {
    $Job | ConvertTo-Json -Depth 8
}

# --- main --------------------------------------------------------------------

$script:postError = ''
$projectRoot = Get-ProjectRoot
$discoveryPath = Get-DiscoveryPath $projectRoot
$discovery = Get-Content -Raw -LiteralPath $discoveryPath | ConvertFrom-Json

$base = [string] $discovery.url
if ($base -notmatch '^https?://[^/]+:\d+$') {
    throw "The discovery file does not carry a usable url: '$base'"
}
# Optional authentication: every path except "/" and "/health" needs the token in the header
# named by gd_editor_bridge/auth_header. The discovery file carries both.
$auth = @{}
if ($discovery.auth.required) {
    $auth[[string] $discovery.auth.header] = [string] $discovery.auth.token
}

$health = Get-Json "$base/health"
if (-not $health.ok) {
    throw "GET $base/health did not answer ok:true."
}

if (-not $StatusOnly) {
    $null = Post-Json "$base/v1/build-csharp" @{ no_incremental = [bool] $NoIncremental }
}

$deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
$job = $null
$status = ''
do {
    $job = Get-Json "$base/v1/build-csharp"
    $status = [string] $job.status
    if ($status -ne 'running' -and $status -ne '') {
        break
    }
    if ([DateTime]::UtcNow -ge $deadline) {
        Write-JobJson $job
        throw "GET /v1/build-csharp still status=$status after ${TimeoutSeconds}s. This is the HTTP job, not a blind sleep."
    }
    Start-Sleep -Seconds $PollSeconds
} while ($true)

Write-JobJson $job

if ($StatusOnly) { exit 0 }

switch ($status) {
    'succeeded' { exit 0 }
    'idle' {
        $message = 'GET /v1/build-csharp still reports idle, so no job was accepted. Check gd_editor_bridge/build/enabled and gd_editor_bridge/build/csproj.'
        if ($script:postError) { $message += " The POST reply was: $script:postError" }
        throw $message
    }
    'cancelled' {
        throw 'The C# build was cancelled (plugin disabled or editor closed); the snapshot above is not a build result.'
    }
    default {
        # ${status} with braces: "$status:" would parse as a scoped variable reference.
        throw "C# build status=${status}. Read errors, tail and log_path in the snapshot above."
    }
}
