#!/usr/bin/env bash
# build-csharp.sh - Git Bash side of the C# build helper (twin of build-csharp.ps1).
#
# Starts (or attaches to) POST /v1/build-csharp, then GET-loops in this process
# until the job reaches a terminal status, prints the snapshot JSON and exits 0
# only for `succeeded`. One blocking command - do NOT wrap this in a blind sleep,
# a background poll or "check again next turn".
#
# Pure bash + curl.exe (see gd-editor-bridge-http.sh). No python, no jq. The
# project and the auth token are resolved by the sourced helper, so this runs from
# anywhere and works with gd_editor_bridge/auth_token set.
#
# Usage (Git Bash, any directory):
#   bash addons/GDEditorBridge/agent/scripts/build-csharp.sh
#   bash addons/GDEditorBridge/agent/scripts/build-csharp.sh -NoIncremental
#   bash addons/GDEditorBridge/agent/scripts/build-csharp.sh -StatusOnly
#   bash addons/GDEditorBridge/agent/scripts/build-csharp.sh -TimeoutSeconds 600 -PollSeconds 1

set -euo pipefail

_script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=gd-editor-bridge-http.sh
. "$_script_dir/gd-editor-bridge-http.sh"

STATUS_ONLY=""
NO_INCREMENTAL="false"
POLL_SECONDS=1
TIMEOUT_SECONDS=360

while [ $# -gt 0 ]; do
    case "$1" in
        -NoIncremental) NO_INCREMENTAL="true" ;;
        -StatusOnly)    STATUS_ONLY="1" ;;
        -PollSeconds)
            [ $# -ge 2 ] || { echo "-PollSeconds needs a value" >&2; exit 2; }
            POLL_SECONDS="$2"; shift ;;
        -TimeoutSeconds)
            [ $# -ge 2 ] || { echo "-TimeoutSeconds needs a value" >&2; exit 2; }
            TIMEOUT_SECONDS="$2"; shift ;;
        *) echo "Unknown arg: $1" >&2; exit 2 ;;
    esac
    shift
done

base="$(gdbe_base)" || exit 1
health="$(gdbe_health)"
if [ "$(gdbe_bool "$health" ok)" != "true" ]; then
    echo "GET $base/health did not answer ok:true (a stale discovery file?):" >&2
    printf '%s\n' "$health" >&2
    exit 1
fi

post_body=""
if [ -z "$STATUS_ONLY" ]; then
    # curl.exe returns 0 on HTTP 4xx as well, so a 409 busy (a job is already
    # running) and a 400 (no C# project resolved, or build/enabled is false) both
    # fall through to the GET loop instead of aborting here. The body is kept so it
    # can be reported when the loop finds no job at all.
    post_body="$(gdbe_post /v1/build-csharp "{\"no_incremental\":$NO_INCREMENTAL}" || true)"
fi

deadline=$(( $(date +%s) + TIMEOUT_SECONDS ))
job=""
status=""
while :; do
    # A failed build answers HTTP 400 with the snapshot as the body; curl.exe
    # prints it anyway, so only the JSON matters here.
    job="$(gdbe_get /v1/build-csharp)"
    status="$(gdbe_str "$job" status)"
    if [ -n "$status" ] && [ "$status" != "running" ]; then
        break
    fi
    if [ "$(date +%s)" -ge "$deadline" ]; then
        printf '%s\n' "$job"
        echo "GET /v1/build-csharp still status=$status after ${TIMEOUT_SECONDS}s. This is the HTTP job, not a shell sleep." >&2
        exit 1
    fi
    sleep "$POLL_SECONDS"
done

printf '%s\n' "$job"

if [ -n "$STATUS_ONLY" ]; then
    exit 0
fi

case "$status" in
    succeeded)
        exit 0
        ;;
    idle)
        {
            echo "GET /v1/build-csharp still reports idle, so no job was accepted."
            if [ -n "$post_body" ]; then
                echo "POST /v1/build-csharp answered:"
                printf '%s\n' "$post_body"
            fi
            echo "Check gd_editor_bridge/build/enabled and gd_editor_bridge/build/csproj."
        } >&2
        exit 1
        ;;
    cancelled)
        echo "The C# build was cancelled (plugin disabled or editor closed); the snapshot above is not a build result." >&2
        exit 1
        ;;
    *)
        echo "C# build status=$status: read errors, tail and log_path in the snapshot above." >&2
        exit 1
        ;;
esac
