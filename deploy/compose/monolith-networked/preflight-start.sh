#!/bin/sh
set -eu
if [ "${1:-}" = --help ] || [ "${1:-}" = -h ]; then
    cat <<'HELP'
Usage: preflight-start.sh IMAGE-TAG-OR-DIGEST [DEADLINE-SECONDS [--then-live]]
Start a locally installed release on isolated overlays. Default deadline: 240s.
Then start the live release on the same overlays, and read back a card that the
new release wrote and the number of workspaces and projects. The deadline applies
to each start.
Print the results and their elapsed seconds after cleanup, the last line for the
new release. The exit status describes only the new release.
--then-live also fails, with result=no-way-back, if the live release did not pass.
STUDIO_STACK_DIR selects the installed Compose directory (default: beside this tool).
STUDIO_COPY_STATE_DIR selects private scratch storage (default: /var/lib/agent-studio-copies).
HELP
    exit 0
fi
if [ "$#" -lt 1 ] || [ "$#" -gt 3 ]; then
    echo 'See preflight-start.sh --help' >&2
    echo 'result=unhealthy seconds=0'
    exit 2
fi
if [ "$(id -u)" != 0 ]; then
    echo 'Root is required for overlay mounts.' >&2
    echo 'result=unhealthy seconds=0'
    exit 2
fi
umask 077
exec python3 -I "$(dirname "$0")/studio-copy.py" preflight "$1" "${2-240}" ${3+"$3"}
