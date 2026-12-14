#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
scratch="$(mktemp -d)"
trap 'rm -rf "$scratch"' EXIT
export FAKE_LOG="$scratch/actions.log"
export FAKE_BLOCKED=0
export FAKE_BAD_PLAN=0
export FAKE_BUSY_REVIEW=0
export FAKE_RUNNING_GATE=0
export FAKE_LEGACY_SNAPSHOT=0
# AGT-3647: how many host_status reads still report a running review.
export FAKE_REVIEW_RUNNING_READS=0
export FAKE_STATUS_COUNT="$scratch/status-count"
export FAKE_SWITCH_WINDOW_ONCE="$scratch/switch-window-once"
# AGT-4548: while this file exists the public availability probe fails.
export FAKE_EDGE_DOWN="$scratch/edge-down"
export FAKE_SWITCH_GAP=0
commit="$(printf 'a%.0s' {1..40})"
export FAKE_PREVIOUS="$(printf 'c%.0s' {1..40})"
export FAKE_HEALTH=candidate FAKE_ROLLBACK_OWNED=1
export FAKE_FIXTURE="$root/tests/deploy-64.json"

cat >"$scratch/fake-host.sh" <<'FAKE'
#!/usr/bin/env bash
set -euo pipefail
action="$1"
shift
printf '%s\n' "$action" >>"$FAKE_LOG"
digest="$(printf 'b%.0s' {1..64})"
case "$action" in
  build:api|build:web|build:engine)
    name="${action#build:}"
    printf '{"commit":"%s","ref":"registry.example/%s@sha256:%s","sha256":"%s"}\n' "$1" "$name" "$digest" "$digest" ;;
  build:agent_host|build:gate_worker)
    printf '{"commit":"%s","ref":"/release/%s-%s","sha256":"%s"}\n' "$1" "${action#build:}" "$1" "$digest" ;;
  snapshot:server)
    if [[ "$FAKE_LEGACY_SNAPSHOT" == 1 ]]; then
      printf '{"value":{"commit":"%s","switchOwner":null,"apiImage":"old-api:tag","webImage":"old-web:tag","apiDigest":"%s","webDigest":"%s","apiImageId":"sha256:%s","webImageId":"sha256:%s","gateSshHost":null,"workerPath":null}}\n' "$FAKE_PREVIOUS" "$digest" "$digest" "$digest" "$digest"
    else
      printf '{"value":{"commit":"%s","switchOwner":null,"apiImage":"old-api:tag","webImage":"old-web:tag","apiDigest":"%s","webDigest":"%s","apiImageId":"sha256:%s","webImageId":"sha256:%s","gateSshHost":"old-gate","workerPath":"old-worker"}}\n' "$FAKE_PREVIOUS" "$digest" "$digest" "$digest" "$digest"
    fi ;;
  snapshot:gate) printf '{"value":{"workerPath":"old-worker"}}\n' ;;
  snapshot:engine) printf '{"value":{"engineVersion":"old-engine"}}\n' ;;
  snapshot:coding) printf '{"value":{"agentHostRelease":"old-agent"}}\n' ;;
  snapshot:review) printf '{"value":{"agentHostRelease":"old-agent","image":"old-review"}}\n' ;;
  prepare_images)
    if [[ "${FAKE_MISSING_IMAGE:-}" == "$1" ]]; then
      printf '{"error":"internal artifact unavailable: registry.example/%s@sha256:%s; check registry identity and digest replication"}\n' "$1" "$digest"
      exit 1
    fi
    [[ "$2" == *"registry.example/"*"@sha256:$digest"* ]]
    printf '{"prepared":true}\n' ;;
  preflight)
    if [[ "$FAKE_BLOCKED" == 1 ]]; then
      printf '{"allowed":false,"blockers":[{"code":"pending-push"}]}\n'
      exit 8
    else
      printf '{"allowed":true,"blockers":[],"checkedAtUtc":"%s","facts":{"pendingPushes":[],"activeCommits":[],"flights":[]}}\n' "$(date -u +%FT%TZ)"
    fi ;;
  work_state)
    if [[ "$FAKE_RUNNING_GATE" == 1 ]]; then
      printf '{"formedBatches":[],"pendingPushes":[],"runningGates":["active"],"checkedAtUtc":"%s"}\n' "$(date -u +%FT%TZ)"
    else
      printf '{"formedBatches":[],"pendingPushes":[],"runningGates":[],"checkedAtUtc":"%s"}\n' "$(date -u +%FT%TZ)"
    fi ;;
  gate_publish) printf '{"commit":"%s","artifactRef":"/release/gate_worker-%s","release":"%s","workerPath":"/gate/releases/%s/OrchestratorApi.dll"}\n' "$1" "$1" "$1" "$1" ;;
  integration_switch_window)
    [[ "$1" == *T* ]]
    if [[ -f "$FAKE_SWITCH_WINDOW_ONCE" ]]; then
      rm "$FAKE_SWITCH_WINDOW_ONCE"
      printf '{"supported":true,"gateBusy":true}\n'
    else
      printf '{"supported":true,"gateBusy":false}\n'
    fi ;;
  gate_verify|review_copy) printf '{"sha256":"%s"}\n' "$digest" ;;
  server_switch)
    [[ "$3" == "/gate/releases/$1/OrchestratorApi.dll" ]]
    if [[ "$FAKE_SWITCH_GAP" == 1 ]]; then : >"$FAKE_EDGE_DOWN"; sleep 1; fi
    printf '{"switched":true}\n' ;;
  availability_probe) [[ ! -e "$FAKE_EDGE_DOWN" ]] ;;
  drain) printf '{"drained":true}\n' ;;
  host_drain) printf '{"ok":true,"clientId":"%s","draining":true}\n' "$3" ;;
  host_resume) printf '{"ok":true,"clientId":"%s","admitting":true}\n' "$3" ;;
  host_status)
    reads="$(cat "$FAKE_STATUS_COUNT" 2>/dev/null || printf 0)"
    printf '%s' "$((reads + 1))" >"$FAKE_STATUS_COUNT"
    if [[ "$3" == *review* && ( "$FAKE_REVIEW_RUNNING_READS" == always || "$reads" -lt "$FAKE_REVIEW_RUNNING_READS" ) ]]; then
      printf '{"ok":true,"clientId":"%s","draining":true,"drained":false,"running":[{"kind":"review","attemptId":"review-1","taskKey":"DEMO-1"}]}\n' "$3"
    else
      printf '{"ok":true,"clientId":"%s","draining":true,"drained":true,"running":[]}\n' "$3"
    fi ;;
  resume) printf '{"admitting":true}\n' ;;
  server_health)
    rm -f "$FAKE_EDGE_DOWN"
    case "$FAKE_HEALTH" in
      candidate) printf '{"owned":true,"healthy":true,"matched":true,"commit":"%s"}\n' "$1" ;;
      old) printf '{"owned":true,"healthy":true,"matched":false,"commit":"%s"}\n' "$FAKE_PREVIOUS" ;;
      timeout) printf '{"owned":true,"healthy":false,"matched":false}\n' ;;
    esac ;;
  engine_switch) printf '{"switched":true}\n' ;;
  coding_install) printf '{"installed":true,"releaseId":"coding-%s"}\n' "$2" ;;
  runtime_readers)
    # AGT-5032: studio-op get /api/operator/runtime-compatibility/readers --json
    printf '{"ok":true,"command":"get","answer":{"catalogReadable":true,"readers":[{"role":"studio","instance":"studio","release":"untagged","revision":"%s","integrity":null,"source":"build","resolved":true},{"role":"runner","instance":"kori-review-2/old","release":"review-old","revision":"%s","integrity":null,"source":"review-lease","resolved":true}]}}\n' "$1" "$FAKE_PREVIOUS" ;;
  runtime_catalog)
    printf '%s\n' "$3" >"$FAKE_LOG.catalog"
    printf '{"records":[],"pruned":[],"removedArchives":[],"catalogSha256":"%s","retention":{"status":"applied","held":[],"observedReaders":[],"rollback":{"owner":"%s","commit":"%s","apiDigest":"%s","artifacts":[{"role":"runner","release":"review-old","archive":"%s.zip"}]},"retained":[],"retired":[]}}\n' "$digest" "$(printf 'd%.0s' {1..32})" "$FAKE_PREVIOUS" "$digest" "$digest" ;;
  review_recreate) printf '{"recreated":true}\n' ;;
  recovery_observation)
    printf '{"source":"observed","commit":"%s","checkedAtUtc":"%s","runnerMode":"auto","strategy":"sequential","dispatchRejections":0,"reattachments":["attempt-1"],"firstClaims":["claim-1"],"firstPostMergeReceipt":null}\n' "$1" "$(date -u +%FT%T.%NZ)" ;;
  coding_health)
    # AGT-4662: force the coding-only second host to fail health.
    if [[ "$2" == "kori" && "${FAKE_KORI_UNHEALTHY:-0}" == 1 ]]; then exit 7; fi
    printf '{"healthy":true,"commit":"%s"}\n' "$1" ;;
  engine_health) printf '{"healthy":true,"commit":"%s"}\n' "$1" ;;
  model_probe) printf '{"accepted":true}\n' ;;
  review_build) [[ "$3" =~ ^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9:.]+Z$ && "$4" == /release/agent_host-* ]]; printf '{"commit":"%s","agentHostSha256":"%s","planDigest":"plan-123","imageRef":"registry.example/review@sha256:%s","releaseId":"review-%s"}\n' "$1" "$digest" "$digest" "$2" ;;
  review_idle)
    if [[ "$FAKE_BUSY_REVIEW" == 1 ]]; then printf '{"idle":false}\n'; else printf '{"idle":true}\n'; fi ;;
  review_verify) printf '{"commit":"%s","planDigest":"plan-123","imageRef":"registry.example/review@sha256:%s"}\n' "$1" "$digest" ;;
  rollback:server)
    if [[ "$FAKE_ROLLBACK_OWNED" == 0 ]]; then
      printf '{"owned":false,"restored":false}\n'
      exit
    fi
    python3 -c 'import json,sys,time; fence=json.loads(sys.argv[1]); assert fence["deadlineUtc"] <= time.time(); assert fence["previous"] == json.loads(sys.argv[2])' "$3" "$2"
    if [[ "$FAKE_LEGACY_SNAPSHOT" == 1 ]]; then
      [[ "$2" == *'"apiImage":"old-api:tag"'* && "$2" == *'"workerPath":null'* ]]
    else
      [[ "$2" == *'"apiImage":"old-api:tag"'* && "$2" == *'"workerPath":"old-worker"'* ]]
    fi
    if [[ "$FAKE_SWITCH_GAP" == 1 ]]; then : >"$FAKE_EDGE_DOWN"; sleep 1; rm -f "$FAKE_EDGE_DOWN"; fi
    printf '{"restored":true}\n' ;;
  rollback:*) printf '{"restored":true}\n' ;;
  *) printf '{}\n' ;;
esac
FAKE
chmod +x "$scratch/fake-host.sh"

export FAKE_SCRIPT="$scratch/fake-host.sh" FAKE_COMMIT="$commit" MANIFEST="$scratch/manifest.json"
python3 - <<'PY'
import json, os
script = os.environ['FAKE_SCRIPT']
def cmd(action, *args): return ['bash', script, action, *args]
commands = {
    'build': {name: cmd('build:' + name, '{commit}') for name in ('api', 'web', 'engine', 'agent_host', 'gate_worker')},
    'snapshot': {role: cmd('snapshot:' + role, '{host}') for role in ('server', 'gate', 'engine', 'coding', 'review')},
    'rollback': {role: cmd('rollback:' + role, '{host}', '{previous}') for role in ('server', 'gate', 'engine', 'coding', 'review')},
}
for action in ('preflight', 'work_state', 'drain', 'gate_publish', 'gate_verify', 'server_switch',
               'server_health', 'engine_switch', 'engine_health', 'coding_install', 'coding_health',
               'model_probe', 'review_copy', 'review_build', 'review_idle', 'review_recreate', 'review_verify', 'resume'):
    commands[action] = cmd(action, '{commit}', '{host}' if action not in ('preflight', 'work_state') else '{commit}')
commands['integration_switch_window'] = cmd('integration_switch_window', '{switch_until}')
commands['server_switch'].extend(['{gate_worker_path}', '{switch_fence}'])
commands['server_health'].append('{switch_fence}')
commands['rollback']['server'].append('{switch_fence}')
commands['recovery_observation'] = cmd('recovery_observation', '{commit}')
commands['review_build'].extend(['{built_at}', '{agent_host_ref}'])
commands['review_recreate'].append('{previous}')
commands['engine_switch'].append('{commit}')
commands['prepare_images'] = cmd('prepare_images', '{host_id}', '{image_plan}')
commands['runtime_catalog'] = cmd('runtime_catalog', '{commit}', '{host}', '{runtime_catalog}')
commands['runtime_readers'] = cmd('runtime_readers', '{commit}')
for action in ('host_drain', 'host_status', 'host_resume'):
    commands[action] = cmd(action, '{commit}', '{host}', '{client_id}')
hosts = [{'id': role, 'role': role, 'target': role} for role in ('server', 'gate', 'engine', 'coding', 'review')]
hosts[3]['drainClients'] = ['agent-runner-01']
hosts[4]['drainClients'] = ['agent-runner-01-review', 'kori-review-2']
commands['availability_probe'] = cmd('availability_probe')
manifest = {'schema': 1, 'targetEnvironment': 'fake-production', 'hosts': hosts, 'commands': commands, 'availabilityIntervalSeconds': 0.2,
            'artifactRegistry': 'registry.example', 'images': {key: 'registry.example/' + key for key in ('api', 'web', 'engine')},
            'quietPoint': {'deadlineSeconds': 2, 'pollSeconds': 0.1}}
with open(os.environ['MANIFEST'], 'w') as file: json.dump(manifest, file)
PY

dry="$scratch/dry.json"
bash "$root/deploy.sh" deploy "$commit" --manifest "$MANIFEST" --journal "$dry" --dry-run >"$scratch/plan.txt"
grep -q 'preflight' "$scratch/plan.txt"
grep -q 'review_recreate' "$scratch/plan.txt"
[[ ! -e "$dry" && ! -e "$FAKE_LOG" ]]

make_plan() {
  local target="$1" manifest="$2" scenario="${3:-normal}" rollback="${4:-true}"
  bash "$root/deploy.sh" snapshot "$target" --manifest "$manifest" >"$scratch/snapshot.json"
  umask 077
  python3 - "$scratch" "$target" "$scenario" "$rollback" <<'PYPLAN'
import datetime as dt
import hashlib
import json
import os
from pathlib import Path
import sys

folder, target, scenario, rollback = sys.argv[1:]
folder = Path(folder)
request = json.loads((folder / "snapshot.json").read_text())
fixture = json.loads(Path(os.environ["FAKE_FIXTURE"]).read_text())
now = dt.datetime.now(dt.timezone.utc)
candidate = {"commit": target, "apiImage": "registry.example/api@sha256:" + "b" * 64,
             "webImage": "registry.example/web@sha256:" + "b" * 64}
preflight = fixture.get(scenario, fixture["healthy"])
request.update(requestId="request-" + scenario, candidate=candidate, runnerMode="auto",
               rollbackCommit=request["liveIdentities"]["server"]["commit"],
               healthDeadlineSeconds=2 if scenario in ("old", "newer", "timeout") else 8,
               verification={"commit": target, "source": "observed", "outcome": "passed",
                             "checkedAtUtc": now.isoformat(), "logDigest": "a" * 64, "planDigest": "b" * 64},
               preflight={"candidate": candidate, "hostId": "server", "environment": request["environment"],
                          "checkedAtUtc": now.isoformat(), "logDigest": "c" * 64, **preflight})
steps = ["drain", "task-server", "readiness", "engine", "hosts"]
if os.environ["FAKE_BAD_PLAN"] == "1":
    steps.reverse()
plan = {"id": "dpl-" + scenario, "targetVersion": target, "operatorRequest": request,
        "evidenceGaps": ["startup-preflight-failed"] if scenario == "failed" else [],
        "expiresAtUtc": (now + dt.timedelta(minutes=5)).isoformat(),
        "steps": [{"kind": kind, "order": i} for i, kind in enumerate(steps, 1)]}
payload = json.dumps(plan).encode()
(folder / "exact-plan.json").write_bytes(payload)
(folder / "approval.json").write_text(json.dumps({"planSha256": hashlib.sha256(payload).hexdigest(),
                                                  "switch": True, "rollback": rollback == "true"}))
PYPLAN
}

apply_plan() {
  local target="$1" manifest="$2" journal="$3"
  bash "$root/deploy.sh" deploy "$target" --manifest "$manifest" --journal "$journal" \
    --plan-file "$scratch/exact-plan.json" --approval "$scratch/approval.json"
}

make_plan "$commit" "$MANIFEST"

export FAKE_MISSING_IMAGE=review
if apply_plan "$commit" "$MANIFEST" "$scratch/mirror-unavailable.json" >"$scratch/mirror.out" 2>"$scratch/mirror.err"; then
  echo 'Deploy passed despite a missing review image' >&2
  exit 1
fi
grep -q 'registry.example/review.*check registry identity and digest replication' "$scratch/mirror.err"
! grep -Eq '^(host_drain|drain|gate_publish|server_switch|engine_switch|review_recreate)$' "$FAKE_LOG"
python3 - "$scratch/mirror-unavailable.json" <<'PY'
import json, sys
with open(sys.argv[1]) as file:
    record = json.load(file)
assert record["deployRecord"]["outcome"] == "stopped-before-switch"
failure = record["deployRecord"]["steps"][-1]
assert failure["name"] == "prepare_images:review" and "digest replication" in failure["note"]
PY
unset FAKE_MISSING_IMAGE
: >"$FAKE_LOG"

export FAKE_BLOCKED=1
if apply_plan "$commit" "$MANIFEST" "$scratch/blocked.json" >"$scratch/blocked.out" 2>"$scratch/blocked.err"; then
  echo 'blocked preflight unexpectedly passed' >&2
  exit 1
fi
grep -q 'pending-push' "$scratch/blocked.err"
grep -q 'no quiet point before the deadline' "$scratch/blocked.err"
! grep -q '^server_switch$' "$FAKE_LOG"
# An aborted deploy gives every drained host back.
[[ "$(grep -c '^host_resume$' "$FAKE_LOG")" == 3 ]]

export FAKE_BLOCKED=0
: >"$FAKE_LOG"
export FAKE_RUNNING_GATE=1
if apply_plan "$commit" "$MANIFEST" "$scratch/running-gate.json" >"$scratch/running-gate.out" 2>"$scratch/running-gate.err"; then
  echo 'running gate unexpectedly passed' >&2
  exit 1
fi
grep -q 'running gates block deployment' "$scratch/running-gate.err"
! grep -q '^server_switch$' "$FAKE_LOG"

export FAKE_RUNNING_GATE=0
: >"$FAKE_LOG"
export FAKE_BAD_PLAN=1
make_plan "$commit" "$MANIFEST"
if apply_plan "$commit" "$MANIFEST" "$scratch/bad-plan.json" >"$scratch/bad-plan.out" 2>"$scratch/bad-plan.err"; then
  echo 'bad plan unexpectedly passed' >&2
  exit 1
fi
grep -q 'OP-6 plan must order' "$scratch/bad-plan.err"
! grep -q '^server_switch$' "$FAKE_LOG"

export FAKE_BAD_PLAN=0
make_plan "$commit" "$MANIFEST"
: >"$FAKE_LOG"
export FAKE_BUSY_REVIEW=1
if apply_plan "$commit" "$MANIFEST" "$scratch/busy-review.json" >"$scratch/busy-review.out" 2>"$scratch/busy-review.err"; then
  echo 'busy review unexpectedly passed' >&2
  exit 1
fi
grep -q 'expected idle=True' "$scratch/busy-review.err" || { cat "$scratch/busy-review.err" >&2; exit 1; }
! grep -q '^review_recreate$' "$FAKE_LOG"

export FAKE_BUSY_REVIEW=0
: >"$FAKE_LOG"
export FAKE_REVIEW_RUNNING_READS=always
if apply_plan "$commit" "$MANIFEST" "$scratch/running-review.json" >"$scratch/running-review.out" 2>"$scratch/running-review.err"; then
  echo 'running review unexpectedly passed' >&2
  exit 1
fi
grep -q 'review-running review/DEMO-1' "$scratch/running-review.err"
! grep -q '^server_switch$' "$FAKE_LOG"
[[ "$(grep -c '^host_resume$' "$FAKE_LOG")" == 3 ]]

: >"$FAKE_LOG"
rm -f "$FAKE_STATUS_COUNT"
# The review and the integration outlast the first check in their respective drain windows.
: >"$FAKE_SWITCH_WINDOW_ONCE"
export FAKE_REVIEW_RUNNING_READS=4 FAKE_SWITCH_GAP=1
apply_plan "$commit" "$MANIFEST" "$scratch/deploy.json" >"$scratch/deploy.out"
export FAKE_REVIEW_RUNNING_READS=0
python3 - "$scratch/deploy.json" <<'PY'
import json, os, sys
record = json.load(open(sys.argv[1]))
assert record['status'] == 'passed'
assert all(step['status'] == 'passed' and step['durationSeconds'] >= 0
           and step['startedAtUtc'] and step['endedAtUtc'] for step in record['steps'])
names = [step['step'] for step in record['steps']]
assert names.index('server_switch') < names.index('coding_install:coding') < names.index('review_recreate:review')
assert names.index('server_health') < names.index('engine_switch') < names.index('coding_install:coding')
assert names.index('review_idle:review') < names.index('review_recreate:review')
assert names.index('review_build:review') < names.index('prepare_images:review') < names.index('host_drain:coding:agent-runner-01')
# AGT-3647: drain first, wait for the quiet point, switch the server, then
# update and resume each host on its own.
assert names.index('host_drain:coding:agent-runner-01') < names.index('host_drain:review:kori-review-2') \
    < names.index('quiet_point') < names.index('integration_switch_window') < names.index('server_switch')
assert names.index('plan') < names.index('host_drain:coding:agent-runner-01')
actions = open(os.environ['FAKE_LOG']).read().splitlines()
window = [i for i, action in enumerate(actions) if action == 'integration_switch_window']
assert len(window) == 2 and window[-1] < actions.index('gate_publish')
assert names.index('model_probe:coding') < names.index('host_resume:coding:agent-runner-01') \
    < names.index('review_copy:review')
assert names.index('review_verify:review') < names.index('host_resume:review:agent-runner-01-review') \
    < names.index('host_resume:review:kori-review-2') < names.index('runtime_catalog') < names.index('resume')
assert record['quietPoint']['polls'] >= 2 and record['quietPoint']['blockers'] == []
# AGT-4548: the public gap and the host convergence are separate measurements.
[window] = record['externalAvailability']
assert window['window'] == 'server_switch' and window['available'] is False
assert window['failures'] >= 1 and window['samples'] > window['failures']
assert 0 < window['longestFailureSeconds']
[converged] = record['hostConvergence']
assert converged['window'] == 'server_switch' and converged['seconds'] >= 1
# AGT-4758: the catalog names the gate and every runner host release this deploy installed.
spec = json.load(open(os.environ['FAKE_LOG'] + '.catalog'))
assert spec['owner'] == record['id'] and spec['commit'] == record['commit']
assert spec['apiImage'] == record['artifacts']['api']['ref']
assert [(r['role'], r['release'], r.get('integrity')) for r in spec['readers']] == [
    ('gate', record['commit'], None), ('runner', 'coding-coding', None),
    ('runner', 'review-review', 'registry.example/review@sha256:' + 'b' * 64)]
assert record['switch']['gateRelease'] == record['commit']
assert record['runtimeCatalog']['catalogSha256'] == 'b' * 64
# AGT-5032: retention is bound to the installation, the observed cohort and the exact rollback release.
assert spec['installation'] == 'fake-production'
assert spec['retention']['rollback'] == {'commit': os.environ['FAKE_PREVIOUS'], 'apiDigest': 'b' * 64}
assert [r['instance'] for r in spec['retention']['cohort']] == ['studio', 'kori-review-2/old']
catalog = record['runtimeCatalog']
assert catalog['status'] == 'applied' and catalog['unresolvedReaders'] == []
assert [r['instance'] for r in catalog['observedReaders']] == ['studio', 'kori-review-2/old']
assert catalog['retention']['rollback']['artifacts'] == [{'role': 'runner', 'release': 'review-old', 'archive': 'b' * 64 + '.zip'}]
assert actions.index('runtime_readers') < actions.index('runtime_catalog') < actions.index('resume')
PY

if bash "$root/deploy.sh" rollback "$commit" --manifest "$MANIFEST" --journal "$scratch/deploy.json" --dry-run; then
  echo 'confirmed switch unexpectedly eligible for rollback' >&2
  exit 1
fi
export FAKE_SWITCH_GAP=0 FAKE_LEGACY_SNAPSHOT=1
make_plan "$commit" "$MANIFEST"
apply_plan "$commit" "$MANIFEST" "$scratch/legacy.json" >"$scratch/legacy.out"
python3 - "$scratch/legacy.json" <<'PY'
import json, sys
record = json.load(open(sys.argv[1]))
assert record['status'] == 'passed'
assert record['previous']['server']['value']['gateSshHost'] is None
assert record['previous']['server']['value']['workerPath'] is None
assert record['externalAvailability'][0]['available'] is True
PY
# AGT-4662: a second, coding-only host joins the deploy and its rollback.
export FAKE_LEGACY_SNAPSHOT=0
python3 - "$MANIFEST" "$scratch/two-coding.json" <<'PY'
import json, sys
value = json.load(open(sys.argv[1]))
value['hosts'].insert(4, {'id': 'kori', 'role': 'coding', 'target': 'kori',
                          'services': ['agent-runner.service'], 'drainClients': ['kori-coding']})
with open(sys.argv[2], 'w') as file: json.dump(value, file)
PY
make_plan "$commit" "$scratch/two-coding.json"
apply_plan "$commit" "$scratch/two-coding.json" "$scratch/two.json" >"$scratch/two.out"
python3 - "$scratch/two.json" <<'PY'
import json, sys
record = json.load(open(sys.argv[1]))
names = [step['step'] for step in record['steps']]
assert record['status'] == 'passed'
for host in ('coding', 'kori'):
    assert f'coding_install:{host}' in names and f'coding_health:{host}' in names, names
PY
export FAKE_KORI_UNHEALTHY=1
if apply_plan "$commit" "$scratch/two-coding.json" "$scratch/kori.json" >"$scratch/kori.out" 2>"$scratch/kori.err"; then
  echo 'unhealthy coding host unexpectedly passed' >&2
  exit 1
fi
export FAKE_KORI_UNHEALTHY=0
python3 - "$scratch/kori.json" <<'PY'
import json, sys
record = json.load(open(sys.argv[1]))
assert record["deployRecord"]["outcome"] == "partial"
assert record["deployRecord"]["rollout"]["hostVersions"]["coding"] == record["commit"]
assert not any(step["step"] == "review_copy:review" for step in record["steps"])
PY

# Replay Deploy 64. Historical short SHAs are extended only for these fake hosts.
failed="a4a9f1c54$(printf '0%.0s' {1..31})"
fixed="497d40ebb$(printf '0%.0s' {1..31})"
make_plan "$failed" "$MANIFEST" failed
: >"$FAKE_LOG"
if apply_plan "$failed" "$MANIFEST" "$scratch/preflight-red.json"; then exit 1; fi
[[ ! -s "$FAKE_LOG" ]]

make_plan "$fixed" "$MANIFEST" fixture
: >"$FAKE_LOG"
if apply_plan "$fixed" "$MANIFEST" "$scratch/fixture-only.json"; then exit 1; fi
[[ ! -s "$FAKE_LOG" ]]

make_plan "$fixed" "$MANIFEST" healthy
: >"$FAKE_LOG"
if bash "$root/deploy.sh" deploy "$fixed" --manifest "$MANIFEST" --journal "$scratch/unapproved.json" \
    --plan-file "$scratch/exact-plan.json"; then exit 1; fi
[[ ! -s "$FAKE_LOG" ]]
cp "$MANIFEST" "$scratch/changed.json"
printf '\n' >> "$scratch/changed.json"
if apply_plan "$fixed" "$scratch/changed.json" "$scratch/wrong-manifest.json"; then exit 1; fi
[[ ! -s "$FAKE_LOG" ]]
apply_plan "$fixed" "$MANIFEST" "$scratch/fixed.json"

for scenario in old timeout newer; do
  make_plan "$failed" "$MANIFEST" "$scenario"
  export FAKE_HEALTH=old FAKE_ROLLBACK_OWNED=1
  if [[ "$scenario" == timeout ]]; then export FAKE_HEALTH=timeout; fi
  if [[ "$scenario" == newer ]]; then export FAKE_HEALTH=timeout FAKE_ROLLBACK_OWNED=0; fi
  : >"$FAKE_LOG"
  if apply_plan "$failed" "$MANIFEST" "$scratch/$scenario.json"; then exit 1; fi
  ! grep -Eq '^(engine_switch|coding_install|review_recreate)$' "$FAKE_LOG"
done

make_plan "$failed" "$MANIFEST" timeout false
export FAKE_HEALTH=timeout FAKE_ROLLBACK_OWNED=1
: >"$FAKE_LOG"
if apply_plan "$failed" "$MANIFEST" "$scratch/approval-required.json"; then exit 1; fi
! grep -q '^rollback:server$' "$FAKE_LOG"
sed 's/"rollback": false/"rollback": true/' "$scratch/approval.json" >"$scratch/rollback-approval.json"
bash "$root/deploy.sh" rollback "$failed" --manifest "$MANIFEST" --journal "$scratch/approval-required.json" \
  --plan-file "$scratch/exact-plan.json" --approval "$scratch/rollback-approval.json"

python3 - "$scratch" <<'PY'
import json, sys
from pathlib import Path
folder = Path(sys.argv[1])
def load(name):
    return json.loads((folder / f"{name}.json").read_text())
red = load("preflight-red")["deployRecord"]
assert red["outcome"] == "stopped-before-switch" and red["rollout"]["preflightSeconds"] == 150
assert red["rollout"]["preflightResult"] == "unhealthy"
assert load("fixture-only")["evidenceStatus"] == "unverified"
fixed = load("fixed")["deployRecord"]
assert fixed["outcome"] == "succeeded" and fixed["toCommit"].startswith("497d40ebb")
rollout = fixed["rollout"]
assert rollout["reviewHostsRolled"] == ["review"] and rollout["hostVersions"]["server"] == fixed["toCommit"]
assert rollout["runnerMode"] == "auto" and rollout["firstClaims"] == ["claim-1"]
assert rollout["reattachments"] == ["attempt-1"] and rollout["firstPostMergeReceipt"] == "pending"
assert rollout["recoveryStatus"] == "pending"
old = load("old")
assert old["lastServerHealth"]["healthy"] and old["lastServerHealth"]["commit"] == old["fromCommit"]
for name in ("old", "timeout", "approval-required"):
    record = load(name)
    assert record["rollbackState"] == "restored" and record["deployRecord"]["outcome"] == "rolled-back"
    assert record["hostVersions"]["server"] == record["fromCommit"]
newer = load("newer")
assert newer["rollbackState"] == "ownership-lost" and newer["deployRecord"]["outcome"] == "partial"
PY
echo 'networked deploy shell tests passed'
