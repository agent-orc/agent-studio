# Report an installation deployment

Record one attempt from the deploy chain, including attempts that stop before the switch or roll back. The API retains all records in `<TaskRepository>/deployments/deploy-records.json`.

Each saved record also starts the evaluation of pending releases. In a project whose Owner switched on **Release finished cards after a green deploy**, a successful production record with a green full check of `toCommit` can release finished cards; see [Release after a green deploy](../system/domains/tasks.md#release-after-a-green-deploy-agt-5469).

The operator audit stream records the authenticated actor. For a history change, `requested` identifies the attempt and `reported` confirms that the history write completed. If only `requested` appears, read the history to check what was saved before retrying. An import that skips every row emits a single `reported` entry with zero imported.

The two writes use the quota-reserve permission class, `workspace.settings.write`. A workspace-scoped operator API token (the `*` project grant) may also write these reports. Reading the installation history requires `workspace.operate` on the workspace. For the credential and calls that publish the live release, see [instance deployment reporting](instance-deploy-records.md).

## Open, add steps and close

The following shell example reports a rollback. Its timestamps, host names and durations illustrate a chain's observations. Set `STUDIO_URL` to the installation's HTTPS base URL and `OPERATOR_TOKEN_FILE` to its operator API token file. The helper passes the header to curl on standard input. Each call sends a complete snapshot, including the observations from earlier calls. Keep the latest snapshot in the chain's journal so the chain can resume after the API restarts.

```sh
records="${STUDIO_URL:?}/api/operations/deploy-records"
post() {
  printf 'Authorization: Bearer %s\n' "$(cat "${OPERATOR_TOKEN_FILE:?}")" |
    curl --fail-with-body --silent --show-error -X POST "$1" \
      -H @- -H 'Content-Type: application/json' --data-binary "$2"
}

# Open when the chain starts.
open='{"id":"example-switch-01","startedAtUtc":"2026-11-27T06:00:00Z",
  "fromCommit":"bb71e34b1c47edcba7eff6aefaa075552b288bca",
  "toCommit":"df3a3605cf421eb0b8343ecc58f24af99f934a1f","version":"example-2"}'
post "$records" "$open"

# Add the observed steps. Repeat with the cumulative steps as the chain progresses.
steps=$(jq -c '.steps = [
  {name:"build",startedAtUtc:"2026-11-27T06:00:00Z",endedAtUtc:"2026-11-27T06:04:00Z",outcome:"succeeded"},
  {name:"switch",startedAtUtc:"2026-11-27T06:04:00Z",endedAtUtc:"2026-11-27T06:05:00Z",outcome:"failed",note:"Health check timed out."}
]' <<EOF_JSON
$open
EOF_JSON
)
post "$records" "$steps"

# Close after the previous API passes its health check.
closed=$(jq -c '. + {endedAtUtc:"2026-11-27T06:12:00Z",outcome:"rolled-back",
  outageSeconds:480,machines:["server-a"],components:["api"],note:"Previous API restored."}
  | .steps += [{name:"rollback",startedAtUtc:"2026-11-27T06:05:00Z",
    endedAtUtc:"2026-11-27T06:12:00Z",outcome:"succeeded"}]' <<EOF_JSON
$steps
EOF_JSON
)
post "$records" "$closed"
```

Use one stable `id` per attempt, its actual `startedAtUtc`, and the full target commit SHA. Send timestamps with an explicit UTC offset. Supply the full `fromCommit`, version, steps, machines, components, note and outage duration when observed. Omit an unknown value or send `null`. Derive outage seconds from the observed loss and recovery of service. If either boundary is missing, leave the duration null. Send an empty array or zero only when the chain measured that result. Each step needs a name and can carry its start, end, outcome (`running`, `succeeded`, `failed` or `skipped`) and note.

The Docker deploy records the advisory stack comparison in its preflight step note and overall attempt note. The full comparison includes outstanding release changes, older differences and missing setting, service and volume names. See the [stack comparison procedure](setup/studio-deploy.md#check-installed-stack-differences). It also adds one step for each [check](setup/studio-deploy.md#checks-and-watch) before the switch, after it, in the watch and after a way back, for example `Watch: Board and one card`. These steps overlap the step `Server switch`, which ends with the watch.

The update of the [runner hosts](setup/studio-deploy.md#runner-hosts) is a record of its own, with steps 10 to 13 and one step `Host <name>` per host. A host that is late (`failed`) or does not answer (`skipped`) keeps the outcome `succeeded`, because the version is live. The outcome is `partial` only after a failed host update. An update that was interrupted and goes on later ends as `stopped-before-switch`.

A deploy that switched only a part names its `kind`. The only value is `server-only`, for [`studio-deploy --server-only`](setup/studio-deploy.md#switch-only-the-server). Another value returns HTTP 400, and a full deploy has none. `unchangedVersions` is an object with the name and version of each part that was not switched. Both fields are optional, and older records do not have them.

Keep client impact apart from host work (AGT-4548). `externalAvailability` lists what the public path answered during each server window: `window`, `startedAtUtc`, `endedAtUtc`, `samples`, `failures` and `longestFailureSeconds`. `hostConvergence` lists how long the hosts took to switch and confirm each window: `window`, `startedAtUtc`, `endedAtUtc` and `seconds`. The networked deploy journal writes both arrays in this shape, so the chain can copy them unchanged, for example `jq -c '{externalAvailability, hostConvergence}' journal.json`. A long convergence with zero failures means the edge held clients through the switch.

Close with `endedAtUtc` and one of `succeeded`, `rolled-back`, `stopped-before-switch`, `failed` or `partial`. An open record reads as `running` until two hours from its reported start, then as `unknown-outcome`. Its end stays null until the chain reports one. A late close works. Reposting an open snapshot after a close returns HTTP 409.

## Import historical attempts

POST a JSON array of the same snapshots. Use the time the attempt actually started and its full target SHA. The importer compares start instants across UTC offsets and ignores SHA case. An existing project, environment, commit and start-time combination is skipped, including duplicates within the array or an attempt already reported by the chain. A new pair that reuses an existing ID returns HTTP 409. A validation error returns HTTP 400. Either refusal leaves the entire batch unapplied.

```sh
history='[{"id":"example-archive-01","startedAtUtc":"2026-11-26T02:10:00Z",
  "endedAtUtc":"2026-11-26T02:17:00Z","fromCommit":"c3395e7f34d286469905d7508e0db96b2def4e4e",
  "toCommit":"bb71e34b1c47edcba7eff6aefaa075552b288bca","outcome":"succeeded",
  "note":"The duration journal recorded start, finish and commits."}]'
post "$records/import" "$history"
```

The response counts `imported` and `skipped`. A replay of this one-row import returns `{"imported":0,"skipped":1}`. Use the single-record POST to correct an existing row.

## Read the history

```sh
printf 'Authorization: Bearer %s\n' "$(cat "$OPERATOR_TOKEN_FILE")" |
  curl --fail-with-body --silent --show-error -H @- "$records?offset=0&limit=25"
```

The response contains `items`, `total`, `offset` and `limit`. Results sort by start time descending, then by ID ascending. Paging defaults to offset 0 and limit 25. The maximum page size is 100.

On a write, the API reads the source repository identified by the existing instance deployment service (`InstanceDeploy:SourceProject` can select it explicitly). `cardsInRange` lists distinct card keys in commit order in `fromCommit..toCommit`, including the target and excluding the base. Normal integrations use their subjects. Net-change publications use the task trailer on the source delivery or an earlier commit on its own first-parent line before it reaches the publication parent’s history. Both the source trailer and the older abbreviated SHA subject are supported. If any source delivery is missing or has no card key, the available keys are retained and `cardRangeDetail` reports the number and short SHAs of unresolved net-change publications. Reposting a record on the same range refreshes older or incomplete observations. The server-managed `cardRangeVersion` identifies the attribution method used to compute a stored list (zero or absent for older records). A successful deploy's `cardsShipped` contains those keys. A rollback or stop ships no lasting change. While the outcome is open or unknown, `cardsShipped` is null. When the source project, base or full Git history is unavailable, `cardsInRange` is null and `cardRangeDetail` describes what to supply. Repost the snapshot once that evidence is available.


Networked deploy journals include a `deployRecord` object ready for the single-row
report route. Its optional `rollout` carries the exact plan and request references,
elapsed time, preflight result, rollback state, checked host versions, completed
idle review rolls, and fleet recovery receipts. `partial` is a closed outcome for
an attempt that reached a release-changing operation and stopped before the
rollout completed. A successful rollout can still have pending fleet recovery.
See the [networked deploy procedure](setup/networked-deploy.md#switch-and-observe).

## Record deploy

`deploy.record` is a routine T1 operation with free confirmation. POST the
snapshot to `/api/projects/{projectName}/deploy/records` with an environmentId
for a project environment. Use environmentId `studio-instance` on the Studio
source project, or use the installation record route for Studio.
The project route takes the project from the path and requires project run
operation permission, plus the operation grant for team member principals.
The same operation covers the [text about a new version of Studio](studio-versions.md#summary-of-the-release-manager).
Use the deploy run ID for corrections. Studio calculates the range from the
project repository, or the Studio source repository for installation records.
The optional responsible field names the responsible member or principal.
Studio records finished deploy runs and assigns their responsible member or
reporting principal. A later snapshot with the same ID updates that record.
The history page also returns missingRecordVersion when the running Studio
version has no closed record after 30 minutes.

## Run external release checks

For an edge-hosted project deploy, the run-target host reports the hostnames it
successfully routed as part of its fenced job receipt. Studio verifies them
against the domains offered to that lease, then copies `deployedHostnames` to
the finished deploy run. The project still needs its operator-owned domain
suffix (for example `omgai.dev`) configured through the run-target domain API.
Each benchmark version uses `<run>-v<n>.omgai.dev`, and Stage uses
`<run>.omgai.dev`, through the proxied Cloudflare wildcard `*.omgai.dev`.

POST `/api/projects/{projectName}/deploy/deployments/{deploymentId}/release-checks/{kind}`
with a human session or project-scoped API token that has project run operation
permission. The request names one exact lowercase DNS
hostname from that successful deploy run. The server refuses other hostnames
(403), including the configured Studio hostname. It refuses a run whose hostname
is no longer assigned to the deployed version (409). A run written before the
hostname receipt exists has no authorized targets. The caller must wait for the
new host and Studio versions to record a successful deploy.

- `load-test` accepts `{"hostname":"pilot-v1.omgai.dev"}` with optional integer
  `virtualUsers`, `requestsPerSecond` and `durationSeconds`. Omitting them uses
  25, 50 and 180 respectively. Each can be reduced to a positive integer;
  values above those maxima, zero and negative values return 400 before any
  work starts. A k6 constant-arrival-rate scenario sends one HTTPS GET to `/`
  per iteration with redirects disabled and no graceful-stop extension. It
  passes when measured p95 is strictly below 800 ms and HTTP error rate is
  strictly below 1%. Dropped iterations and completed requests are recorded.
- `security-scan` accepts `{"hostname":"pilot-v1.omgai.dev"}`. ZAP baseline
  crawls with form processing disabled and runs passive rules. High-severity
  findings fail the check. The sibling browser probe uses a controlled page
  at the deployed hostname to try setting `Domain=omgai.dev` cookies with both
  Studio `__Host-` names and to submit a cross-origin POST to Studio's logout
  mutation route. The dedicated probe session must remain valid, the cookies
  must be rejected, and Studio must refuse the POST with its Origin policy.
  A missing or unsuccessful probe fails the check. The isolated session is
  logged out after the attempt.

Studio runs release checks and benchmark browser checks in containers over SSH
on `ReleaseChecks:SshHost`, defaulting to `RemoteGate:SshHost` when unset.
The check host can be configured independently of the remote gate worker. The
images are pinned by digest in `GateReleaseCheckRunner`. Configure
`ReleaseChecks:BaseDomain` as `omgai.dev` and `ReleaseChecks:StudioHostname` as
`robert.omgai.dev`. Both hostname settings are required. On the check host, provision a
read-only credential file at `ReleaseChecks:ProbeCredentialsFile` (default
`/etc/agentstudio/release-check-probe.json`) with `username`, `password` and
`totpSecret` (base32) for a dedicated low-privilege Studio user with TOTP
enrolled. The SSH user and the probe container must be able to read it. The
probe installs the exact Playwright package version matching its pinned browser
image inside the container. No credentials are sent to the deployed app or
stored on the run. The approved check host needs SSH, a Docker client and a
reachable Docker service usable by the SSH user without root privileges,
`flock`, `timeout` and access to the pinned images' registries. Before each
container starts, Studio checks SSH connectivity and tool availability within
20 seconds, then acquires the existing check lock and gives Docker service
availability its own 20-second budget. The check host bounds the tool process
and removes its container and temporary files on exit. An unavailable host,
missing tool or unreachable Docker service produces a distinct failed result
with a fixed error sentence, without the host address or remote output.

The POST waits for the check and returns the persisted `ReleaseCheckResult`
with `kind`, `hostname`, `outcome` (`passed` or `failed`), timestamps and the
image reference. `load` contains the effective limits, `p95Milliseconds`,
`errorRate` (fraction), request count and dropped iterations. `security`
contains the findings (name and severity), counts `high`, `medium`, `low` and
`informational`, and the `siblingProbe` results `cookiesRejected`,
`mutationRejected` and `sessionPreserved`. A tool failure returns a failed
result with an error and any completed evidence. Use the outcome field for a
gate verdict. If deployment ownership changes during the check, its result
fails. A concurrent check returns 409. The tool continues if an HTTP proxy
closes the connection before completion. Read the deploy run to obtain the
result in that case, or use a direct Studio API connection for the POST. A
completed check replaces the
previous result for the same kind and hostname on that run. GET
`/api/projects/{projectName}/deploy/deployments/{deploymentId}` and the Deploy
run drawer show the saved evidence. Existing deployments without checks remain
readable. These checks are callable independently and by benchmark gates.
