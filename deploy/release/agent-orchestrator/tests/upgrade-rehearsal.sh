#!/bin/sh
# AGT-2947 installation upgrade and rollback rehearsals (Dossier AGT-W63 D6,
# A7/B7/C8) against the real update-docker.sh and rollback-docker.sh, using
# tests/fake-control-plane.sh for Compose, Docker and the Task Server. Needs
# a POSIX shell and jq. Prints one "ok"/"FAIL" line per check and exits
# non-zero on any failure.
set -u

HERE=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
SCRIPTS=$(dirname "$HERE")
command -v jq >/dev/null 2>&1 || { echo "skip: jq is required"; exit 77; }

# Keep calendar formatting/parsing on the real date utility; only +%s is virtual.
REHEARSAL_DATE_BIN=$(command -v date)
export REHEARSAL_DATE_BIN

failures=0
check()
{
    name=$1; shift
    if "$@"; then echo "ok   $name"; else echo "FAIL $name"; failures=$((failures + 1)); fi
}
m() { jq -r "$1" "$SIM/config/installation-manifest.json"; }
eq() { [ "$1" = "$2" ] || { echo "     expected '$2', got '$1'" >&2; return 1; }; }

# setup <active-version> <versions...> ; each version is "tag:schema:min:max[:fail]"
trap '[ -n "${SIM:-}" ] && rm -rf "$SIM"' EXIT
setup()
{
    [ -n "${SIM:-}" ] && rm -rf "$SIM"
    SIM=$(mktemp -d)
    export SIM
    mkdir -p "$SIM/bin" "$SIM/images" "$SIM/versions" "$SIM/config" "$SIM/compose"
    "$REHEARSAL_DATE_BIN" +%s >"$SIM/clock"
    for role in compose docker curl date sleep; do ln -s "$HERE/fake-control-plane.sh" "$SIM/bin/$role"; done
    active=$1; shift
    for v in "$@"; do
        echo "$v" | awk -F: '{print $2, $3, $4, $5}' >"$SIM/versions/${v%%:*}"
    done
    echo "$active" >"$SIM/running"
    touch "$SIM/images/$active"
    awk '{print $1}' "$SIM/versions/$active" >"$SIM/store-schema"
    echo Normal >"$SIM/mode"
    echo 0 >"$SIM/active-runs"
    echo token >"$SIM/token"
    echo '[]' >"$SIM/hosts.json"
    printf 'CONTROL_PLANE_VERSION=%s\nCONTROL_PLANE_DOMAIN=cp.test\n' "$active" >"$SIM/config/docker.env"
    export AGENT_ORCHESTRATOR_SKIP_ROOT_CHECK=1 AGENT_ORCHESTRATOR_CONFIG_ROOT="$SIM/config" \
        AGENT_ORCHESTRATOR_COMPOSE_ROOT="$SIM/compose" COMPOSE_BIN="$SIM/bin/compose" \
        DOCKER_BIN="$SIM/bin/docker" READY_TIMEOUT_SECONDS=2 DRAIN_TIMEOUT_SECONDS=20
    unset AGENT_ORCHESTRATOR_CANARY_COMMAND AGENT_ORCHESTRATOR_KEEP_EXTRA_RELEASES
}
update() { PATH="$SIM/bin:$PATH" sh "$SCRIPTS/update-docker.sh" "$@" >>"$SIM/log" 2>&1; }
rollback() { PATH="$SIM/bin:$PATH" sh "$SCRIPTS/rollback-docker.sh" "$@" >>"$SIM/log" 2>&1; }
env_version() { sed -n 's/^CONTROL_PLANE_VERSION=//p' "$SIM/config/docker.env"; }
host_json()
{
    printf '{"hostId":"%s","runnerVersion":"r","protocolVersion":%s,"status":"active","lastSeenAt":"%s"}' "$1" "$2" "$3"
}
recent() { date -u +%Y-%m-%dT%H:%M:%S.1234567Z; }
image_row() { printf '2026-12-%s 00:00:00 +0000 UTC\t%s\t%s\tsha256:%s\n' "$1" "$2" "$3" "$4"; }
removal_attempts() { if [ -f "$SIM/removal-attempts" ]; then cat "$SIM/removal-attempts"; fi; }

echo "# N-1 to N upgrade with active-run drain and canary"
setup 1.0.0 1.0.0:24:1:2 1.1.0:24:1:2
echo 3 >"$SIM/active-runs"
AGENT_ORCHESTRATOR_CANARY_COMMAND=true; export AGENT_ORCHESTRATOR_CANARY_COMMAND
drain_started=$(cat "$SIM/clock")
check "update exits 0" update 1.1.0
check "drain advances three two-second poll intervals" eq "$(( $(cat "$SIM/clock") - drain_started ))" 6
check "outcome succeeded" eq "$(m .progress.outcome)" succeeded
check "observed version is N" eq "$(m .observed.version)" 1.1.0
check "observed authority digest is the running N image" eq "$(m '.observed.components[0].imageDigest')" "registry.example/agent@sha256:digest-1.1.0"
check "final runtime mode Normal" eq "$(m .observed.runtimeMode)" Normal
check "prior release retained" eq "$(m .prior.version)" 1.0.0
check "verified backup recorded" eq "$(m .backup.verified)" true
check "drain waited for active runs" eq "$(cat "$SIM/active-runs")" 0
check "manifest parses as schema 1" eq "$(m .schemaVersion)" 1

echo "# drain is bounded"
setup 1.0.0 1.0.0:24:1:2 1.1.0:24:1:2
echo 5 >"$SIM/active-runs"; touch "$SIM/runs-never-settle"
DRAIN_TIMEOUT_SECONDS=1; export DRAIN_TIMEOUT_SECONDS
drain_started=$(cat "$SIM/clock")
check "update refuses after the drain bound" eval '! update 1.1.0'
check "bounded drain stops at its first expired poll" eq "$(( $(cat "$SIM/clock") - drain_started ))" 2
check "version unchanged" eq "$(env_version)" 1.0.0
check "admission restored" eq "$(cat "$SIM/mode")" Normal
check "no container switched" eq "$(cat "$SIM/events" 2>/dev/null)" ""

echo "# health alone is not success"
setup 1.0.0 1.0.0:24:1:2 1.1.0:24:1:2
api=ghcr.io/agent-orc/agent-studio-api
web=ghcr.io/agent-orc/agent-studio-web
engine=ghcr.io/agent-orc/agent-studio-orchestrator-engine
{
    image_row 02 "$api" 1.0.0 rollback
    image_row 03 "$api" 1.1.0 active
    image_row 09 "$engine" v0.9.0 newest
    image_row 05 "$api" v0.9.0 newest-api
    image_row 07 "$web" sha-abcdef0 second
    image_row 06 "$web" sha-bad0000 removal-error
    image_row 05 "$engine" v0.8.0 old
    image_row 04 "$api" v0.7.0 used
    image_row 01 "$web" v0.6.0 oldest
    image_row 09 caddy v0.9.1 other
    image_row 01 "${api}-canary" v0.9.2 other-canary
    image_row 01 "$api" latest mutable
} >"$SIM/image-inventory"
echo sha256:used >"$SIM/container-images"
check "update without canary exits 0" update 1.1.0
check "outcome awaiting-canary" eq "$(m .progress.outcome)" awaiting-canary
check "cleanup waits for a successful canary" eq "$(removal_attempts)" ""
AGENT_ORCHESTRATOR_CANARY_COMMAND=true; export AGENT_ORCHESTRATOR_CANARY_COMMAND
check "rerun with canary completes" update 1.1.0
check "outcome succeeded after canary" eq "$(m .progress.outcome)" succeeded
check "only one backup taken" eq "$(cat "$SIM/backup-count")" 1
check "cleanup keeps active, rollback, two newest tags and stopped-container images" \
    eq "$(removal_attempts)" "$(printf '%s\n' "$web:sha-bad0000" "$engine:v0.8.0" "$web:v0.6.0")"
check "removal failure is logged" grep -q "Could not remove release image $web:sha-bad0000" "$SIM/log"

echo "# rollback shares cleanup and can keep zero extra releases"
AGENT_ORCHESTRATOR_KEEP_EXTRA_RELEASES=0; export AGENT_ORCHESTRATOR_KEEP_EXTRA_RELEASES
image_row 09 "$web" v0.9.0 newest >"$SIM/image-inventory"
image_row 03 "$engine" 1.1.0 prior >>"$SIM/image-inventory"
image_row 02 "$engine" 1.0.0 active >>"$SIM/image-inventory"
rm -f "$SIM/removal-attempts"
check "rollback with zero extras exits 0" rollback
check "rollback cleanup removes the extra release" eq "$(removal_attempts)" "$web:v0.9.0"

echo "# cleanup fails closed when container usage cannot be read"
touch "$SIM/container-inventory-error"
rm -f "$SIM/removal-attempts"
check "update still succeeds" update 1.1.0
check "cleanup skips removal without container inventory" eq "$(removal_attempts)" ""
check "container inventory failure is logged" grep -q "Could not list containers" "$SIM/log"

echo "# invalid retention setting skips cleanup"
rm "$SIM/container-inventory-error"
AGENT_ORCHESTRATOR_KEEP_EXTRA_RELEASES=-1
check "rollback with invalid setting still succeeds" rollback
check "invalid setting causes no removals" eq "$(removal_attempts)" ""
check "invalid setting is logged" grep -q "must be a non-negative integer" "$SIM/log"

echo "# candidate boot failure"
setup 1.0.0 1.0.0:24:1:2 1.1.0:24:1:2:fail
check "update fails" eval '! update 1.1.0'
check "outcome rolled-back" eq "$(m .progress.outcome)" rolled-back
check "prior version restored" eq "$(env_version)" 1.0.0
check "prior version running" eq "$(cat "$SIM/running")" 1.0.0
check "admission resumed on prior" eq "$(cat "$SIM/mode")" Normal

echo "# candidate fails after a schema change"
setup 1.0.0 1.0.0:24:1:2 1.1.0:25:1:2
AGENT_ORCHESTRATOR_CANARY_COMMAND=false; export AGENT_ORCHESTRATOR_CANARY_COMMAND
check "update fails" eval '! update 1.1.0'
check "outcome awaiting-restore" eq "$(m .progress.outcome)" awaiting-restore
check "no downgrade attempted" eq "$(grep -c 'up 1.0.0' "$SIM/events")" 0
check "installation in Maintenance" eq "$(cat "$SIM/mode")" Maintenance
check "restore names the verified backup" eval 'm .progress.reason | grep -q bk-1'

echo "# interrupted upgrade resumes"
setup 1.0.0 1.0.0:24:1:2 1.1.0:24:1:2
AGENT_ORCHESTRATOR_CANARY_COMMAND=true; export AGENT_ORCHESTRATOR_CANARY_COMMAND
touch "$SIM/interrupt-after-up"
check "first run is interrupted" eval '! update 1.1.0'
check "manifest stays in-progress" eq "$(m .progress.outcome)" in-progress
check "a different target is refused while in progress" eval '! update 1.2.0'
check "rerun resumes" update 1.1.0
check "outcome succeeded" eq "$(m .progress.outcome)" succeeded
check "prior is the pre-upgrade release" eq "$(m .prior.version)" 1.0.0
check "resume did not take a second backup" eq "$(cat "$SIM/backup-count")" 1

echo "# offline host stays pending"
setup 1.0.0 1.0.0:24:1:2 1.1.0:24:2:3
printf '[%s,%s]' "$(host_json h-online 2 "$(recent)")" "$(host_json h-offline 1 2026-01-01T00:00:00Z)" >"$SIM/hosts.json"
check "update exits 0" update 1.1.0
check "online host current" eq "$(m '.hosts[] | select(.hostId=="h-online") | .state')" current
check "offline host recorded" eq "$(m '.hosts[] | select(.hostId=="h-offline") | .online')" false
check "offline N-1 host stays pending" eq "$(m '.hosts[] | select(.hostId=="h-offline") | .state')" pending

echo "# incompatible protocol"
setup 1.0.0 1.0.0:24:1:2 1.1.0:24:3:3
printf '[%s]' "$(host_json h-online 2 "$(recent)")" >"$SIM/hosts.json"
check "update fails" eval '! update 1.1.0'
check "outcome rolled-back" eq "$(m .progress.outcome)" rolled-back
check "reason names the protocol" eval 'm .progress.reason | grep -q protocol'
check "prior running" eq "$(cat "$SIM/running")" 1.0.0

echo "# rollback rehearsal"
setup 1.0.0 1.0.0:24:1:2 1.1.0:24:1:2
check "update exits 0" update 1.1.0
check "rollback exits 0" rollback
check "rollback outcome succeeded" eq "$(m .progress.outcome)" succeeded
check "rollback operation recorded" eq "$(m .progress.operation)" rollback
check "observed version is N-1" eq "$(m .observed.version)" 1.0.0
check "new prior is N" eq "$(m .prior.version)" 1.1.0
check "rollback took a verified backup" eq "$(m .backup.verified)" true

if [ -n "${REHEARSAL_MANIFEST_OUT:-}" ]; then
    printf '[%s]' "$(host_json h-offline 1 2026-01-01T00:00:00Z)" >"$SIM/hosts.json"
    update 1.1.0 >/dev/null 2>&1 || true
    cp "$SIM/config/installation-manifest.json" "$REHEARSAL_MANIFEST_OUT"
fi

echo "# rollback refused after a schema change"
setup 1.0.0 1.0.0:24:1:2 1.1.0:25:1:2
check "update exits 0" update 1.1.0
check "rollback refuses" eval '! rollback'
check "refusal names the schema" eval 'grep -q "store schema is 25" "$SIM/log"'
check "version unchanged" eq "$(env_version)" 1.1.0
check "explicit unrecorded target refused" eval '! rollback 0.9.0'

[ "$failures" -eq 0 ] && echo "all rehearsals passed" || echo "$failures check(s) failed"
[ "$failures" -eq 0 ]
