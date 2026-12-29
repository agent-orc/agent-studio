# Execution hosts runbook

This runbook is the operator path for adding, connecting, draining, retiring,
reviving, and permanently removing a remote agent host. The detailed Linux
installation reference remains [linux-runner-host.md](setup/linux-runner-host.md).

In **Settings > Environment > Hosts**, Tab into the machine list and use the
arrow keys to browse machines and roles. The split view updates the detail as
you browse. On a narrow panel, Enter, Space or a tap opens the row. **Back to
hosts** returns focus to that row.

## After-merge work

Studio grants after-merge windows to coding roles with the project binding,
repository access and spare capacity. A connected post-merge gate role can
execute a due window through its gate claim. Draining a coding role stops new
claims and lets its current work finish. Project **Operations** lists the
machine that ran each window or nightly run.

For a coding-only host, set `RUNNER_POST_MERGE_ENABLED=false` in its coding role
environment. Settings → Environment shows the setting as **Excluded** on the
role after it advertises. See the [runner host setup](setup/linux-runner-host.md#post-merge-develop-checks).

## Cloudflare request limits

The public host URL has a 100 second request and 100 MB body ceiling. Host
requests use a 90 second client timeout even if
`RUNNER_SERVER_REQUEST_TIMEOUT_SECONDS` is configured higher. HTTP 413 is
`ProxyBodyLimitExceeded`; HTTP 524 is `ProxyOriginTimeout`. Both names appear
in host errors and the resulting task or host Operations failure detail.
For artifacts above the default 8 MiB per-file and 100 MiB total budgets,
raise `TaskServer:ResultArtifactMaxFileBytes` and
`TaskServer:ResultArtifactMaxTotalBytes` explicitly; the proxy body ceiling
still applies to each chunk request.
`GET /api/v1/artifact-limits` reports `MaxFileBytes` as the safe ceiling for
the single-request JSON upload. `MaxChunkedFileBytes` reports the configured
file ceiling when the request budget can carry resumable chunks. Older hosts
that read only `MaxFileBytes` stay within the request body cap.

| Host route | Limit exposure | Handling |
|---|---|---|
| `POST /api/v1/runs/{runId}/artifacts` and legacy `/api/runner/artifacts` | Base64 content expands the request body | Versioned uploads above 4 MiB use `GET /artifact-chunks/{sha256}`, `POST /artifact-chunks`, and `POST /artifact-chunks/complete`. Each chunk is at most 4 MiB raw. The server checks the configured file and total limits before staging and checks the assembled size and SHA-256 before the fenced write. A repeated chunk with different bytes is rejected. A legacy file above the package limit goes alone, bounded by the advertised request-safe limit. |
| `POST /api/v1/runs/{runId}/artifacts/package` and legacy `/api/runner/artifacts` with several files | Many files expand one request body | The host packs at most 50 files or 6 MiB of content, and at most half of the advertised request budget. It packs only if the server advertises `maxFilesPerRequest`. A refused file is named in the answer and the other files count. |
| `POST /api/v1/runs/{runId}/events` and legacy `/api/runner/logs` | A batch of long log lines can exceed 100 MB | The host ships at most one million text characters per log batch. |
| `POST /api/v1/runners/{runnerId}/claims` and legacy `/api/runner/claim` | Claim preparation can take time | Claims return a lease or a refusal; execution and evidence work continue outside the claim request. The host polls for more work. |
| `POST /api/v1/reviews/attempts/{attemptId}/report` | Review projection can take time; inline command output can enlarge the body | Command capture retains a bounded tail and inline artifact content has a 16 MiB JSON wire budget. The report retains metadata for omitted bodies and the host logs their count. The report acknowledges the fenced verdict before background evidence projection. The host uses a 10 second acknowledgement timeout and replays by idempotency key after a lost response. |
| `POST /api/v1/runs/{runId}/result-finalization` and legacy artifact finalization | Summary generation can take time | The versioned route bounds generation to `TaskServer:ResultFinalizationGenerationTimeoutSeconds` (60 seconds by default, at most 75), returns `Retryable` on timeout, and the host polls with the next attempt. The legacy route queues a retry if its acknowledgement budget is spent. |

A host on the same machine may set its Task Server URL to a loopback listener,
avoiding Cloudflare. This is a transport choice, not an authentication bypass:
in the `networked` profile it must still send its scoped Runner bearer credential.
Do not expose that listener on a public interface or use the `local` profile's
unauthenticated loopback management rule as a substitute for Runner identity.

## Enrol a gate adapter and run a merge canary

Use a Linux host with a current `agent-host host-agent run` service and the
build and test tools required by the selected project. Use the same standalone
Task Server that owns the Studio API's gate subjects. Keep the working bridge
configuration available while testing.

### Upgrade an existing claimed gate worker

New gate leases require an explicit `gate` role. A runner with an unset,
coding or review role receives HTTP 403 with `runner-role-mismatch` on
`POST /api/v1/gates/claims`, even with both claim scopes, a fresh
`gate-executor` advertisement and project access. This applies to every
subject kind on standalone workers and host-agent adapters.

During cutover, keep the old credential, runner instance and state directory
available until its fenced attempts finish. The worker can renew those leases,
advance their phases, report and complete cleanup under their existing fences.
Wait for the worker to drain before exchanging a join token for the same
identity. Exchange revokes its old credential.

The installation owner issues a one-time gate join token for the dedicated
gate identity and grants the host its intended projects using steps 1–4
below. For a standalone worker, configure the issued runner ID and credential
with `RUNNER_ROLE=gate`. For a host-agent adapter, follow step 5. Queued
subjects stay on the claim path until an eligible worker claims them. If the
host is their only executor, use the bridge switch below for new merge and
promotion gates during cutover and `BatchGate__Execution=bridge` for new
batch gates. Confirm a successful claim before restoring claimed routing.

### Enrol and enable the role

1. Through the Studio edge, use an authenticated owner session to send
   `POST /api/v1/management/host-join-tokens` with the following JSON. For a
   browser request, use the session's CSRF header as for other management
   writes.

   ```json
   {"serverUrl":"https://tasks.example.com","runnerName":"build-host-02","role":"gate"}
   ```

   Use the HTTPS Task Server route that the host will use for registration and
   claims. Save the returned `joinToken` to `join.token` on the host with
   mode 0600. The runner ID in the response is `build-host-02-gate` in this
   example. The one-time code expires after 15 minutes.
2. Run the following as the host-agent service user from a checkout containing
   the enrollment script. Use a private directory owned by that user. The
   token envelope supplies the URL, installation ID, runner ID and code.

   ```bash
   (
   set -e
   umask 077
   gate_dir=/var/lib/agent-runner/gate
   mkdir -p "$gate_dir"
   python3 - "$gate_dir" <<'PY'
   import base64, hashlib, json, pathlib, sys

   directory = pathlib.Path(sys.argv[1])
   token = directory / "join.token"
   prefix, body, checksum = token.read_text().strip().split(".")
   if prefix != "aosj2" or hashlib.sha256(f"{prefix}.{body}".encode()).hexdigest()[:16] != checksum:
       raise SystemExit("Invalid join token")
   payload = json.loads(base64.urlsafe_b64decode(body + "=" * (-len(body) % 4)))
   (directory / "enrolment.code").write_text(payload["enrolmentCode"])
   (directory / "installation-id").write_text(payload["installationId"])
   (directory / "server-url").write_text(payload["serverUrl"])
   PY
   bash scripts/enrol-host-principal.sh "$(cat "$gate_dir/server-url")" \
     "$(cat "$gate_dir/installation-id")" "$gate_dir/enrolment.code" "$gate_dir/runner.token"
   rm "$gate_dir/join.token"
   )
   ```

3. Write the following literal assignments to `/etc/agent-runner/gate.env`.
   Use the issued runner ID and the same hostname and Task Server URL as the
   existing adapters. Create the gate home and make the work and state paths
   writable by the service user. Use a distinct state directory. A symlink or
   bind mount of the host agent's or another adapter's state directory is
   still shared state.

   ```dotenv
   RUNNER_SERVER_URL=https://tasks.example.com
   RUNNER_ID=build-host-02-gate
   RUNNER_NAME=build-host-02-gate
   RUNNER_HOSTNAME=build-host-02
   RUNNER_AUTH_TOKEN_FILE=/var/lib/agent-runner/gate/runner.token
   RUNNER_WORKDIR=/var/lib/agent-runner/gate/work
   RUNNER_REVIEW_WORKDIR=/var/lib/agent-runner/gate/verification
   RUNNER_STATE_DIR=/var/lib/agent-runner/gate/state
   ```

   Add this `gate` property to the existing `/etc/agent-runner/host-agent.json`.

   ```json
   "gate": {
     "environmentFile": "/etc/agent-runner/gate.env",
     "homeDirectory": "/var/lib/agent-runner/gate/home"
   }
   ```

4. Give the host access to the canary project using the
   [host project policy under Connect the daemon](#connect-the-daemon) before enabling the role.
   Preserve the existing policy of any coding or review adapters on that host.
   The Task Server must be able to resolve the repository identity in the
   merge subject to the allowed project. The claimed merge transport sends the
   Studio project name as that identity. Check that this value matches the
   registered Task Server project ID or repository ID before cutover. For a
   new canary project, use the Studio project name as the stable project ID
   when [registering the project](setup/identity-and-project-bootstrap.md#register-a-project).
5. The supervisor reads the role configuration at startup. Load the updated
   file through the normal [host-agent service procedure](setup/linux-runner-host.md#host-agent-role-migration)
   during a maintenance window after draining active adapters. After the
   supervisor starts with the new configuration, re-enable any adapters you
   drained for the restart. As the service user, enable the gate role.

   ```bash
   agent-host host-agent enable-role /etc/agent-runner/host-agent.json gate
   agent-host host-agent inventory /etc/agent-runner/host-agent.json
   ```

   Check the supervisor journal for `role=gate adapter started`. Read the
   gate runner's capability detail from the shared host registry
   (`GET /api/v1/management/remote-hosts`). Confirm that `gate-executor`,
   `gate:post-merge`, `gate:git`, and `gate:source-bundle` are fresh and ready.

### Switch one project, record the pass, and roll back

1. On the Studio API, apply `RemoteGate__Transport=canary` and
   `RemoteGate__ClaimedCanaryProjects=<Studio project name>`. Set only that
   project. Apply the deployment configuration through the usual service
   rollout. A project name containing spaces cannot be expressed in this list,
   which splits on commas, semicolons and spaces. Use a project whose configured
   name can be represented exactly.
2. Run the project's normal merge into its integration branch with a
   build/test gate that executes verification. In the Studio API log, look for
   `gate_transport_selected` with `mode=canary route=Claimed reason=claimed-canary`,
   followed by `claimed_gate_subject_created`. Use its subject ID to read
   `GET /api/v1/gates/subjects/{subjectId}` with the installation's authorized
   service access. Confirm the terminal phase is `passed`, the tested SHA
   equals the expected SHA, the attempt names the intended executor, and the
   report proves the plan, policy, HEAD and downloaded bundle. A cached verdict
   or skipped gate supplies no new claimed pass.
3. Read the Studio API's durable
   `<local-state-root>/agentstudio/instances/<instance-key>/claimed-gate-canary/claimed-gate-canary.jsonl`.
   Match the project, gate ID, subject ID, tested SHA, executor and time. A row
   is written only for an OK claimed verdict with complete receipt evidence,
   including start and completion times, expected and tested SHAs, executor,
   gate and run IDs, profile digest, pipeline definition version and toolchain.
   The pass count is installation-wide and includes existing rows. Confirm the
   configured count has been met and verify a new row for this cohort before
   promoting.
4. Apply `RemoteGate__Transport=claimed` when ready to route all supported
   verification gates through the selector. Check for `mode=claimed route=Claimed
   reason=claimed`. `bridge_retirement_ready=true` also requires zero bridge
   invocations in flight. Before this promotion, verify project policy and
   executor readiness for every project that will use the selector.
5. To roll back, apply `RemoteGate__Transport=bridge` and check that the next
   gate logs `route=Bridge`. Gates dispatched before a switch finish through
   their original path. If removing the adapter from service as well, allow
   already queued claimed work to settle before running
   `agent-host host-agent drain-role /etc/agent-runner/host-agent.json gate`
   as the service user. Exit 0 means the role is disabled. Exit 3 leaves the
   claim barrier in place while reconciliation or execution is pending. Run
   `enable-role` after a successful drain to return the adapter to service.
   The post-merge scheduler can choose a connected gate host even in bridge
   mode. After drain its last registration can remain fresh for up to three
   minutes.

### Settings for the gate rollout

| Setting | Default | Who changes it |
|---|---|---|
| Join request `serverUrl`, `runnerName`, `role` | Required. Use `role=gate`. | Installation owner. |
| `host-agent.json` `gate` | Absent. A configured role remains disabled until explicitly enabled. | Host administrator configures it. The host service user runs the role commands. |
| `gate.environmentFile`, `gate.homeDirectory`, `gate.additionalEnvironmentFiles` | First two required when configured. Additional files default to none. | Host administrator. |
| `RUNNER_ID`, `RUNNER_NAME`, `RUNNER_HOSTNAME` | Machine-derived runner ID, `example-runner`, machine name. Set the issued ID and the existing host identity explicitly. | Host administrator. |
| `RUNNER_ROLE` | `coding` for a standalone runner. The supervisor sets `gate` for this child. | Set by the supervisor for managed adapters. |
| `RUNNER_SERVER_URL`, `RUNNER_AUTH_TOKEN_FILE` | IPv4 loopback on port 5030, unset. Use the installation URL and protected role credential. | Host administrator. |
| `RUNNER_WORKDIR`, `RUNNER_REVIEW_WORKDIR`, `RUNNER_STATE_DIR` | `agent-runner-work` and `agent-review-work` under the temporary directory, and `.runner-state` in the work directory. Set dedicated persistent paths for the adapter. | Host administrator. |
| `RUNNER_DRAIN_TIMEOUT_SECONDS` | 3600 seconds. | Host administrator. |
| Host project policy | No project on a newly authenticated host. | Owner in Execution Hosts. |
| `TaskServer:BaseUrl` | Unset. Required on the Studio API for either claimed transport mode. | Studio API deployment administrator. |
| `RemoteGate:Transport` | `bridge`. Accepts `bridge`, `canary`, `claimed`. | Studio API deployment administrator. |
| `RemoteGate:ClaimedCanaryProjects` | Empty. Only matching projects enter the canary. | Studio API deployment administrator. |
| `RemoteGate:ClaimedCanaryRequiredPasses` | 1. Clamped to 1–100. | Studio API deployment administrator. |
| `BatchGate:Execution` | `bridge`. Separate `bridge` or `claimed` switch. Leave it at its existing value for the merge canary. | Studio API deployment administrator. |
| `TaskServer:GateAdmissionMode` | `slot`. The separate `canary` and `grant` modes use host grants. Leave the installed mode in place for the merge canary. | Task Server deployment administrator. |
| `RemoteGate:SshHost`, `RemoteGate:WorkerPath` | Unset. Both must be configured for SSH bridge fallback. | Studio API deployment administrator. |
| `RemoteGate:DetachedWorkerStartGraceSeconds` | 120. Clamped to 15–3600. A detached integration gate worker that never took its start lock this long after launch counts as lost. A started worker that no process runs any more counts as lost at the next probe. | Studio API deployment administrator. |
| `RUNNER_POST_MERGE_STATE_URL` | Unset. The role uses `RUNNER_SERVER_URL` for post-merge state unless a separate Studio API URL is configured here. | Host administrator. |

For ASP.NET environment configuration, replace colons in setting names with
double underscores. The local state root defaults to the Studio API process's
per-user local application data directory. The deployment administrator can
override it with the absolute path `AGENT_STUDIO_LOCAL_STATE_ROOT`. Look up
`<instance-key>` using the effective workspace and content root described by
[`BatchGateStorageRoot`](../../backend/Features/Gates/BatchGate/BatchGateStorageRoot.cs).

## Remote build/test gate capacity

The SSH gate worker uses `RemoteGate:GateSlots` numbered file locks on the gate
host. The default is one slot. Set both values on the dispatching API host, for
example for a gate VM with 24 cores and 48 GB of memory:

```bash
RemoteGate__GateSlots=3
RemoteGate__ProcessorCount=6
```

Budget `GateSlots × ProcessorCount` below the host's online core count and
leave cores and memory for Git transport, Docker, and the operating system.
Three six-processor suites reserve up to 18 of the example VM's 24 cores. Watch peak
memory per suite before raising the slot count. The remote worker warns at
startup if the product exceeds online cores. Local gates use
`LocalGate:GateSlots` (environment variable `LocalGate__GateSlots`), also
defaulting to one.

Operators can change installation gate capacity in Workspace Settings,
Environment, without restarting the API. The saved override applies to new
gates; running gates keep their grant. The
[gate capacity API contract](../system/domains/pipeline.md#gate-capacity-api-contract)
defines the request, validation, permissions, response, and audit record.

Each gate has a private GUID source and worktree directory. Preparation uses
private run folders and locks shared published cache entries; verification npm
cache paths are separated by slot. Playwright uses its isolated workspace and
dynamic ports, and the .NET test hosts use ephemeral loopback ports or in-memory
servers. Avoid fixed listener ports in new gate tests.

- Give the gate container higher CPU weight than the review containers on
  a shared host and check the weights after recreating any container.
  Review load can extend gate runs substantially (measured 21.10.2026:
  2.5-hour gate runs before weighting, then Docker CPU shares set to
  `4096` for the gate and `768` per review container, AGT-3242).

### Sharded suites and additional shard hosts (AGT-3232)

The gate splits a declared `.NET` suite that opts in with a `shards` field
into shards. On one host, a gate takes
additional free gate slots as parallel test lanes. Each lane stands for one
slot's `ProcessorCount`, so the slot budget above also bounds sharded gates. To
spread one gate run across hosts, configure additional shard hosts on the
dispatching API host. Every value except `SshHost` defaults to the
`RemoteGate` value:

```bash
RemoteGate__ShardHosts__0__SshHost=example-runner
RemoteGate__ShardHosts__0__GateSlots=1
RemoteGate__ShardHosts__0__ProcessorCount=6
```

A shard host needs the same release-pinned worker at `WorkerPath`, a trusted
host key and noninteractive SSH, like the primary gate host. Shard hosts are
always reached over SSH; the primary stays the conventional transport, so a
healthy pull worker still takes every unsplit run. A run uses a shard host only
when the subject declares a sharded suite and both the primary host and the
shard host have a free slot. If a shard host fails, the run gets an
infrastructure verdict and is not counted as a code failure, and the host is
skipped for 10 minutes before it is tried again. The gate log lists every shard with its host, lane, duration and
test counts under `--- test-shards.json ---`. The
[pipeline domain map](../system/domains/pipeline.md#sharded-test-suites-in-the-gate-agt-3232)
describes the planning and verdict rules.

### Gate stage memory (AGT-4698)

SSH and pull gate workers, and local gates for plans using stage
declarations, share memory and stage slot leases on their host. Memory capacity comes from the lowest visible cgroup v2 memory limit or
the host's `MemTotal`, with 10% reserved for other memory use. Admission
checks `memory.current` for constrained cgroups and allows for reclaimable
inactive file cache. An explicit effective reservation above the admissible
capacity returns a typed refusal before stage launch. The 1 GiB shared
default retains its capacity clamp. The [build-profile contract](setup/onboard-a-project.md#declare-gate-stage-resources)
describes the fallback and when an uncovered verification stage uses an
exclusive lease.

The gate resolves command bindings and stage declarations from the tested
commit. The Studio's frontend build and .NET test reservations, and the
frontend `GOMEMLIMIT`, come from its `.agent-studio/project.yml` (AGT-4721);
the platform no longer carries them. Its 16 GiB stages need an admissible
capacity of at least 16 GiB (a memory limit of about 18 GiB): a smaller
host refuses them with `stage-capacity` where the former central reservation
clamped. For declared measurements
the host stores the highest process-tree RSS from successful stages by
project, stage or measurement group, declaration fingerprint and host
capacity class. A narrowed invocation, such as a filtered run or guard step,
keeps a separate sample. A new source commit with the same declaration uses the
existing sample. A declared `maxPerHost` limits concurrent processes for the
project and stage across workers.

Admission wait consumes the gate-run budget. Execution consumes both the
remaining run budget and any declared stage budget. Gates release partial
leases before retrying admission and release acquired leases on launch failure,
completion or cancellation. The resource receipt includes the revision,
stage ID, requested and charged bytes, source, admission wait, execution
duration, peak RSS when available, budget and outcome.

The worker watches the cgroup's `oom_kill` counter during each shell stage.
A new kill during an active stage stops its process tree and records
`oom-killed` with the stage command. The shared counter reports the event at
cgroup scope. The dispatcher immediately submits one
replay of the exact candidate. Replay stages take an exclusive memory lease,
waiting for existing stage leases to clear. A repeated OOM remains an
environment failure and leaves the gate host eligible for other deliveries.

### Warm copy of the interface for quick checks (AGT-5573)

A gate host can keep one prepared copy of the Agent Studio interface with a
running build. The [short check](quick-changes.md#the-warm-copy) of a quick
change then builds in seconds instead of about a minute. Without the copy, or
when it cannot be used, the check runs the normal build.

**Switch it on.** Set `QUICK_WARM=1` for the user that runs the gate worker. Any
other value, and no value, means off.

| Way to the host | Where |
|---|---|
| Pull worker | The environment of the service that runs `--pull-build-test-gate-worker`. Restart the service |
| SSH | An environment that a command over SSH receives, for example a line `QUICK_WARM=1` in `/etc/environment` |

The first quick check after that still uses the normal build and starts the copy
in the background. Preparing takes some minutes. To switch it off, remove the
setting: the next gate run on the host stops the copy. The stop command below
does it at once.

**Memory.** The copy reserves 5 GiB in the
[memory admission](#gate-stage-memory-agt-4698) for as long as it runs. The
short check reserves 16 GiB for a possible normal build at the same time, so the
memory limit of the host should be at least 24 GiB. On a smaller host the check
itself pushes the copy out. While a copy is prepared it can use up to
5.6 GiB for a short time; a ready copy stays below 5 GiB. It also needs about
1 GB of disk space.

**When it stops.** There is at most one copy per host. It stops, and the next
quick check starts it again, when

- the host is drained, or the pull worker ends;
- a gate stage could start with the memory of the copy, or the host uses more
  memory than the admission allows. A gate always goes before the copy;
- its build program fails.

A host that is reached only over SSH does not learn of a drain. Use the stop
command there. When the live commit has another `package-lock.json` or other
build settings, the copy stops and a new one starts by itself.

**Commands.** The copy is below `~/.local/share/agentstudio/quick-warm`, or
below `AGENT_STUDIO_LOCAL_STATE_ROOT` when that is set. Run these as the user of
the gate worker:

```bash
export QUICK_WARM_DIR=~/.local/share/agentstudio/quick-warm/copy
bash "$QUICK_WARM_DIR/bin/quick-warm.sh" status
bash "$QUICK_WARM_DIR/bin/quick-warm.sh" stop
tail "$QUICK_WARM_DIR/log" "$QUICK_WARM_DIR/../keeper.log"
```

`status` prints `stopped`, `preparing`, `ready <commit>` or `busy`. `log` is the
output of the running build with the time of each request, and `keeper.log` names
the reason of each stop.

In a checkout the same script works without a gate worker. Then it reserves no
memory, and `stop` is up to you:

```bash
export QUICK_WARM_DIR=/tmp/my-warm-copy
bash scripts/quick-warm.sh start
bash scripts/quick-warm.sh build HEAD
bash scripts/quick-warm.sh stop
```

`start` takes a commit and uses `HEAD` without one. `build <commit> [<folder>]`
writes the site to a new folder, by default `$QUICK_WARM_DIR/site`. It ends with
0 when the build passed, 1 for an error in the code, 3 when the copy cannot be
used now, and 4 when the commit needs another copy. It waits 30 seconds, or the
number of seconds in `QUICK_WARM_TIMEOUT`.

### Gate host disk: cache pruning and disk pressure (AGT-3866)

The gate worker prunes the gate host's own caches before a run, at most once an
hour per host. It removes Node compile cache files (`NODE_COMPILE_CACHE`, or
`<tmp>/node-compile-cache` when unset) and gate workspaces below
`<tmp>/agentstudio-review-gates` that have not changed for
`RemoteGate:CachePruneAgeHours` (default 24, never less than 13 so a running
gate keeps its workspace). Each prune writes one line per target:

```text
remote_gate_cache_pruned target=node-compile-cache path=/tmp/node-compile-cache entries=81234 freed_bytes=54760833024 max_age_hours=24
```

Angular CLI, Vite, ESLint and TypeScript enable Node's compile cache. Node keys
each entry by the module file name and never evicts one, and every gate run
loads `node_modules` from a fresh workspace path, so without the prune the
cache grows by every run (measured 16.11.2026: 51 GB on the gate host).

A gate run that fails while the gate host's run directory or workspace root is
below the critical disk threshold (8 GiB or 5 % free) reports
`FailureKind=DiskFull`. Its reason starts with `Gate host disk pressure:` and
names the path, free bytes and free percent; the batch verdict is
`disk-pressure` and a parked card says the gate failed under disk pressure. The
same applies when the API host's own disk admission turns critical during a
gate run, and a paused batch gate reports `Batch gate paused by disk pressure:`.

## Prelaunch infrastructure failures

The Task Server counts consecutive infrastructure failures per card and failure
fingerprint. Environment preparation, salvage, and results handling report a
typed lease release. A release with one of these codes settles immediately;
the 120 second silence grace applies to a lease that lost authority mid-run.
Such a release never takes the lost-worker continuation path, even when it
names a salvage ref, because no agent process held the authority.
The default budget is three identical consecutive failures. The durable Task
Server accepts `TaskServer:RunnerInfrastructureFailureBudget` from 1 to 20. On
the legacy runner API, set `Runner:RemoteClaimFailureBudget` to the same value.
At the default budget, the first two return the card to Ready. The third parks
it in Escalated with
`runner-environment-broken`, the fingerprint, last error, host, and a recovery
hint. A different fingerprint starts a new count; an operator move from
Escalated to Ready resets the spent budget. A lost-worker release (an agent
process had started) ends the chain on both planes: the legacy API still runs
the lost-worker continuation, the durable Task Server returns the card to Ready
and records the salvage ref as before. A typed release that arrives after the
card has left progress spends no budget and records no escalation. Execution
Hosts lists parked cards and their fingerprints. The activity record is emitted
once on escalation.

The typed release travels on the existing lease-release request: the durable
Task Server's `POST /api/v1/runs/{runId}/lease/release` (`LeaseReleaseRequest`)
and the legacy `POST /api/runner/lease/release` (`RunLeaseReleaseRequest`).
`Outcome` selects the route. These three exact values count against the budget:

| `Outcome` | Sent when |
| --- | --- |
| `runner-environment-preparation-failed` | Repository or worktree preparation failed after its retries, including a failed cleanup salvage during preparation. |
| `runner-salvage-failed` | The prelaunch worktree salvage failed before an agent process started. |
| `runner-results-handling-failed` | Preparing or repairing the task results directory failed before launch. |

Before the coding worker starts, the runner requests each distinct attachment
named by the round. HTTP 404 adds one log entry with the card key and file name
and one sentence to the CLI prompt per missing file. The runner continues with
the other files. Any other download error stops launch. For an unexpected
preparation error the durable runner sends
`runner-environment-preparation-failed` and a short diagnostic on the fenced
release. The legacy runner sends `EnvironmentFailure` and the reason on
completion. Both use the budget above. Stop requests, lost leases, shutdown,
and typed refusals keep their existing handling.

When the project reader refuses an unsupported field, schema version, or required
capability during preparation, the runner sends
`outcome: "project-definition-incompatible"` and includes the parser finding in
the optional `detail` field. On the v1 route the request carries the current
`runnerId`, `instanceId`, `leaseId`, and `fence` and requires `runs:write`.
The Task Server releases the lease and moves a card still in `3-progress`
directly to `5e-escalated` in the same transaction. The response has
`status: "released"` and the released lease. Repeating the same fenced release
returns the released lease without another transition.
The `runner.project-definition.incompatible` event carries the cause, diagnostic,
and recovery instruction to integrate and deploy platform support first, then
deliver the project definition. The Task Server flattens the diagnostic to one
line and keeps its first 1000 characters. This outcome spends no runner
infrastructure budget and clears the previous failure count on the durable Task
Server. The legacy runner API likewise escalates a matching in-progress card
under this cause. Deploy the receiving API before the runner so the new outcome
parks the card on its first refusal. Existing runners can keep sending their
current outcomes.

When the card's own branch carries an invalid `.agent-studio/project.yml` that
is not a compatibility refusal, the coding claim does not report a runner
environment failure (AGT-4822). Preparation of the card checkout returns
`definition:invalid`; the runner then reads the definition at the tip of the
card's integration branch (`refs/remotes/origin/<integration branch>`) and
validates it against that commit's own files. If it is valid, the run is
prepared with it and the agent starts. The round prompt opens with a
`First: repair .agent-studio/project.yml` block that carries the card's issue
text (`ProjectDefinitionIssueText.RefusalReason`). The run log line and, on the
legacy API, a `diagnostic` runner event with code `card-definition-substituted`
name the card SHA, the target ref and SHA, and the issues. If the target's
definition is invalid too or cannot be read, the runner does not start the
agent and sends `outcome: "card-definition-invalid"`. Its `detail` holds the
card's issue text and why the target could not stand in. Both planes move a
card still in `3-progress` to `5e-escalated` on this first release, with cause
`card-definition-invalid` and recovery `send a continue round to this card`.
The durable Task Server records `runner.card-definition.invalid` and an audit
row of the same name. A repeat of the same fenced release returns the released
lease without another transition. This outcome spends no runner
infrastructure budget and never produces `runner-environment-broken`. Gates
never use the target's definition and keep refusing an invalid one. Deploy the
receiving API before the runner.

Other release outcomes retain their existing handling. For infrastructure
failures, `Detail` is an optional single-line diagnostic. The
runner sends the error message plus `worktree=<path>` and `host=<runner host>`
where known. The server replaces line breaks with spaces, trims it, and keeps
the first 1000 characters. That text is the stored `lastError`, and the failure
fingerprint is the first 16 hex characters of the SHA-256 of
`<outcome>:<detail>` in lower case, after card keys, run, attempt and lease
ids, commit SHAs and absolute paths in the detail are replaced by placeholders
(`PreparationFailureText`, AGT-5478). The same defect therefore has the same
fingerprint on every card and in every checkout. Without `Detail`, the server
uses `Outcome` (durable Task Server) or a fixed "failed without a diagnostic"
text (legacy API) instead. Two failures count as identical only when both
values match. A count the legacy API stored before this rule continues, because
its stored reason gives the new fingerprint; on the durable Task Server a card
with an older fingerprint starts its count again once.

### Pause of a host after failed preparations

When several different cards fail on one host before an agent starts, the host
is the likely cause. The Studio API then pauses that host for new coding claims
(AGT-5478). The standalone Task Server has no such pause.

- **Start.** Three different cards failed on the host in the last 30 minutes
  and no preparation succeeded there in between. The three release codes above
  and an `EnvironmentFailure` completion count. Failures of one card alone never
  pause a host; they spend the card's budget as described above. A preparation
  counts as successful when the runner reports the base commit of the run, just
  before it starts the agent. If the agent process then does not start, the
  failure replaces the success.
- **Pause.** For 10 minutes a coding claim of the host answers `Empty` with
  `admissionReason: host-preparation-pause` and the reason. Running work and
  review claims continue, and a drain set by a person stays as it is.
- **Cards.** A failure that belongs to a pause spends no budget. The card
  returns to Ready in its old place and another host can take it at once. When a
  pause starts, the cards that failed since the last success get those attempts
  back, and a card that was escalated only because of them returns to Ready.
  A card that a person moved in the meantime stays where it is.
- **After the pause.** The host gets one card, preferably one that has not
  failed there. If its preparation succeeds, the pause ends. If it fails, the
  next pause is twice as long, at most 60 minutes. A card whose run is stopped
  or lost before a result gives the host another card.
- **End it early.** Use Resume on Execution Hosts,
  `studio-op host resume <runner>` or `POST /api/clients/{id}/resume`. This is
  the action that also lifts a drain. The next pause needs three new failed
  cards and lasts 10 minutes again.
- **Where it shows.** Execution Hosts shows the reason, the end and the failed
  cards. `GET /api/operator/hosts`, `GET /api/clients` and
  `GET /api/clients/{id}/drain-status` carry the same facts as
  [`codingPause`](operator-api.md#runner-hosts). The activity log of the project
  gets one entry when a pause begins (`host-pause-began`, also for a longer
  repeat) and one when it ends (`host-pause-ended`).

A host is the hostname its runner claims with. The state is in
`<TaskRepository>/.metadata/host-preparation-pauses.json` and survives a
restart. The settings are read on every use:

| Setting | Default | Meaning |
| --- | --- | --- |
| `Runner:HostPreparationPause:FailedCards` | 3 | Different failed cards that start a pause |
| `Runner:HostPreparationPause:WindowMinutes` | 30 | How far back failures count |
| `Runner:HostPreparationPause:PauseMinutes` | 10 | Length of the first pause |
| `Runner:HostPreparationPause:MaxPauseMinutes` | 60 | Longest pause |

Execution Hosts reads `GET /api/v1/management/runner-infrastructure-failures`.
The response is a JSON array of parked infrastructure failures. Each entry has
`taskKey` (card key), `attempts` (consecutive identical failures),
`fingerprint` (failure identity), `host` (runner name), and `lastError` (latest
failure detail). The endpoint includes every card in `5e-escalated` with a
recorded runner infrastructure failure, even if the configured budget changes
after escalation. A card leaves the list when it leaves Escalated. The legacy
management API requires the usual management authorization and returns
`Cache-Control: no-store`; the Task Server management route uses the same
response fields.

On preparation, a worktree directory without its `.git` metadata is moved to
`$RUNNER_STATE_DIR/quarantine/<task>/` and pruned from the shared repository's
worktree registration. The runner lists the task's origin salvage refs in its
log, then creates a fresh worktree. The quarantined files remain available for
inspection. On result-file permission errors, the runner calls the allowlisted
`printf '%s\n' '<task>' | sudo -n /usr/local/sbin/agent-runner-deploy chown-results` helper once
and retries the operation. The helper only accepts a task key under the Coding
results root, rejects symbolic links, and restores ownership to the runner
user. If it cannot repair ownership, the error names the path and owner so an
operator can repair it before moving the card to Ready.

## Add a host

For a central or LAN standalone Task Server, use **Environment > Add host**
to [attach a coding role to an observed Linux machine](./setup/linux-runner-host.md#attach-coding-to-an-observed-linux-machine).
The wizard stages the Owner-approved join on the target. The execution host
list changes when the daemon registers.

The local-profile wizard asks for a stable runner name such as
`example-runner` and an SSH target such as `runner@host.example.com`.
Finishing the checklist refreshes the registry.

On Ubuntu, install the base tools and the agent host dependencies:

```bash
sudo apt-get update
sudo apt-get install -y git curl build-essential
sudo npm install --global --prefix /usr/local \
  @anthropic-ai/claude-code@2.1.354 @openai/codex@0.177.4
npx playwright install --with-deps chromium
```

## Link to one host

`#/workspace/settings/remote-hosts?host=<host id or client id>` opens the
Execution Hosts page with that host selected. On a narrow screen it opens the
host detail instead of the list. One more parameter unfolds a section of the
host and scrolls it into view:

| Parameter | Section |
|---|---|
| `section=credentials` | Credentials, with **Add Codex sign-in** for an owner |
| `view=telemetry` | System load |
| `link=<kind>` | Connection |
| `capability=<key>` | Capabilities, at that capability |

**Add Codex sign-in** needs a host that reports at least one
`codex-sign-in:<entry-number>` capability. The Credentials section says so when
the host reports none.

## CLI versions and updates

Execution Hosts lists Codex CLI, Claude Code, and any agy installation
reported by a managed Linux host. Each row has the installed version, the
launcher path, and the age of the host check. Targets are owned by the Task
Server release. A host below target shows **Update due**. A model whose
minimum is newer than the host CLI stays visible but disabled with an explicit
message, for example `needs codex-cli ≥ 0.153 (host has 0.144.1)`.

Choose **Update CLIs** on the host. Claim admission closes immediately, active
runs and reviews drain without interruption, and the row shows active slots and
elapsed drain time. You can cancel before activation. At zero active slots the
Coding daemon calls the fixed `agent-runner-deploy update-clis` allowlist entry.
The helper stages the pinned Codex and Claude packages and probes their
versions, login status, and models. For an update with an agy target, it also
verifies the pinned tarball and probes `agy --version`. It switches the
launchers after the probes and restores the previous links if activation fails. Success and failure are host events. Drift produces
one feed alarm after more than one hour.

The rollout targets are Codex CLI `0.177.4`, Claude Code `2.1.354`, and agy
`1.5.30`. Follow the [CLI rollout runbook](cli-rollout.md).

1. On the central run host, deploy the updated Task Server target and host
   hardening assets, then use **Update CLIs**. The managed action drains both
   `agent-runner.service` and `agent-runner-review.service` before activating
   the requested CLIs and restarting the units. Active attempts finish during the drain.
2. Build the pinned review image through the networked deploy for each
   review container. Drain its review claims (`studio-op host drain
   <client-id>`) and wait until `studio-op host status <client-id>` reports
   `drained` before replacing the container; resume it with `studio-op host
   resume <client-id>` once the new container is verified. A drained container
   claims no new review, so a container on the old image cannot pick one up
   during the update. A worker a recreate still kills is relaunched for the same
   attempt by the replacement daemon ([deploy drain procedure](deploy-drain-procedure.md)).
3. Publish the new `deploy/work-container/Dockerfile` image and promote its
   immutable digest through the work container image manifest. Existing
   per-attempt containers keep their old digest and finish; new attempts use
   the promoted digest. Roll the `backend/Dockerfile` image where the monolith
   runs local Codex work or review.

Both GPT-6.1 models use cached, bounded host probes on credential changes and
periodic refresh; the probe does not run per card. A CLI below `0.166.0` advertises the models as
unavailable with a version explanation without sending provider requests. GPT-6.3 Astra
follows the same rule with the floor `0.177.1`.

## Host release versus the Stable release

Each runner daemon reports its deployment identity - release id, product
version, source commit, and build instant - in registration and in every
capability heartbeat. Each role row shows its version, release id, and a short
commit button that copies the full SHA. Execution Hosts shows the Stable version
this server runs next to the machine and role counts, and each role row carries its own release
with the age it lags, for example `19d behind`.
An omitted identity is tolerated only while the same daemon instance remains
registered. A new instance that omits it clears the previous process's identity
and appears as not reported, so rolling back to a legacy daemon cannot inherit a
newer release and suppress drift detection.

The comparison is server-owned and exposed at
`GET /api/v1/management/host-releases`, so the page and the alarm can never
disagree. It uses the strongest evidence available: an identical commit means
identical code; two build instants give both an order and an age; otherwise the
product versions decide the order without an age. When nothing is comparable the
role reads `release unknown` rather than accusing a host. Without an age the
marker reads `behind Stable for 3h`: how long this server has observed the host
behind, not the build gap.

The same version from another commit is `differs`, not current: the row, the
role, and the header read `differs from Stable 3d61e8b`, and the header names
Stable's commit next to its version (`Stable 0.9.5 · 3d61e8b`). A host that
reports no commit is never current; it reads `release unknown` unless its
version or build instant proves it older. A differing build has no age, so its
alarm, like a version-only `behind`, waits until this server has observed it for
the grace window.

A review role shows the digest-pinned image it runs (`RUNNER_REVIEW_IMAGE_REF`,
see [networked deploy](setup/networked-deploy.md)) next to the image this
server expects for the host, configured as `Release:ReviewImages:<hostId>`
(environment `Release__ReviewImages__<hostId>`). Without that setting the line
reads `No expected image on this server`. A card whose remote review was graded
by a release that was not the Stable build when the report arrived says so in
its Result view (`workerReleaseStable` in the grade file), next to the existing
superseded-worker notice.

The runner reads its commit from `RUNNER_RELEASE_COMMIT`, the assembly's
`+sha.<revision>` metadata, the trailing sha of a stamped release id such as
`20260928T1211Z-v0.9.4-6759fe303`, or the `COMMIT` file the networked deploy
writes into every release folder, and reports only 7 to 40 hex characters; a
build without any of these (`+sha.unknown`) reports no commit. The build instant
comes from `RUNNER_RELEASE_BUILT_AT` or from the release id stamp, in second
(`T064049Z`) or minute (`T1211Z`) precision. The Stable side only has a build
instant when the server runs from a release `build-manifest.json`. A Stable
without a manifest reports the legacy identity, whose `builtAt` stays null on
purpose: that identity also feeds `/api/system/version` and must never claim
timestamp freshness (`BuildIdentityTests`). On such an installation
`behindByHours` is null for every host and the page shows the observed
duration instead. Giving a legacy Stable a build instant needs a deploy-side
source and is tracked as a follow-up, not part of AGT-2826.

A host that is more than 24 hours older than Stable produces one operator-feed
`host_release_drift` alarm, and one only - the alarm re-arms after the host
upgrades. Shorter lags are marked but stay calm, because a rolling update
legitimately leaves a host briefly behind. A host whose heartbeat has gone stale
is an offline problem and does not alarm for drift. Alarm deduplication is recorded
only after a successful operator-feed append. Failed emissions stay pending and
retry on a later watchdog pass, with exponential backoff from 30 seconds capped
at five minutes. Each failed pass logs one aggregate warning. Recovery or removal
of the release clears its pending retry. Deduplication remains process-local. Set
`HostReleaseDrift:GraceHours` to change the window and
`HostReleaseDrift:IntervalSeconds` to change the sweep period.

Why this exists: on 15.09.2026 Stable and the Task Server ran v0.3.0 while
the central run host still ran an agent-host release from 23.08. Remote review
aspects received no diff, every larger delivery drew a code-quality "no unified
diff" concern, and the drift was found only by reading the host release symlink.
On 9.11.2026 (AGT-3648 S4-F12) a review image built from develop of 5 November
served a server built on 9 November. Both said 0.9.5, the image reported no
commit, and the host read `current` while it graded a card into Human review;
AGT-3689 added the `differs` state and the review image identity.

Cards graded off Stable (AGT-3845): when a review role grades a card while it
does not run the Stable build, the grade report records a `workerReleaseStable`
sentence. Execution Hosts counts every card whose newest Remote Review grade
carries one, in a folded line below the hosts
(`GET /api/v1/management/host-releases/off-stable-grades`). Opened, the line
lists the cards that are not accepted or archived, newest grade first and 20 at
a time, with a link to each card; accepted and archived cards are only counted.
On a Human Review
card the same sentence shows next to the acceptance controls with
**Review again on the current build**, which reviews every aspect of the same
delivery again (`POST /api/tasks/{id}/content-review?scope=full`). The card
detail's review resource reports `review-projection-pending` until the
published projection carries the newest grade report. The full card detail sets
`reviewEvidencePending` while a settled review's report is not written yet (the
settlement moves the card first). The client re-reads in both cases, and review
facts are never withheld with the card's Git facts after a lane move.

Root SSH with
`/usr/local/sbin/agent-runner-deploy update-clis 0.177.4 2.1.354` is an emergency
fallback only. Drain first, verify both role rows have zero active slots, and
retain the `agent-runner-deploy` journal entry as incident evidence. Do not run
an unpinned global npm update on a managed host. If the helper is unavailable
during an incident, the 2026-09-12 fallback is a root SSH session followed by
the exact pinned `npm install --global @openai/codex@0.177.4
@anthropic-ai/claude-code@2.1.354`, explicit version checks, and both service
restarts. That path has no staged rollback and must be recorded as an incident.

Provision Claude authentication in the wizard, or afterward with **Sign in
Claude** on the host's provider badge (see [Provider
auth](#provider-auth) below). The wizard's manual path sends
`CLAUDE_CODE_OAUTH_TOKEN` or `ANTHROPIC_API_KEY` through SSH stdin and installs
`/etc/agent-runner/provider-auth.env` as `root:agent` mode `640`. The value is
never retained in Studio, a task, or the repository. Both runner units load the
same file; the runner probe verifies only the process environment and CLI
status. Do not copy credential files from the operator workstation.

## Give the host push identity

The organization must allow repository deploy keys. Generate a unique key for
each host and repository:

```bash
install -d -m 700 ~/.ssh
ssh-keygen -t ed25519 -f ~/.ssh/agent-studio-deploy -C 'example-runner:agent-taskboard' -N ''
cat ~/.ssh/agent-studio-deploy.pub
```

Register the printed public key on the repository with write access, using the
repository API or its **Settings > Deploy keys** UI. Then configure SSH to use
that key and keep fetch and push identities separate:

```sshconfig
Host github-agent-studio
  HostName github.com
  User git
  IdentityFile ~/.ssh/agent-studio-deploy
  IdentitiesOnly yes
```

```bash
git -C /opt/agent-host/source remote set-url origin https://github.com/ORG/REPO.git
git -C /opt/agent-host/source remote set-url --push origin git@github-agent-studio:ORG/REPO.git
git -C /opt/agent-host/source push --dry-run origin HEAD
```

Set the same URLs for the daemon:

```bash
RUNNER_GIT_REMOTE=https://github.com/ORG/REPO.git
RUNNER_GIT_PUSH_REMOTE=git@github-agent-studio:ORG/REPO.git
```

The host card shows the fallback-repository probe separately from project
delivery. A failed fallback probe does not classify every project as read-only
and does not suppress claims whose own repository preflight succeeds.

AGT-2141 added per-project repository URLs and isolated shared clones. Configure
each project repository to move from one remote project to all projects remote.
The fallback URLs above remain startup probe inputs only. Each project clone
uses its registry URL for both fetch and push and repairs both values on every
refresh.

The first claim for each host/project pair, and the first claim after a
five-minute proof expiry, is a preflight offer, not a lease.
The daemon prepares the project's real shared clone, requires its fetch and push
URLs to match the registered repository URL, fetches, verifies the exact
integration branch, then creates and removes a temporary runner ref. This real
write exercises server-side hooks and permissions that a dry-run can miss. A
failure or missing repository URL keeps only that project's card Ready and
appears with its target branch and reason on both the host card and the
project's Execution card. Other projects on the host continue independently.

## Connect the daemon

Register the host identity once and use its returned `id` as
`RUNNER_CLIENT_ID`. Every daemon request presents that value as `X-Client-Id`:

```bash
curl -sS -X POST https://tasks.example.com/api/clients/register \
  -H 'Content-Type: application/json' \
  -d '{"displayName":"example-runner","kind":"service"}'
```

Write `/etc/agent-runner/runner.env` with at least:

```bash
RUNNER_SERVER_URL=https://tasks.example.com
RUNNER_ID=example-runner
RUNNER_NAME=example-runner
RUNNER_CLIENT_ID=example-runner
RUNNER_GIT_REMOTE=https://github.com/ORG/REPO.git
RUNNER_GIT_PUSH_REMOTE=git@github-agent-studio:ORG/REPO.git
# Seeds a newly registered host and remains the fallback for an older server.
RUNNER_MAX_PARALLELISM=2
# Optional additive requirements. Toolchains found on PATH are probed and
# registered automatically (AGT-2987); list only keys the probe cannot see:
# RUNNER_REQUIRED_CAPABILITIES=toolchain:custom
```

A review or gate host that should take Compose-render gate steps
(`toolchain:compose-render`) needs the Docker CLI with the compose plugin on
the service PATH. The host advertises the key only while
`docker compose version` exits 0. See the
[Compose-render gate step](../system/domains/pipeline.md#compose-render-gate-step-agt-2981).

Enable and verify the service:

```bash
sudo systemctl enable --now agent-host
sudo systemctl is-active agent-host
sudo journalctl -u agent-host -n 100 --no-pager
curl -sS https://tasks.example.com/api/clients/example-runner
```

The host card reports daemon state (`running`, `read-only`, or `stopped`), last
claim, active slots, task inflow, last contact, and push status. Active slots
come from the daemon's latest telemetry sample. If that sample or the host
heartbeat is older than five minutes, the last slot value is explicitly marked
stale and rendered quietly instead of being presented as live.

The same card shows the server-owned **Runtime capacity** policy. Change the
slot ceiling, target load, or ramp strategy there and choose **Apply**. The
Task Server versions the update, enforces the ceiling across Coding RUN leases
on the host, and returns it on the next claim poll. The Coding daemon adopts it
without a restart. Existing work continues when the ceiling is lowered; only
new admission stops. The card distinguishes the central ceiling from the last
version explicitly confirmed by the daemon. A matching value alone is not an
acknowledgement. The Task Server records `runtime-capacity.updated` and the
first matching runner poll records `runtime-capacity.applied`, both with actor
and timestamp in the audit ledger. Canonical Remote review commands are
admitted by the Review Executor and do not consume a Coding RUN slot. The host
card no longer projects a separate process-local GATE pool.

`RUNNER_MAX_PARALLELISM` is no longer the live operator control for a versioned
Task Server. It seeds the first registration and remains a compatibility
fallback. Subsequent file changes do not replace the central policy. The daemon
also writes the last accepted policy to
`RUNNER_STATE_DIR/configuration/runtime-capacity.json`. This file is an atomic
last-known-good cache, not an operator configuration surface. A replacement
daemon on the same host restores it before connecting, while the next valid
Task Server response remains authoritative.

Provision a host policy before the first daemon connects by using expected
version `0`:

```bash
curl -sS -X PUT https://tasks.example.com/api/v1/hosts/build-host-02/runtime-capacity \
  -H 'Content-Type: application/json' \
  -H 'X-Client-Id: local-default' \
  -d '{"maxParallelism":4,"targetLoadPercent":80,"rampStrategy":"balanced","expectedVersion":0}'
```

The first Coding runner registered with `hostId=build-host-02` receives that
record instead of seeding a value from its environment. During a Task Server
outage, no new work is claimed and no policy is invented locally. Already
running work continues only inside its existing lease safety window, using the
in-memory or cached last-known-good capacity until normal fenced reconciliation
resumes.

The same host card owns **Project access**. Select all projects or enter the
stable Task Server project ids that this host may claim. The Task Server stores
the allowlist as a separate versioned host policy and applies it to both direct
claims and host-orchestrator work permits. The daemon does not resolve or cache
this list because the server already owns task selection. Removing a project
stops new admission but never interrupts an active fenced lease.

With authentication on (`AUTH=bearer`), a host without a policy holds no
project: it claims no card, review or publication, reads no project, and
receives no repository token (SM-9). Set the policy before the host's first
claim; an empty claim then names the reason `host-project-policy-missing`. An
explicit selected-project policy with an empty list blocks every new claim, as
before. When an existing installation upgrades, every host that had already
registered receives an explicit all-projects policy, audited as
`host-project-policy.migrated`, so its work continues until an Owner narrows
it. The unauthenticated local compatibility store keeps the old rule, in which
an absent policy admits all projects. `TaskServer:RequireHostProjectPolicy`
overrides the choice explicitly.

The runner credential is bound to this host on its first registration. A
registration of the same credential from another host id is refused with
`runner-host-mismatch`, and a host enrolment names the host outright.
Creation uses expected version `0`; later writes use the version returned by
the server:

```bash
curl -sS -X PUT https://tasks.example.com/api/v1/hosts/build-host-02/project-policy \
  -H 'Content-Type: application/json' \
  -H 'X-Client-Id: local-default' \
  -d '{"allowAllProjects":false,"allowedProjectIds":["PROJ-002"],"expectedVersion":0}'
```

Unknown project ids are rejected, stale writes return a version conflict, and
the audit ledger records `host-project-policy.created` or
`host-project-policy.updated` with actor and timestamp. Capability health is
not copied into this policy: the existing Task Server capability advertisement
and canary admission remain the single capability mechanism.

The workspace status bar defines `running` from the Board's `3-progress`
snapshot: a local run needs a running process execution and a remote run needs
an active fenced lease. Its tooltip shows the total as local plus remote. The
Remote Hosts view independently shows telemetry `activeSlots`; when fresh
telemetry and Board leases disagree, both surfaces show a warning icon and keep
the two values visible instead of silently choosing one.

## Capability admission

Each coding and review service refreshes a versioned capability advertisement
every minute. The Task Server treats an advertisement as fresh for three
minutes. New claims declare their role, provider authentication, source,
repository, disk, Task Server connectivity, and any configured toolchain
requirements. Review claims also add the immutable subject's semantic, vision,
Git, or source-bundle requirements.

A first correlated fault marks one capability suspect. Repetition drains that
capability and starts a bounded cooldown. When cooldown expires, exactly one
matching claim becomes the half-open canary. An authoritative typed coding
terminal, with an immutable handoff when required, or an authoritative
non-infrastructure review report reopens normal capacity. Product findings
prove that review infrastructure recovered without becoming a product pass.
Canary failure returns to a longer cooldown. Do not lower
the central runtime capacity as a repair. Healthy capabilities and unrelated
services on the same host continue using the configured slots.

Execution Hosts shows the capability state, reason, first and last failure,
cooldown, canary claim, affected coding and review attempts, and recovery
history. A stale advertisement is explicitly stale. AGT-2142 telemetry appears
as live meters only while both its sample and the host heartbeat are fresh.
Coding and Review processes that advertise the same host id appear below one
physical-machine row. Their role-local slot ceilings stay separate, while CPU,
memory, and activity appear once for the machine. The release is shown per role,
because the Coding and Review daemons are promoted independently and one of them
can lag on its own; the machine row summarises the worst of its roles. Missing
values use a quiet dash rather than an empty meter.

Automatic whole-host drain is reserved for shared foundations: disk full,
invalid lease authority, host network isolation, repository filesystem
corruption, or Task Server authority uncertainty. The UI labels it
**Automatic whole-host drain**. An operator action is stored and labeled
separately as **Operator-requested host drain**. Both block new claims, but
neither kills an existing lease.

## Review parallelism is advertised, not configured

The same minutely capability advertisement carries the review plane's own
recommended parallelism as `RoleMaxParallelism`, and the Review daemon claims
against that number. `GET /api/runner/auto-review-parallelism-recommendation`
reports the same advisor's recommendation, refreshed on request, so the two
surfaces agree except across a refresh boundary. Before AGT-2820 the
recommendation was published and nothing consumed it, so a host kept claiming
up to its static `RUNNER_MAX_PARALLELISM` while the product was already
answering `2`.

`RUNNER_MAX_PARALLELISM` is therefore a bootstrap for Review as well as for
Coding. It seeds the ceiling until the first advertisement is answered and
remains the fallback for an older server. A file change does not replace the
recommendation. Each adopted value is visible in the daemon journal:

```bash
journalctl -u agent-runner-review -n 200 --no-pager | grep 'review slot ceiling adopted'
```

A lowered ceiling stops new claims and never cancels an active review. Pin the
environment value only to hold a host below the recommendation while an
incident is open, and remove the pin afterwards. The systemd drop-in that
pinned `RUNNER_MAX_PARALLELISM=2` during the 2026-09-14/15 incident is such a
pin and can be removed once the host follows the recommendation.

## Review budgets are derived from the model

One review aspect call's wall-clock budget is derived, not configured flat:

```text
base(toolchain) * weight(model) * weight(thinking level) + material
```

clamped to 60 through 7200 seconds. The per-toolchain base is the budget a
small, fast model needs for an aspect prompt with no appended material (Codex
120 s, Claude 240 s, Gemini 180 s). The model weight follows the model class,
not the generation: economy 1.0, mid 1.25, flagship 2.0, and an unrecognized
model 1.5, deliberately above mid so a new flagship is not starved. The
material term grants 0.5 s per 1000 characters of prompt plus appended review
material and is capped at 600 s, so one enormous diff cannot buy an unbounded
budget. Override a single toolchain's base with
`ReviewDecisionOrchestrator:AspectTimeoutSeconds:<cliType>`; the derivation
still applies on top of it.

This is why routing cards to a strong model no longer requires knowing whether
the reviewer can keep up. Before AGT-2820 the budget was a fixed two minutes for
every model, so ten cards queued on `claude-opus-5` lost every review:
`aspect-code-quality` consumed 122202 ms against a 120000 ms limit and was
reported as a broken toolchain, while `aspect-requirement-fit` on the same model
and attempt finished in 78020 ms and passed.

A call that runs out of budget is reported as a budget violation naming the
model and the limit (`violated review-command budget on model '<model>'`), so it
is never read as a verdict about the change. A command that produces no output
at all for `RUNNER_COMMAND_SILENCE_WATCHDOG_SECONDS` (default 600 s, engaged
only when it is tighter than that command's budget) is killed as
`CommandStalled` rather than holding its review slot for the rest of the
budget. A separate no-CPU-progress watchdog can also end the command; whichever
one actually fires first names itself in the report (AGT-2851), see
[Review domain map](../system/domains/review.md#aspect-budget-contract).

## Incident: missing terminal sentinel

A run that delivers work but never emits its terminal sentinel is an incident,
not a completion. The card carries a `missing-terminal-sentinel` gate item
naming the host, the delivery ref and SHA, and the observed cause: an OOM kill,
a signal, a host shutdown, a lost lease, an exceeded run budget, a transport or
durable-output state, or a clean exit with no sentinel. The run is routed to
`4-auto-review` so the delivery is graded, and the line is written so that it
cannot be read as an acceptance.

Both completion planes report it. On the durable v1 plane the incident rides
`CompleteRunRequest.GateItems` to `POST /api/v1/runs/{runId}/completion` and is
recorded on the run's `lifecycle.run-completed` event and its `run.completed`
audit entry. The daemon logs it as:

```text
remote-runner-missing-terminal-sentinel task=<key> plane=durable ref=<ref> sha=<sha>; routing to review as an incident
```

Before AGT-2820 such a run was stamped "Completed out-of-band" into
`5-human-review`, where the acceptance guard correctly refused it because the
delivery is not in the integration branch, so the work was neither reviewed nor
integrated and nothing on the card said so (AGT-2794, AGT-2817, AGT-2819).

When the cause names a host kill under load, treat it as a symptom: check
review parallelism, host load, and orphaned build processes before closing the
incident.

## Provider auth

Every host holds its own Claude and Codex session; never copy a credential
file from another machine (see the runbook's [prohibited recovery
paths](setup/cli-relogin-runbook.md#5-prohibited-recovery-paths)). Both
providers now have a host-owned interactive sign-in reachable from the badge
or a Ready-card wait chip: **Sign in Claude** and **Sign in Codex** (AGT-2712,
AGT-2759). Each starts a bounded SSH session as the runner user, shows only a
browser verification URL (plus a one-time code for Codex), and polls to
completion; the resulting credential is written on the host and never returns
to Studio. Full steps live in the [renewal
runbook](setup/cli-relogin-runbook.md).

The `provider-auth:<cli>` capability is backed by a real periodic probe
(`claude auth status --text` / `codex login status`), cached for a few
minutes, not a static advertisement. While that probe reports the host as
logged out, the capability-admission gate in [Capability
admission](#capability-admission) above keeps both new claims and review
commands off it, and a review command that still hits an auth failure is
classified as review infrastructure (`ReviewInfra`), never a product failure.

**Process hygiene (AGT-2759).** A review or coding worker that dies without a
live daemon watching it can leave its CLI child process running with no
attempt left to report against. The review and coding daemons reap any such
process rooted in the dead attempt's workspace as soon as reconciliation or
report cleanup notices the worker is gone, logging
`cli-process-reaped pid=<pid> age=<seconds>s attempt=<id>`. A daemon startup
and hourly sweep additionally kills any tracked-CLI process whose working
directory was already removed, or that has run longer than the maximum review
dormant age, independent of any attempt record. The running total is exposed
in host telemetry.

## Drain

Use **Drain** before maintenance. Drain blocks new leases immediately. Running
tasks keep their leases and finish normally. The host remains visible and
drained afterward. The equivalent API call is:

Drain is deliberately not a live migration command. Runner assignment changes,
immediate stop-and-switch, cross-host continuation, and the historical A → B → A
route follow the
[runner provenance and host handoff contract](../concepts/completion-review-and-remote-runner-stability.html#provenance).

```bash
curl -sS -X POST https://tasks.example.com/api/clients/example-runner/drain \
  -H 'X-Client-Id: local-default'
```

### Restarting a Review Executor: drain, never restart

The server-side drain above blocks new leases but does not stop the daemon
process. To stop or restart a Remote Review Executor host, drain it on the host
instead. A running review carries thirty to sixty minutes of gate work in a
detached worker, and restarting on top of it loses that work and requeues the
card.

```bash
sudo /usr/local/sbin/agent-runner-deploy drain     # stop claiming, finish, exit
sudo /usr/local/sbin/agent-runner-deploy           # promote a release
```

The host-side drain waits for a request-id-matched daemon acknowledgement
before trusting the slot census. That acknowledgement is written only after an
already-started claim has returned, so an empty census cannot race a claim in
flight. Guarded replacement keeps that acknowledged admission barrier in place
through old-MainPID exit and resolves the live state directory from that
process, not from whichever legacy environment file happens to exist. An
unreadable slot record fails closed. A successful drain leaves the
Review service stopped; release promotion or an explicit
`agent-runner-deploy restart-review` clears the completed drain state and starts
the next generation.

A direct `systemctl stop` or `systemctl restart` is always refused for Review.
Use `agent-runner-deploy restart-review` when the role is idle; it prints the
drain hint when slots are busy. A root operator's explicit override is
`agent-runner-deploy restart-review --force`. Release promotion uses the same
guarded MainPID handoff path. The full procedure, the log lines to check, and
the deliberate fail-closed first-upgrade procedure for daemons that cannot yet
acknowledge the admission barrier are in
[Restart, drain, handoff](setup/linux-runner-host.md#restart-drain-handoff).

### Which release grades an adopted review (AGT-2863)

A restart hands the running detached workers to the new daemon instead of
killing them, so those attempts keep executing the **previous** release until
they end. That is deliberate: no gate work is lost. Two modes decide what
happens around it, and neither ever kills an adopted worker.

| Mode | Command | Behaviour |
|---|---|---|
| Adopt and report (default) | `sudo /usr/local/sbin/agent-runner-deploy` | The new daemon finishes the adopted attempts and claims beside them. Each mismatch is logged once and named on the card. |
| Release drain (opt-in) | `sudo /usr/local/sbin/agent-runner-deploy --restart-review-drain` | Drains Review first, so the replacement starts with no worker of the outgoing release. Use it when the release changes worker-side behaviour. |

`--restart-review-drain` is the existing `drain` followed by the unchanged
promote step; if Review is already stopped it promotes directly. The same
wait can also be asked of a daemon that has already adopted a superseded
worker, by setting `RUNNER_REVIEW_RELEASE_DRAIN=1` in the Review role
environment: that daemon still finishes every adopted attempt, but takes no
new claim until the superseded ones are done.

Every review report now carries the release and the resolved binary path of the
worker that produced the verdict. Where to read it:

- Host journal on adoption: `adopting persisted review ... worker-release=<id>
  daemon-release=<id>`, plus one `review worker release superseded ...` line per
  mismatched attempt.
- Grade file `remote-review-grade-<attempt>.md`: `Worker release`, `Worker
  binary`, and `Daemon release` in the *Immutable subject proof* block.
- Card timeline: `Remote review graded by release <old>, current <new>`.

An attempt adopted from a daemon that predates this provenance reports
`unknown` rather than claiming the reporting daemon's release, and produces no
mismatch notice, because the superseding cannot be proved.

## Retire, revive, delete

### Retire

Use **Retire**, read the confirmation, then choose **Drain and retire**. If work
is running, the server drains first and changes the identity to `retired` only
after the daemon reports zero active slots. With zero active slots it retires
immediately. Retired roles are hidden by default. Use **Show retired** in the
table summary to reveal them; historical attribution remains intact.

```bash
curl -sS -X POST https://tasks.example.com/api/clients/example-runner/retire \
  -H 'X-Client-Id: local-default'
```

### Revive

Choose **Show retired**, then **Revive** on the role row. Start or re-register the daemon
afterward so `LastSeenAt`, daemon state, and the push probe become fresh again.

```bash
curl -sS -X POST https://tasks.example.com/api/clients/example-runner/revive \
  -H 'X-Client-Id: local-default'
sudo systemctl restart agent-host
```

### Delete permanently

Choose **Show retired**, then **Delete** on the retired role row (next to
**Revive**, and also available from the expanded row's Connection section).
Confirm against the runner's own name; the row disappears immediately, no
reload needed. Deletion is only offered for an already-retired client and
cannot be undone.

The server refuses a delete with `409 Conflict` while any of these hold, so an
operator never loses live state by mistake:

| `error` | Meaning |
|---|---|
| `client-online` | The identity is still reporting active work (active slots, or the daemon reports `running`). |
| `client-has-active-lease` | The client currently holds a live run lease on an in-progress task. |
| `client-attempt-process-unknown` | A run lease for this client expired without a confirmed outcome - the local analogue of the standalone Task Server's `process-unknown` lease state. Resolve the task before retrying. |

A client that has not been retired first is refused with `400 Bad Request`
(`client-must-be-retired-before-delete`), not `409`.

```bash
curl -sS -X DELETE https://tasks.example.com/api/clients/example-runner/permanent \
  -H 'X-Client-Id: local-default'
```

A successful delete writes a structured `client-permanently-deleted` log entry
and an Agent Message Bus `lifecycle` event (workspace-scoped, actor and
display name in the payload) alongside removing the identity file.

### Delete retired in bulk

Leftover e2e runs are the common case: dozens of retired identities named
`e2e-<something>-<timestamp>` that will never be revived. The toolbar's
**Delete retired...** action (shown once at least one retired host exists)
opens a dry-run preview: enter a name/id prefix (defaults to `e2e-`), preview
the matching retired identities and their eligibility, then apply. Each
candidate is evaluated with the exact same guards as the single-row delete;
a still-online or still-leased straggler is reported as blocked instead of
silently skipped, and stays retired for a later sweep.

The same flow is available directly over the API:

```bash
# Dry run (default): preview only, never deletes.
curl -sS -X POST https://tasks.example.com/api/clients/retired/purge \
  -H 'X-Client-Id: local-default' -H 'Content-Type: application/json' \
  -d '{"prefix":"e2e-","dryRun":true}'

# Apply: deletes every eligible match.
curl -sS -X POST https://tasks.example.com/api/clients/retired/purge \
  -H 'X-Client-Id: local-default' -H 'Content-Type: application/json' \
  -d '{"prefix":"e2e-","dryRun":false}'
```

The response lists every matched candidate with `eligible`, `refusalReason`
(one of the codes above, or `null`), and `deleted`, plus a `deletedCount`
total. Playwright specs that register throwaway client identities use the
shared `e2e/helpers/e2e-clients.ts` helper, which prefixes every id with
`e2e-` and retires-then-deletes on teardown, so this prefix reliably targets
every fixture leftover even when a spec's own teardown never ran.
