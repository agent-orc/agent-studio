# Report an installation deployment

Record one attempt from the deploy chain, including attempts that stop before the switch or roll back. The API retains all records in `<TaskRepository>/deployments/deploy-records.json`.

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

On a write, the API reads the source repository identified by the existing instance deployment service (`InstanceDeploy:SourceProject` can select it explicitly). `cardsInRange` lists distinct card keys from integration subjects in `fromCommit..toCommit`, including the target and excluding the base. A successful deploy's `cardsShipped` contains those keys. A rollback or stop ships no lasting change. While the outcome is open or unknown, `cardsShipped` is null. When the source project, base or full Git history is unavailable, `cardsInRange` is null and `cardRangeDetail` describes what to supply. Repost the snapshot once that evidence is available.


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
Use the deploy run ID for corrections. Studio calculates the range from the
project repository, or the Studio source repository for installation records.
The optional responsible field names the responsible member or principal.
Studio records finished deploy runs and assigns their responsible member or
reporting principal. A later snapshot with the same ID updates that record.
The history page also returns missingRecordVersion when the running Studio
version has no closed record after 30 minutes.

## Run external release checks

For an edge-hosted project deployment, the run-target host reports the DNS
hostnames it published after a successful deployment. Studio intersects the
report with the domains it offered under the job's lease, after suffix and
ownership checks. `GET /api/projects/{projectName}/deploy/deployments/{deploymentId}`
returns `deployedHostnames` and `releaseChecks`. Older deploy runs without
confirmed hostnames have empty lists and cannot authorize external checks.

A project run operator can POST to
`/api/projects/{projectName}/deploy/deployments/{deploymentId}/checks/load-test`
with `{"hostname":"version.agent-orchestrator.dev"}`. The project-scoped
`deploy.check` operation is routine T1 with free confirmation. Operator sessions
need a standing grant for that operation. The hostname must be a
bare DNS name in that successful run's `deployedHostnames` (case-insensitive).
An unknown deployment returns 404, a foreign hostname returns 403, and malformed
input returns 400. Optional integer `virtualUsers`, `requestsPerSecond` and
`durationSeconds` default to 25, 50 and 180. Each must be positive and no greater
than its default. Any larger value is refused before contacting the gate host.

The configured remote gate host runs the digest-pinned k6 image in a container.
It sends ordinary HTTPS GET requests to `/` with redirects disabled, a fixed
arrival rate, a request rate limit, at most the selected number of virtual
users and zero graceful-stop time. The check passes when p95 is below 800 ms
and failed requests are below 1%. The result records the actual limits, p95 in
milliseconds, error rate as a fraction, request count and dropped iterations.

POST the same hostname body to
`/api/projects/{projectName}/deploy/deployments/{deploymentId}/checks/security-scan`
for the digest-pinned OWASP ZAP passive baseline. It observes one ordinary HTTPS
request to `/` and waits for passive scanning to finish. Redirects, spiders,
active scans and browser execution are disabled. The result records finding
names and counts by high, medium, low and informational severity. Any high
finding fails the check. Load limits are accepted only on `load-test`.

Allow up to eight minutes for the synchronous request. Both POSTs wait for the
bounded gate-host operation and return the stored result with `kind`, `hostname`, `status` (`passed`, `failed` or `error`), start and finish
times, pinned `image` digest and either `loadTest` or `securityScan` evidence. A
tool or transport failure stores `error` with a diagnostic message. A concurrent
check returns 409. Repeating a check replaces the last result for that kind and
hostname on the run. The deploy outcome remains the recorded deploy outcome.
The deploy run details display the check results and evidence. Benchmark gates
can call each check independently and use its returned status.
