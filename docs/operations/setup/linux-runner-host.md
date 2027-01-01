# Linux agent host (`agent-host`)

Status: Remote daemon runbook. `agent-host` continuously executes server-assigned
projects on a Linux host while retaining the RM-5 one-task diagnostic mode.

Related work: AGT-2092 (runner operations baseline) and AGT-2094 (Admin UI
remote-host onboarding). AGT-2094 uses this runbook as its operational
reference; the UI does not maintain a second copy of these commands.

This is the operator-facing companion to the plan in
[../../concepts/distributed-agent-studio-target-architecture.md](../../concepts/distributed-agent-studio-target-architecture.md)
and the binding lease contract in
[../../concepts/parallel-task-execution.md](../../concepts/parallel-task-execution.md)
§8.2C. The runner code lives under [`runner/`](../../../runner) and consumes only
the Runner API surface added by RM-3 (fenced lease) and RM-4 (log + artifact
upload).

The gate host reverse SSH tunnel to the Studio server is covered in the
[gate host link setup](gate-host-link.md).

## Credential inventory and rotation plans (WI-1)

After updating Studio and Task Server, open Settings > Credentials. Check the
holder and target of each host's provider login, repository deploy key, PAT
fallback and service principal. Host registry observations supply custody
metadata only; never paste credentials or token prefixes into metadata fields.
The Studio inventory also includes deploy secrets and external-store tokens.

Studio-enrolled runner credentials renew automatically over HTTPS by default.
Each role's token file and its containing directory must be writable by that
role's service user. The inventory shows the current expiry, last and next
renewal, failure reason and any refused reuse of a superseded credential.
Use Settings > Access to disable renewal for one role. See
[Automatic credential renewal](networked-task-server.md#automatic-credential-renewal)
for the installation switch, rollover, and recovery after missed expiry.

Every entry is marked `short-lived` or `long-lived`. A refreshable CLI login is
long-lived even if its current access token expires in minutes. A principal
bootstrapped from a file without expiry remains allowed and shows `none`.
Unknown creation and real-use dates stay unknown; a probe is not a real use.

Record `rotationDueAt` and the known renewal date through the existing
Owner-only credential registry metadata API. The inventory retains their
whole-day interval. When an interval cannot be established, Studio supplies a
labelled 90-day manual reminder plan. Dates without issuance metadata are anchored to the first
persisted inventory observation, rather than sliding forward on refresh.
Task Server's direct inventory uses installation creation as its conservative
fallback for unknown source dates. Studio retains its own first observations.

When the Owner feed raises a 14-day or 3-day expiry or rotation warning, rotate
at the target using its existing runbook, replace the host credential, verify
access and let the host report its new generation and dates. For a bootstrap
principal, replace its configured secret file through the established bootstrap
procedure. Updating inventory metadata alone does not rotate a credential.
Stored fallbacks remain allowed for targets without federation and always
retain their long-lived mark (WI-D6 option A). Federation and automatic target
rotation are outside WI-1.

## Subscription quota reporting

Deploy the updated Task Server and Studio before updating coding and review
role images on execution hosts. Both adapters in `agent-host` can claim one quota
probe lease per provider subscription from the Task Server. It reads the usage
under its own service account and reports parsed windows only. For Claude it sends
one short request with a configured Claude model (haiku first, then sonnet) and
reads the `rate_limit_event` line of the answer, so a token from
`claude setup-token` is enough. This request uses a little of the subscription.
The host opens the Claude `/usage` window only when a successful answer has no
usage numbers or no Claude model is configured. If the request fails or takes
longer than 45 seconds, the host logs and reports
`The usage request got no answer.` For Codex it reads `/status`.
A successful reading counts as fresh for admission for 600 seconds
from its observation by default, and for 2,700 seconds when every window reports
a percentage below 70. A failed probe leaves that reading valid until its own
end; `GET /api/v1/quota/readings` reports the failed try in `probeFailedAt`,
`probeError` and `probeFailedHostId`, and `error` is set only without a good
reading. The host logs one line per successful reading, for example
`host quota claude (CLI 2.1.354): week 12 %, five hours 31 %`. Other hosts with a healthy sign-in take over
when the lease expires or a probe fails.
Gate, post, and integration role images do not need this change.

The authenticated host channel uses `POST /api/v1/runners/{runnerId}/quota/claim`
with `instanceId`, `provider`, and a SHA-256 `subscriptionKey`. A granted claim
returns a `probeId` and the Task Server's canonical `subscriptionKey` for
[quota grouping](../../system/domains/runner.md#native-provider-account-bindings-agt-4401).
A healthy host can claim a refresh when the reading reaches 450 seconds of age
with the default TTL. The 150-second lead allows for the 90-second probe lease,
one 30-second Studio sync interval, and scheduling slack. Before the refresh window
opens, the claim returns `granted: false`, `reason: "Subscription reading is fresh."`,
the cached `reading`, and `nextAt` set to the opening time (observation time plus
TTL minus 150 seconds). The host uses `nextAt` to shorten its usual 30-second
poll interval for that provider. Hosts that poll on a fixed cadence can use
the refresh window with the same claim request.

The same runner submits `PUT /api/v1/runners/{runnerId}/quota/report` with that
`probeId`, the same `instanceId` and `provider`, and the exact
`subscriptionKey` from the original claim request. Use the original request key
even when the canonical key in the claim response differs. A report with a
mismatched key returns HTTP 409 (`quota-report-rejected`). Task Server stores
the reading under the canonical key.

The report includes the actual `observedAt` and either the parsed quota
reading (CLI version, plan, window labels, used percentages and reset times; the plan is
empty when the reading comes from a Claude request)
or a short error. The route requires the matching runner identity and provider
capability; read-only keys cannot report. Each subscription has one active
probe lease. Studio pulls the Task Server's parsed readings every 30 seconds
through its internal `GET /api/v1/quota/readings` sync. No terminal transcript, token or account
secret is part of the wire contract.

An older coding or review host keeps its existing claim and execution behavior.
It does not report quota; a mixed fleet starts reporting as soon as one updated
host with the same sign-in is deployed. The Studio server never starts a
provider CLI in the networked profile. If no updated healthy host reports,
the cockpit displays the last observation time and a sign-in availability
reason. Gemini subscription quota cannot be read from an execution host.

## What the agent host is

A single self-contained .NET console process (`agent-host`) that runs on a
Linux host and fills a bounded set of task slots without owning task state:

- **Code arrives and leaves via Git.** An enrolled coding runner fetches and
  pushes using an App token for the repository. A repository-specific delivery
  preflight proves access and the target branch before the server grants a project lease.
  The daemon's startup probe covers only its configured fallback remote and is
  diagnostic.
- **Results leave through a durable outbox** - protocol 2 journals CLI output,
  status, artifacts, Git facts, terminal facts, and the final result envelope
  under `$RUNNER_WORKDIR/outbox/<run-attempt-id>/` before sending them. The
  Task Server acknowledges one immutable result, then accepts an idempotent
  completion. `Done` and `NoOp` enter normal review; blocked, input, and
  genuinely unknown outcomes remain typed. Remote runs are not labelled as
  out-of-band completions.
- **Exactly-one-runner is enforced by the fenced lease** - acquire mints a
  fencing token, a heartbeat renews it, and a rejected heartbeat (`StaleToken` /
  `Expired`) means another holder took over, so the runner abandons the run
  instead of racing it (the §8.2C split-brain guard, enforced runner-side in
  `runner/LeaseHeartbeat.cs`).
- **Assignment is server-owned** - `ProjectSettings.executionRunner` names the
  daemon that may claim a project's cards. The remote claim endpoint and the
  local in-process runner read that same record, so config drift cannot cause
  double pickup. Lease fencing remains the hard takeover guard.
- **Every slot has its own linked git worktree** under
  `$RUNNER_WORKDIR/<project-id>/worktrees/<task-key>`. Each project has a shared
  clone at `$RUNNER_WORKDIR/<project-id>/repo`; it is fetched before a claimed
  task starts. A coding worktree is removed only after the Task Server has
  durably acknowledged the matching immutable result envelope.

### Remote Review Executor service

Run review as a second systemd identity, even when it shares the physical host
with coding. Set `RUNNER_ROLE=review`, use a different `RUNNER_ID`, service
account, credential file, and `RUNNER_REVIEW_WORKDIR`. The managed agent-host
unit supplies the role cgroup policy described in
[runner-host resource governance](../haertung-verteilte-ausfuehrung/target-architecture/resource-governance.md).
Do not point the review root at `RUNNER_WORKDIR`.

The Review Executor advertises Git/source-bundle, semantic, and vision
capabilities, and registers the `toolchain:dotnet`, `toolchain:node`, and
`toolchain:playwright` keys for every tool its probe finds on the unit's
`PATH`. Review plans require them; see the
[review lane runbook](../review-lane-runbook.md) for the typed empty-claim
reason and the review-claim stall alarm. Each claimed ReviewAttempt receives a fresh workspace, cache,
temporary directory, eight-port block, Compose namespace, database namespace,
and fenced cleanup lifecycle. Project commands start from the cleared
[shared test envelope](#shared-test-command-envelope-rt-6). Provider and Git
credentials from the daemon, including names in `RUNNER_REVIEW_CREDENTIAL_ENV`,
do not enter prepare, build or test commands. Semantic review uses its separate
provider authentication path. Coding deploy keys must not be present in the
review unit.

The executor fetches the immutable result ref or verified Git bundle, proves
repository identity, HEAD, tree, and clean state, then proves HEAD again before
every completion, build/test, requirement, quality, documentation, evidence,
artifact, or vision command. A missing ref reports
`ReviewInfra/SnapshotUnavailable`; there is no coding-worktree or Task Server
checkout fallback.

### Remote Review Executor service

Run review as a second systemd identity, even when it shares the physical host
with coding. Set `RUNNER_ROLE=review`, use a different `RUNNER_ID`, service
account, credential file, cgroup quota, and `RUNNER_REVIEW_WORKDIR`. Do not point
the review root at `RUNNER_WORKDIR`.

The Review Executor advertises Git/source-bundle, semantic, and vision
capabilities, and registers the `toolchain:dotnet`, `toolchain:node`, and
`toolchain:playwright` keys for every tool its probe finds on the unit's
`PATH`. Review plans require them; see the
[review lane runbook](../review-lane-runbook.md) for the typed empty-claim
reason and the review-claim stall alarm. Each claimed ReviewAttempt receives a fresh workspace, cache,
temporary directory, eight-port block, Compose namespace, database namespace,
and fenced cleanup lifecycle. Project commands start from the cleared
[shared test envelope](#shared-test-command-envelope-rt-6). Provider and Git
credentials from the daemon, including names in `RUNNER_REVIEW_CREDENTIAL_ENV`,
do not enter prepare, build or test commands. Semantic review uses its separate
provider authentication path. Coding deploy keys must not be present in the
review unit.

The executor fetches the immutable result ref or verified Git bundle, proves
repository identity, HEAD, tree, and clean state, then proves HEAD again before
every completion, build/test, requirement, quality, documentation, evidence,
artifact, or vision command. A missing ref reports
`ReviewInfra/SnapshotUnavailable`; there is no coding-worktree or Task Server
checkout fallback.

#### Private repositories

For an enrolled review executor, bind the host to the project and install the
[GitHub App](github-app.md#give-a-host-access-in-a-networked-profile) on the
repository. Mark the project private in project settings. Studio does this
automatically when the connected App reports it private.

The daemon proves `review:repository-read:<host>/<owner>/<repo>` (lower case,
without `.git`) with a credentialed `git ls-remote`. A successful proof is renewed
every 10 minutes and a failed proof is retried every 2 minutes. A private plan
waits until its key is `ready`. The detached worker uses the same review role
store for the result fetch and a late private integration-base refresh. Build,
test and review commands run without the token. If the key stays unavailable,
check the project binding and App installation coverage.

Marking a project private also re-plans the reviews already queued for it, so
cards that waited before the flip (for example WEB-23) need no reissue.

The credential reaches only the clone and fetch child processes. They clear
every inherited credential helper, ignore the attempt's global Git config,
disable hooks, ask-pass programs, redirects and every transport except
`https`, and use an inline helper that answers only for the scoped host and
path. A private clone is complete rather than blob-filtered, so no later Git
command needs the credential. The integration-ref fetch for baseline
comparison runs after review commands, which may have rewritten the
workspace's Git config, so it fetches into a fresh runner-owned repository and
copies the objects into the workspace over the local transport. Build, test,
preparation and aspect commands never receive the credential in their
environment, and `remote.origin.url` stays credential-free.

Review commands run as the review service account, so any file that account
can read is reachable by candidate code. This is why the token must be
read-only and scoped to one repository: a token leaked by a review of that
repository grants nothing beyond the source the review already holds. Do not
reuse the coding host's credential store or any write-capable token, and use
a separate review service account for repositories whose candidates must not
read each other's tokens.

### MVP boundaries (read before relying on it)

- **Push capability is explicit.** An enrolled host with write access may
  publish a task branch to a bound repository covered by the App. The platform
  owns integration policy.
- **Suitability is explicit and narrow.** `remoteExecutionEnabled` defaults to
  true at project level. Set it false only for machine-bound work such as the
  UpdateService Windows machinery or live-checkout drift scans. Headless
  Chromium, UI tests, and screenshots are remote-capable and use the host-owned
  Mode-A stack.
- **The provider and executable are configurable, not the invocation argv.**
  `RUNNER_CLI_TYPE` selects Claude or Codex; the provider-specific binary
  settings locate the executable. CodingAgentRunner owns headless and protocol
  flags.

## Test host

`agent-runner` (a Hetzner cloud VM at `<runner-host-ip>`; substitute the address
of your own host). SSH key-auth, one sudo-capable user.
For the local profile, expose no inbound Task Server port and reach it through a
supervised `ssh -R`/`-L` tunnel. For the networked profile, the runner connects
outbound to the authenticated HTTPS origin with its enrolled service identity.
The tunnel procedure and health gate are documented in
[remote-runner-persistent-connection.md](./remote-runner-persistent-connection.md).

### Own the Task Server route

Do not run the tunnel as an unattended bare `ssh -N` process. For the current
Windows-to-Linux reverse route, the Task Server's `LinkSupervisor` owns the
connection. Configure and verify it using
[Remote runner: persistent connection](./remote-runner-persistent-connection.md).
The keeper task was disabled on 2026-09-25 and must stay disabled during normal
operation.

For an explicit emergency rollback only, disable the product `RunnerLinks`
entry before registering the repository-owned keeper from the Studio checkout:

```powershell
.\deploy\windows\agent-runner-tunnel\register-tunnel-keeper.ps1 `
    -SshTarget agent-runner `
    -RemotePort 15031 `
    -OrchestratorPort 5031 `
    -IntervalMinutes 5
```

The keeper probes `/healthz` from the Linux host, removes only the matching dead
forward, and recreates it with SSH keepalives and `ExitOnForwardFailure`. Do
not run it alongside the supervisor. If the host can initiate the SSH
connection, the host-owned `autossh` plus systemd form in the linked runbook is
another emergency route.

Treat either tunnel form as an interim local-profile topology. Once an
authenticated private Task Server URL is available to the host, point
`RUNNER_SERVER_URL` at it and disable the tunnel keeper instead of carrying both
routes forward.

### Dedicated Orchestrator Engine for the monolith transition plane

AGT-3059 adds a separate Compose service profile at
[`deploy/compose/monolith-engine/compose.yaml`](../../../deploy/compose/monolith-engine/compose.yaml).
Run it on the central run host, apart from the coding and review daemons. Set
`ENGINE_SERVER_URL` to the installation's HTTPS origin. The loopback runner
link remains an interim `local`-profile route only.
Enroll a separate `engine_` principal with only `orchestration.write` on the
monolith and place its credential in an owner-protected file on the runner host.
Set `ENGINE_CLIENT_ID` to that exact enrolled id, `ENGINE_CREDENTIAL_FILE` to
the credential path, and `ENGINE_VERSION` to the published engine image tag.
The engine container must trust a private installation CA.
Then run `docker compose -f deploy/compose/monolith-engine/compose.yaml up -d`
from a checkout on the host. Compose supervises restarts, and the image health
check probes the engine's loopback health listener. The engine uses per-occurrence
leases, so another instance can take over after lease expiry without a leader.

Leave the three transition profiles in Monolith until AGT-3135 is integrated
on Stable. After that prerequisite, use Workspace Settings > Orchestrator to
start shadow separately for coding completion, review reports, and gate results.
Each profile needs 50 consecutive matching actions by default; reaching that
streak marks it ready, and an operator switches it to Engine with a reason.
The same control rolls it back. A pending Engine occurrence stays durable while
the engine is unavailable; rollback returns pending work to the monolith policy.

AGT-3060 adds the AI Operator profile `Orchestration:Transitions:OperatorDecision`
for the background deciders (run liveness, stale progress, steer timeout,
timeout salvage, gate-environment retry, delivery chain, cause breaker, intake
routing and the acceptance rail). It defaults to `Monolith`: the monolith
decides in process through the shared decision library. With `Engine` the
deciders only record pending `OperatorDecision` occurrences until the engine
decides; set it back to `Monolith` to roll back. While any profile selects the
engine, `curl -fsS http://localhost:<port>/healthz/orchestration-engine`
answers `ready` once an engine instance contacted `/api/v1/orchestration` within
`Orchestration:EngineReadiness:ContactWindowSeconds` (default 30) and
`engine-not-live` (HTTP 503) otherwise; with every profile on `Monolith` it
answers `not-required`. After `Orchestration:EngineReadiness:StartupGraceSeconds`
(default 60) without engine contact, the operator feed of every project shows
one `engine-not-live` alert per outage. Set `OPERATOR_DECISION_CONCURRENCY` in
the engine environment to size the AI Operator stage (default 2).

While coding completion is in shadow, the engine also asks a strong model for
the same transition (AGT-3063). The call is a decision job that a runner
connected to the monolith claims and runs with its own CLI login; no provider
credential is added to the engine. The runner needs a working login for the
`Orchestration:DecisionModel:Cli` family (`codex` by default). The engine waits
up to `SHADOW_DECISION_TIMEOUT_SECONDS` (900) and otherwise records
`decision-unavailable`. The Orchestrator settings panel lists the receipts with
an Evidence link; nothing is dispatched from them.

## Product onboarding from Execution Hosts

The primary setup path is **Workspace Settings -> Execution Hosts -> Set up agent
host**. The action creates a normal visible CLI task, so the existing task
conversation owns live output, operator input, completion, and durable history.
The local controller then runs
[`scripts/remote-runner-onboard.sh`](../../../scripts/remote-runner-onboard.sh);
every provisioning command in that controller is executed through SSH on the
selected host.

Before the task can start, the dialog requires an SSH target, a credential-free
fallback git origin, provider authentication, and one of these Task Server
topologies. The local profile also needs a registered attribution id. The
networked Studio accepts a host enrollment request. Enter explicit project
IDs in the setup dialog. The controller prints the host's comparison code
and waits for the Owner to approve in Studio Access with a second factor.
The waiting host receives its own credential. See
[Enroll a Runner](networked-task-server.md#enroll-a-runner).

| Topology | URL entered in setup | Required proof |
|---|---|---|
| Central | Authenticated TLS URL, for example `https://tasks.example.com` | Remote `curl --max-time 10 <url>/healthz` succeeds. Do not expose the workstation with only `X-Client-Id`; it is attribution, not authentication. |
| Tunnel | Remote listener, normally `http://localhost:15031` | The supervised reverse-tunnel unit from [remote-runner-persistent-connection.md](./remote-runner-persistent-connection.md) is active and the remote health probe succeeds. |
| LAN | Protected HTTPS workstation LAN address and bound Task Server port | Firewall and access controls are explicit, and the remote health probe succeeds. |

A loopback URL on port 5031 names the remote host itself
when evaluated there. Setup rejects them for central and LAN modes. Tunnel mode
must name the listener that actually exists on the remote host. A failed probe
stops before package installation and prints central URL, tunnel, and LAN
remediation instead of waiting on a runner request.

The controller is intentionally repeatable after a host wipe:

1. Verify SSH key access, passwordless sudo, .NET 10, and Task Server health
   from the host. Install the sshd client-liveness drop-in described below.
2. Install or update the `CodingAgentRunner` NuGet global tool and require
   version `0.5.0` or newer, then install the Codex and Claude CLIs.
3. Before the visible setup task starts, provision provider authentication from
   the Studio dialog. For Claude, choose **Sign in Claude** on its provider
   badge (AGT-2759). Studio starts `claude setup-token` as the runner user over
   SSH, shows only its browser verification URL, and polls to completion; the
   remote script writes the resulting token straight into
   `/etc/agent-runner/provider-auth.env` as `root:agent` mode `640` and never
   returns it to Studio. The manual paste flow (Studio sends
   `CLAUDE_CODE_OAUTH_TOKEN` or `ANTHROPIC_API_KEY` only through SSH stdin)
   remains a fallback for a host without a usable SSH target. For Codex, choose
   **Sign in Codex** on its provider badge. Studio starts the host-owned
   `codex login --device-auth` process, shows its browser URL and one-time code,
   and polls to completion. Credential files are never copied from the operator
   workstation.
4. Atomically write `/etc/agent-runner/runner.env` with the Task Server URL,
   stable runner identity, optional `RUNNER_CLIENT_ID`, credential-file path,
   and fallback git origin. Install and start `agent-host.service` through
   systemd. Both Coding and Review units load the shared provider-auth file
   after their existing runner EnvironmentFile. The SSH session never owns the
   daemon process.
5. Prove `systemctl is-enabled`, `systemctl is-active`, agent-host health, the
   variable name in `/proc/<MainPID>/environ`, a fresh provider-auth probe, and
   an authenticated claim or empty-queue response before setup completes.

### SSH session liveness for tunnel hosts

Onboarding writes `/etc/ssh/sshd_config.d/05-agent-runner-client-alive.conf`
with `ClientAliveInterval 30` and `ClientAliveCountMax 3`, checks the effective
configuration with `sshd -T`, and reloads sshd. The server then closes an
abandoned SSH session within roughly 90 seconds, releasing its reverse-port
listener. The Task Server's [link supervisor](./remote-runner-persistent-connection.md#health-and-recovery)
also runs a bounded, same-user listener inspection and cleanup on reconnect.
If the listener remains held, Execution Hosts reports its PID and age and the
supervisor retries at the longest configured interval.

The NuGet package must be published with package type `DotnetTool` and expose
the `agent-host` command. A library-only `CodingAgentRunner` package cannot be
installed with `dotnet tool`; setup reports that packaging mismatch explicitly
and does not silently switch to a source build. The source-publish procedure
below remains a troubleshooting and development fallback, not the product
onboarding path.

### Host enrolment and capacity record

- Set coding slots on the runner's central capacity record with
  `PUT /api/clients/<runner-id>/runner-capacity` and check
  `effectiveMaxParallelism`. The claim response carries the persisted value
  in place of the environment seed. The daemon adopts it at the next claim
  poll, which can be delayed by a closed load gate.

#### Attach coding to an observed Linux machine

The installation Owner uses the join installer to add a coding service under
an existing physical allocation. Select an observed review or gate runner and
its physical parent from the readiness baseline. The parent must have CPU and
memory launch limits, and its approved sibling list must account for the
existing review and gate containers. Keep any SSH bridge gate reserve on that
same profile. If the parent already has a host enrolment, the exchange adds
the coding role with an initial cap of one slot within the approved total.
An existing approval for the same coding identity keeps its configured cap.
The exchange preserves the other roles and caps.

On the Linux machine itself, obtain the fingerprint from its host filesystem.
Confirm the fingerprint and the observed runner's physical parent with the Owner
before issuing the join file.

```bash
printf 'agent-studio/coding-role:%s' "$(tr -d '\n' </etc/machine-id | tr '[:upper:]' '[:lower:]')" | sha256sum
```

For Central URL or LAN binding in standalone Studio, open **Environment >
Add host > Execution host**, choose the observed review or gate runner, and
select **Set up coding role**. Enter the Linux-visible HTTPS origin, the SSH
target and the verified fingerprint above. Verify with a passkey or a fresh
authenticator code. Studio uses the existing coding attachment issuer and
stages the protected join file over SSH. The Task Server account needs
OpenSSH client configuration for the target, a trusted host key and key-based
SSH access with passwordless sudo on the target. The controller account also
needs trusted SSH access. The machine needs a native `agent-studio-setup` release with coding attachment support.

Queue the visible setup task in a project whose controller can SSH to the
target. The generated command passes the enrolled runner ID and uses the
existing native installer:

```bash
bash scripts/remote-runner-onboard.sh --coding-handoff \
  --host "$SSH_TARGET" --server "$TASK_SERVER_URL" --topology central \
  --runner-id "${PHYSICAL_HOST}-coding"
```

Use `--topology lan` for LAN binding. The join file stays on the machine
in `/etc/agent-host/coding-handoffs/<runner-id>.join`. Resume staged setup
with the same inputs if the task was interrupted or the delivery response was
lost. If Studio could not stage the file, check the target, SSH host key and
machine fingerprint, then authorize again after the pending enrolment
expires. Only the role's Task Server registration adds it to Environment.
Use the coding role's provider sign-in action and the existing GitHub App
configuration after registration.

For a command-line handoff, the Owner runs the existing join issuer with the
verified fingerprint (the first field above) and the existing Linux-visible
Task Server route. Use an installer release that includes coding attachment.
The issuer prompts for Owner sign-in and a fresh authenticator code.

```bash
agent-studio-setup join-token --runner-name "$PHYSICAL_HOST" \
  --observed-runner "$OBSERVED_RUNNER" --machine-fingerprint "$MACHINE_FINGERPRINT" \
  --authority-url "$AUTHORITY_URL" --route https --server-url "$TASK_SERVER_URL" \
  --join-token-file "$JOIN_FILE"
```

Use `--route reverse-tunnel --server-url http://localhost:15031` if that is the
approved existing tunnel endpoint. The attachment issuer leaves its keeper in place.
Transfer the protected join file to the Linux host and use the native installer.

```bash
sudo agent-studio-setup --join --unattended --join-token-file "$JOIN_FILE" --agent-cli codex
```

The new runner is named `<physical-host>-coding`. It uses the native
`agent-host.service` supervision profile, the `agent-host-coding` account, and
its own home, state and work directories under `/var/lib/agent-host`. Its binary
is pinned in the coding release directory. Existing review and gate units,
release pointers and credentials remain in place. The join starts the coding
service for registration. The Owner separately authorizes native provider
sign-in and repository access in the coding account, then verifies readiness
before authorizing any canary. The join file grants neither provider nor
repository write credentials.

If interrupted, rerun with the original join file and CLI selection. The
installer reports the enrolment ID and resumes the same credential, including
after a lost exchange response. For a refused exchange, the Owner checks that
ID in the enrolment list and audit. If it is expired or revoked and still
unused, the Owner can authorize a replacement operation. A local administrator
can then move the pending `coding-attachment.json` receipt to protected storage
before using the replacement. If the operation was consumed and its local
receipt or credential is lost, the Owner must recover the same principal
through credential management. Preserve the existing review and gate data.

#### Verify coding readiness

Open Settings, then Environment, and select the machine. The
**Coding readiness** block on the host detail shows, for the machine's coding
role only, whether each proof is proved, missing, failed, stale or unknown:
coding identity (join exchanged and connected), coding executor, repository
push with every project origin preflight, provider login and a named-model
acceptance. Proofs of a review or gate role on the same machine never count
for coding. The block reports "Coding claims closed" until every proof is fresh
and passed and host admission is open. The Task Server placement gates still
decide claims; the block only projects them.

For the Owner, the block offers the smallest missing Owner step through
existing Owner routes: issue a coding join (first-run checklist), authorize
repository access (GitHub settings), open the failing project's Git setup, or
start the native device login on the coding role. An operator sees the same
states and reasons, plus which step waits for the Owner, without action
controls. A stale proof has no Owner step; the role refreshes it on its next
advertisement.

#### Coding attachment API contract

The installer and issuer above wrap these Task Server contracts
(`contracts/TaskServer.Contracts/IdentityBootstrapContracts.cs`,
`task-server/HostJoinTokenEndpoints.cs`):

- `POST /api/v1/management/host-join-tokens` (authenticated Owner
  session) accepts an optional `attachment`
  `{"observedRunnerId": "<review-or-gate runner>", "machineFingerprint": "<64 lowercase hex>"}`.
  It is valid only with `"role": "coding"`. The issued runner ID is
  `<runnerName>-coding`, `runnerName` is the physical host ID, and the enrolment
  never grants repository write. The response adds `enrolmentId`, which the
  join token also carries for resume.
- The [standalone coding role handoff API](../../system/contracts/host-enrollment-api.md#standalone-task-server-coding-role-handoff)
  wraps the same issuer and stages the join file directly on the verified host.
- Issuance fails with `coding-attachment-host-mismatch` unless the observed
  runner is an active review executor or gate principal on the same physical
  host, the host has a CPU and memory reservation, and no other coding executor
  or principal exists there. It fails with `coding-attachment-exists` when the
  coding runner is already registered or an attachment enrolment for it is
  still pending or consumed; resume that operation instead.
- `POST /api/v1/enrolments/exchange` takes an optional `attachment` proof
  `{"enrolmentId", "machineFingerprint", "resumeKey"}`. An attachment enrolment
  requires it; a legacy enrolment rejects it. The proof must name the same
  enrolment and fingerprint, and `resumeKey` is a 64-hex secret the installer
  keeps locally. The credential is derived from the enrolment, code and resume
  key, so repeating the exchange with the same proof after a lost response
  returns the same credential instead of minting a second identity.
- A successful attachment exchange adds the coding role to the parent's host
  enrolment with one slot when it has none; other roles and caps are unchanged.

#### Desired host record

AGT-W63 I03 (Dossier decision D3, option A: one runner-host family) gives
each host one identity and one owned desired record. The Coding and Review
role services stay separate processes with separate principals and token
files, but they share one bounded slot envelope. Review aspects, gates and
verification remain pipeline-library steps run by these roles; there is no
separate quality agent.

**The record.** `/etc/agent-host/host.json` (schema version 1) states the host
facts once:

```json
{
  "schemaVersion": 1,
  "hostId": "build-02",
  "hostClass": "linux",
  "serverUrl": "http://localhost:15031",
  "gitRemote": "git@example.invalid:team/project.git",
  "envelope": { "totalSlots": 3, "codingSlots": 2, "reviewSlots": 1 },
  "roles": [
    { "role": "coding", "principalId": "rnr-build-02-coding", "tokenFile": "/etc/agent-runner/coding.token" },
    { "role": "review", "principalId": "rnr-build-02-review", "tokenFile": "/etc/agent-runner/review.token" }
  ],
  "resources": { "REVIEW_MEMORY_MAX": "6G" }
}
```

`totalSlots` is conserved across both roles; each role cap is a sub-limit and
may not exceed it. Two roles may not share a principal or a token file. The
record holds paths to secrets, never the secrets. An ordinary workstation host
adds `"workstation": { "roots": [...], "tools": [...] }` and keeps the same
role services.

**Generate, never hand-edit.** From the immutable release:

```bash
agent-host host-record check --record /etc/agent-host/host.json
agent-host host-record render --record /etc/agent-host/host.json --out-dir /tmp/host-render
# coding  agent-runner.service         /etc/agent-runner/runner.env
# review  agent-runner-review.service  /etc/agent-runner/review.env
```

`render` writes `runner.env`, `review.env` and `profile.conf` (mode `600`),
each stamped with the record digest. Unit names stay static
(`agent-runner.service`, `agent-runner-review.service`). Every role file pins
`RUNNER_HOSTNAME`, so a restart or a machine rename keeps the enrolled
identity. Each file declares both `RUNNER_HOST_CODING_SLOTS` and
`RUNNER_HOST_REVIEW_SLOTS`, so a value inherited from the service environment
cannot leak in. `remote-runner-onboard.sh --host-record host.json --role
<coding|review>` reads the same record and refuses any flag that disagrees
with it, including an explicit coding or review slot count. The controller
installs the record at `/etc/agent-host/host.json` on the selected host, runs
the installed `agent-host host-record render`, then installs the selected role's
generated EnvironmentFile and generated `profile.conf`. The managed unit's
resource policy reads that profile. Legacy resource directives in that unit's
drop-ins are removed so they cannot override the record; unrelated drop-in
settings remain. Repeat onboarding for each enrolled role service. A record
without the requested role or with an invalid envelope fails before service
replacement. Keep each role's token file provisioned separately on that host.

**Migrating an existing host.** Build the first record from the files already
in place, review the notes, then render and compare:

```bash
agent-host host-record migrate --runner-env /etc/agent-runner/runner.env \
  --review-env /etc/agent-runner/review.env --profile /etc/agent-host/profile.conf \
  --host-class linux --out /etc/agent-host/host.json
```

The import refuses disagreeing shared facts (server URL, origin, push origin,
host id) and shared principals instead of choosing one. A shared fact set in
one role file but absent from the other is also refused, because the record
would apply it to both roles. After building the record, migration renders it
and compares every setting each role file declares with the generated file. A
value the generated file would rewrite stops migration. This includes a
`RUNNER_HOST_CODING_SLOTS` or `RUNNER_HOST_REVIEW_SLOTS` that disagrees with the
other role's slot count, in either file. A peer slot count above zero for a
role whose file was not supplied is refused too. A setting the record cannot
carry also stops migration, for example a TLS pin, a workstation key, a
non-standard work or state directory, or a custom CLI path. The importer names
the file, key and generated value. Remove or align the setting, or keep that
host on legacy onboarding. The generated service files carry the same CLI
lines as legacy onboarding (`RUNNER_CLI_TYPE`, `RUNNER_CLAUDE_CLI_BIN`,
`RUNNER_CODEX_CLI_BIN`). `host-record` refuses an unknown or repeated option,
and a record field it does not know. Every file named by `--runner-env`,
`--review-env` or `--profile` must exist; a missing named file stops migration
before the record is written. Omit `--review-env` only for a coding-only host,
or omit `--runner-env` only for a review-only host. Omit `--profile` only when
there is no existing resource profile to import. A missing `RUNNER_HOSTNAME` is
pinned to the current machine name. Migration preserves `HOST_TOTAL_SLOTS` from
an existing profile, including a shared ceiling below the sum of the role caps;
an invalid ceiling or a profile role cap that conflicts with a role file is
refused. Without that key, the envelope starts at the sum of today's role
slots. The legacy default of two role slots applies only when
`RUNNER_MAX_PARALLELISM` is absent from a role file. An explicit value that is
not an integer stops migration before a record is written. Review the imported
resource values, then use `--host-record` on the normal onboarding controller. The
controller replaces the old `runner.env`, `review.env` (one role at a time)
and `profile.conf` from the record. Legacy onboarding without `--host-record`
continues to import unit resource drop-ins into the existing profile.

**Enrolment on the Task Server.** The Task Server owns the enrolment. With an
administrator principal:

```bash
agent-host host-record enrolment --record /etc/agent-host/host.json --expected-generation 0 \
  | curl -fsS -X PUT -H "Authorization: Bearer $ADMIN_TOKEN" -H 'Content-Type: application/json' \
      --data @- "$TASK_SERVER/api/v1/management/remote-hosts/build-02/enrolment"
curl -fsS -H "Authorization: Bearer $ADMIN_TOKEN" "$TASK_SERVER/api/v1/management/remote-hosts/enrolments"
```

Each change carries the current `generation`; a stale or replayed request
fails with `host-enrolment-generation-mismatch`. A principal can be enrolled
on only one host. Enrolling a second host with the first host's principal
fails with `principal-enrolled-elsewhere`, and a copied first-host token
claiming from another host is refused with `principal-not-enrolled`. Every
new host therefore needs its own enrolled principals. Hosts without an
enrolment keep the earlier runtime-capacity behaviour. Enrolment never
changes a project's parallelism or placement.

**Drain, removal and re-enrolment.** Drain stays on the existing
`POST .../remote-hosts/{hostId}/operator-drain`. Removal is
`POST .../remote-hosts/{hostId}/enrolment/remove` with `{ "expectedGeneration": n,
"reason": "..." }`. It releases the host's principals and refuses new claims
with `host-removed`; in-flight work settles through leases and fences. To
re-enrol, issue a new `PUT` at the removed generation, normally with freshly
enrolled principals.

**Remove only the coding role (H9, decision D4 A).** When review or gate must
stay on the machine, remove the coding role with one resumable operation
instead of the whole-host routes above. Every step can be repeated after a
lost response or a restart; a repeat returns the recorded operation.

1. Drain. An owner, an operator session, or a management principal within
   delegated operator authority stops new coding claims. Renewals, reports,
   salvage and result publication continue. The deadline defaults to 30
   minutes (5 to 240 allowed). A passed deadline only sets
   `drainDeadlinePassed`; the owner then waits or chooses emergency.

   ```bash
   curl -fsS -X POST -H "Authorization: Bearer $ADMIN_TOKEN" -H 'Content-Type: application/json' \
     --data '{"reason":"move coding off build-02","deadlineMinutes":30}' \
     "$TASK_SERVER/api/v1/management/remote-hosts/build-02/coding-role/drain"
   curl -fsS -H "Authorization: Bearer $ADMIN_TOKEN" \
     "$TASK_SERVER/api/v1/management/remote-hosts/build-02/coding-role/removal"
   ```

   Coding claims from that runner are refused with `coding-role-draining`.
   On the machine, `agent-host host-agent drain-role <config> coding` stops
   the local adapter once the Task Server shows zero attempts.

2. Revoke (owner session only, `X-Studio-Session-Token`). `graceful` requires
   `liveAttempts`, `processUnknownAttempts` and `unsettledResults` (retryable
   result finalizations and live post-work attempts) to be zero, otherwise it
   fails with `coding-role-not-settled`. `emergency` is for a lost or
   compromised machine: it fences every remaining coding attempt at once,
   returns a task still in progress to Ready, and needs no prior drain.
   Unpublished local work on that machine may be lost.

   ```bash
   curl -fsS -X POST -H "Authorization: Bearer $ADMIN_TOKEN" -H "X-Studio-Session-Token: $OWNER_SESSION" \
     -H 'Content-Type: application/json' --data '{"mode":"graceful","reason":"coding moved"}' \
     "$TASK_SERVER/api/v1/management/remote-hosts/build-02/coding-role/revoke"
   ```

   In one transaction the Task Server removes only the coding binding from the
   host enrolment (coding cap set to 0, generation increased), revokes only the
   coding runner principal, and records the `task-server-revocation` receipt.
   Review and gate bindings, principals and credentials are unchanged. Later
   coding claims are refused with `coding-role-removed`, and the removed
   identity cannot be enrolled again; a replacement uses a new identity that
   only the owner can issue.

3. Record cleanup (owner session only). Each receipt comes from an existing
   adapter and is tracked separately:

   | Kind | Existing adapter | Allowed outcomes |
   |---|---|---|
   | `upstream-credential` | The Task Server attempt-credential sweep (`outstandingAttemptCredentials` must be 0) and `agent-host --renew-repository-access` for a role-owned deploy key | `recorded`, `not-applicable`, `unreachable` |
   | `provider-sign-out` | The provider CLI sign-out in the coding account, where the provider offers one | `recorded`, `not-applicable`, `unreachable` |
   | `host-file-deletion` | Host administrator deletes the coding token file, provider home and state directories after `drain-role` | `recorded`, `unreachable` |

   ```bash
   curl -fsS -X POST -H "Authorization: Bearer $ADMIN_TOKEN" -H "X-Studio-Session-Token: $OWNER_SESSION" \
     -H 'Content-Type: application/json' \
     --data '{"kind":"host-file-deletion","outcome":"unreachable","detail":"build-02 offline"}' \
     "$TASK_SERVER/api/v1/management/remote-hosts/build-02/coding-role/receipts"
   ```

   The operation stays `cleanup-pending` while any receipt is `pending` or
   `unreachable`; remote revocation is not proof of disk erasure, and this
   operation makes no secure-wipe promise. When all three are terminal it
   becomes `completed` and stays as a tombstone next to the attempt history.
   Revoking a provider account that other hosts share affects those hosts as
   well; check before signing out.

**Typed claim refusals.** No lease or review attempt is minted when a claim
is refused. Coding claims report `placementReason`; review claims report
`admissionReason`:

| Reason | Cause |
|---|---|
| `capability-stale` | A required capability advertisement is past its freshness window. |
| `provider-login-missing` | A required `provider-auth:*` capability is missing or not ready. |
| `repository-proof-failed` | `repository:access`, `git:fetch`, `git:push`, `git:workflow-push` or `repository:filesystem` is missing or failed. |
| `capability-missing` / `capability-unavailable` / `capability-draining` | Another required capability is absent, not claimable, or in recovery. |
| `host-draining` | Operator or automatic whole-host drain. |
| `host-removed` | The host enrolment was removed. |
| `principal-not-enrolled` / `role-not-enrolled` | The caller is not this host's enrolled service for that role. |
| `slot-budget-full` | Coding leases plus review attempts on the host fill `totalSlots`. |
| `role-slot-budget-full` | This role's cap is full. |

A review re-claim is a repair, not a new admission. It reattaches authority to
a worker that is still running, or delivers that worker's loss report. The
envelope therefore does not refuse it, even when the expired lease's slot was
reused meanwhile. The repaired attempt counts again at once, so fresh claims
get `slot-budget-full` until the host is back inside its envelope.

**Offline hosts.** A host that stops renewing keeps its expired lease: it is
not free capacity and the task is not reassigned silently. After the
authority marks the attempt `process-unknown`, an administrator records
containment proof with `resolve-unknown`. Only then does another host claim
the task, under a higher fence. A reconnecting host's late completion with
the old fence is rejected.

## 1. Provision the host

Ubuntu LTS. Install the runtime the runner and the agent CLIs need:

```bash
sudo apt-get update && sudo apt-get install -y git curl build-essential
# dotnet 10 SDK (or runtime) and node 22 via the usual channels, then:
sudo npm install --global --prefix /usr/local \
  @anthropic-ai/claude-code@2.1.354 @openai/codex@0.177.4
npx playwright install --with-deps chromium
```

- Check `~/.bash_logout` for the execution account on a fresh Ubuntu gate
  host. If its `clear_console` command fails without a console, append
  `|| true` to that line. A non-interactive login shell running the gate
  under `set -e` can otherwise return exit 1. Confirm this command prints
  zero (QS-122).

  ```bash
  env SHLVL=0 bash -lc "set -euo pipefail; exit 0" </dev/null
  echo $?
  ```

### Kernel limits for parallel test suites

An agent host runs several .NET and Node test suites at once, and each `dotnet
test`, file watcher, and dev-stack fixture takes inotify instances per process.
On 18.09.2026 four parallel `backend.Tests` suites exhausted the kernel default
of 128 instances and 18 unrelated `TaskServer.Tests` in the concurrent promotion
gate failed with `The configured user limit (128) on the number of inotify
instances has been reached`. That is an infrastructure failure graded as a
product failure, so the host declares the limits instead of discovering them.

`remote-runner-onboard.sh` writes and applies them; a host provisioned by hand
needs the same file:

```bash
sudo tee /etc/sysctl.d/90-agent-runner.conf >/dev/null <<'EOF'
fs.inotify.max_user_instances = 1024
fs.inotify.max_user_watches = 1048576
EOF
sudo sysctl --load /etc/sysctl.d/90-agent-runner.conf
sysctl -n fs.inotify.max_user_instances fs.inotify.max_user_watches
```

Host checklist: `fs.inotify.max_user_instances` is at least **1024** and
`fs.inotify.max_user_watches` is at least **1048576**. Onboarding fails the
kernel-limits phase rather than continuing when either value is still below
target after applying the file.

### CLI version policy and managed updates

The Task Server release owns pinned targets for Codex CLI and Claude Code. The
defaults for this release are Codex CLI `0.177.4` and Claude Code `2.1.354`.
Each Coding and Review daemon reports the installed version, resolved path, and
check timestamp through the same capability probe. Execution Hosts shows the
age of that observation. A yellow **Update due** chip means the installed
version is below the server target. A model-specific message such as
`needs codex-cli ≥ 0.153 (host has 0.144.1)` means the old CLI cannot offer that
model, rather than a provider or account failure.

Use **Update CLIs** on the physical host row. The Task Server closes claim
admission for both Coding and Review, waits for every active slot to finish,
and shows the elapsed drain time and remaining active slots. **Cancel update**
reopens admission until package activation begins. The host then invokes the
allowlisted `agent-runner-deploy update-clis` command with the two release-pinned
versions. The helper installs into an immutable staging prefix and probes both
CLIs for version, login status, and model visibility before switching the
current symlink. A failed install or probe leaves the previous prefix active.
The Task Server records request, terminal outcome, and a deduplicated drift
alarm after more than one hour below target.

Direct root SSH is an emergency fallback only. It was used during the
2026-09-12 incident before the managed action existed. First drain the host in
Execution Hosts and verify that Coding and Review both show zero active slots.
Then, from a root-owned SSH session, run exactly the release-pinned helper:

```bash
sudo /usr/local/sbin/agent-runner-deploy update-clis 0.177.4 2.1.354
sudo systemctl status agent-runner.service agent-runner-review.service --no-pager
sudo journalctl -t agent-runner-deploy -n 20 --no-pager
```

Do not use an unpinned global npm install as routine maintenance. If the helper
or its exact sudoers entry is missing, update the host release and hardening
assets first. If that is impossible during an incident, the historical root-SSH
fallback is the following pinned global install:

```bash
sudo npm install --global @openai/codex@0.177.4 @anthropic-ai/claude-code@2.1.354
sudo -u agent-runner codex --version
sudo -u agent-runner claude --version
sudo systemctl restart agent-runner.service agent-runner-review.service
```

This last path has no staged rollback and must be recorded as an incident. It
is not the normal upgrade procedure.

### Per-host provider authentication

Give every host an explicitly provisioned CLI identity. Do **not** copy the
operator's `~/.claude/.credentials.json` / `~/.codex/auth.json` from the studio.
A copied credential can share refresh-token lineage with the operator session,
so an operator-side re-login or rotation can log out a host during a batch. This
drift occurred on 2026-07-09. Codex's host-owned login and Claude's host-owned
sign-in (AGT-2759) are the permanent replacements for credential-file seeding.
Claude's headless token environment (below) remains the fallback when a host
has no usable SSH target for the host-owned flow.

- **Claude.** Choose **Sign in Claude** on the affected Execution Hosts badge
  or Ready-card wait chip. Studio runs `claude setup-token` as the runner user
  over SSH; the remote script keeps the resulting long-lived token on the host
  and writes it straight into `/etc/agent-runner/provider-auth.env`, restarting
  the installed units. Do not copy the operator's `~/.claude/.credentials.json`.
  Use `claude auth status --text` for the authentication check and
  `claude --version` for the installed CLI check. When SSH access is
  unavailable, fall back to the setup-token flow below.
- **Codex.** Choose **Sign in Codex** on the affected Execution Hosts badge or
  Ready-card wait chip. Studio runs `codex login --device-auth` as the runner
  user over SSH, so Codex writes the host's own credential store. Do not copy
  the operator's `~/.codex/auth.json`. Use `codex login status` for the
  authentication check and `codex --version` for the installed CLI check.
- **Rotation is now per host.** Replace only the affected host's provider-auth
  file and restart its units. Other hosts and the operator's normal Claude login
  remain independent.

Managed provider renewal now records a metadata-only Task Server operation for
the selected host credential generation. The existing Sign in Claude and Sign in
Codex dialogs reserve that operation before SSH starts; duplicate requests use
one idempotency key and an unresolved operation blocks a new login for the same
binding. Closing a browser session cancels its SSH process and reports recovery
required when installation might have started. An installed receipt stays open
until fresh Coding and Review advertisements agree on the new generation and
effective source and each carries a successful real request. Status alone does
not complete renewal. A host or Task Server connection loss leaves the operation
available by ID for inspection. A recovery-required receipt must be resolved by
proving either the old generation on both units with a real request or the new
generation through the same two-unit check before another login starts. An
expired installed receipt can still complete after later new-generation proof;
its deadline blocks a second issuance, not recovery. For an initial API-key
install without a central operation, the host writes a root-only local receipt.
If a unit remains pending, the install fails and restores the previous state
instead of leaving an untracked rollback copy. A process loss between
staging and installation leaves a host receipt with the protected copy path;
a later status check stops affected units and marks local recovery required.
Inspect root-only host receipts under `/etc/agent-runner/provider-renewal/`
when a connection fails before the operation identifier reaches Studio. A failed restore stops affected
units and records the local operation identifier for host recovery.

| Renewal state | Host receipt and copy | Required action |
| --- | --- | --- |
| Intent, consent or staged | Central redacted receipt; host receipt before any file replacement | Fence the expected generation; issue login once. |
| Installed with every unit checked | Host receipt verified; rollback copy removed | Await distinct Coding and Review real requests before central completion. |
| Fenced install with pending unit or no unit yet | Host receipt names pending units and root-only 0600 copy | Retry finalization under the binding lock; discover later units and check their process environments. |
| Unfenced initial install with a pending unit | Local host receipt records the attempt | Roll back and check the prior state; do not leave a pending copy without central operation. |
| Installed operation expired | Central receipt becomes recovery-required; host receipt and copy remain | Accept later new-generation proof or restore and prove the old generation; do not issue a second login. |
| Interrupted after host intent | Host receipt retains the rollback path and reports recovery-required | Stop affected units and inspect or restore the local generation before admission resumes. |
| Rollback fails | Host receipt is recovery-required; copy retained | Stop affected units; never report rollback-restored without checking the restored process generation. |

Claude environment renewal writes an opaque generation marker beside the token
in `provider-auth.env`; no token-derived hash is used as a generation. The host
keeps a protected `root:root 0600` rollback copy while verification is pending.
For API-key provisioning, a pending Review restart writes a host-only
`installed-awaiting-runner` receipt with the copy path and pending units. The
next status poll retries the guarded restart and checks both live unit process
environments before deleting the copy. A failed check restores and verifies the
prior generation; if that cannot be proved, it stops affected units and marks
the host receipt `recovery-required`. If `runner.env`
still has a provider value, identify each daemon's effective source first, then
remove the duplicate through the owned host configuration flow after both units
and a real request prove the shared file. Do not infer token expiry from a
native file or a guessed lifetime. The host-owned API-key path uses the same
protected file and generation check when renewing an existing registry binding.
An API-key install receipt stays pending until both runner units report that
generation and effective source after real provider requests. The setup wizard
shows success only after that receipt completes. If installation or unit
verification fails, the host restores the protected prior file and restarts
changed units; an incomplete restore requires explicit recovery.

Codex and native Claude login renew the CLI's own host store. A rename of
`auth.json` or `.credentials.json` can detach existing clean-context hard links.
Native Claude renewal requires a changed local store after successful CLI login
and status verification. The host advances its opaque timestamp generation if
the CLI rewrites the file within the old timestamp millisecond; an unchanged
store remains unresolved and cannot complete the Task Server receipt.
The host reports local verification only after the expected Coding and Review
units pass live source, digest and generation checks. If a unit is absent, a
centrally journaled login records `installed-awaiting-runner`, the missing unit
and the protected rollback path, and retains the copy. A login without a
central operation rolls back instead of leaving an untracked pending copy.
When a browser-assisted Claude or Codex renewal reports `installed-awaiting-runner`, keep polling its existing sign-in status route with the original SSH target (the Sign in dialogs send it on every poll). After a Studio restart, a poll without a valid target reports the renewal pending and names the missing target; it does not use the host ID as an SSH alias. The host finalizer uses the saved local receipt and binding lock to restart and check late Coding and Review units. It removes the protected rollback copy only after both units use the installed source and generation. A wrong generation triggers restoration; if restoration cannot be proved, the affected units stop and the receipt stays `recovery-required`. Task Server still requires fresh real requests from both units before it completes the operation. Polling never repeats browser consent or token issuance.
Before browser login, the host saves a mode-preserving local copy of the prior
native Claude store. If login, rebinding or a unit restart fails after the store
changes, the host atomically restores that copy, rebinds drained consumers and
restarts the units against the old generation. If any restoration step fails,
it stops the affected units, retains the protected copy for operator recovery
and leaves recovery required. A timeout or cancelled
browser flow before store replacement leaves the prior generation in place.
Keep affected workers drained, then run `agent-host --rebind-provider-auth codex
--drained` or the `claude` equivalent as the runner user. The command refuses
while that provider's CLI processes are active and checks every marker-owned
clean home against the current local store. It does not transfer credentials
between hosts. If a safe drain cannot be proved, leave the operation in
recovery-required state and keep admission parked.

Managed Claude coding requires a long-lived `CLAUDE_CODE_OAUTH_TOKEN` or an
existing environment API key. An interactive `~/.claude/.credentials.json`
alone leaves Claude claims unavailable and asks the owner to provision a
long-lived token. The provider authentication detail identifies the effective
sign-in kind. A pre-turn OAuth refusal marks Claude sign-in expired in
Execution Hosts and Needs you. A successful real provider probe clears the
hold. Other providers on the same host remain eligible. See the clean-context section of
[`docs/system/cli/supported-clis.md`](../../system/cli/supported-clis.md).

### Claude authentication on headless hosts (fallback)

Prefer **Sign in Claude** above, which runs this exact command on the host
itself over SSH and never surfaces the token to Studio. Use this manual path
only when the host has no usable SSH target for the host-owned flow. Create a
long-lived token once on an operator-controlled workstation:

```bash
claude setup-token
```

Complete the interactive flow locally. Do not paste the resulting token into a
repository, container image, task card, shell command, or log. The host contract
is one file for all provider environment credentials:
`/etc/agent-runner/provider-auth.env`, mode `0640`, owner `root`, group `agent`.
Both `agent-runner.service` and `agent-runner-review.service` load this file with
`EnvironmentFile=` after their role-specific environment file. The auth probe
and CLI launch use the resulting process environment as authentication
authority. A separate metadata-only freshness check reads native
`~/.claude/.credentials.json` and `~/.codex/auth.json` files when they exist and
returns only expiry and modification timestamps. It never exposes token values
or treats an unknown file format as signed out.

Provision the complete file through SSH standard input. This example prompts
without echo and keeps the token out of local history and the remote command
line:

```bash
read -rsp 'Claude setup token: ' claude_setup_token && printf '\n'
printf 'CLAUDE_CODE_OAUTH_TOKEN=%s\n' "$claude_setup_token" |
  ssh example-runner '
    set -eu
    umask 077
    auth_tmp=$(mktemp)
    trap '\''rm -f "$auth_tmp"'\'' EXIT
    cat >"$auth_tmp"
    getent group agent >/dev/null || sudo groupadd --system agent
    sudo install -d -m 0750 -o root -g agent /etc/agent-runner
    sudo install -m 0640 -o root -g agent "$auth_tmp" /etc/agent-runner/provider-auth.env
  '
unset claude_setup_token
```

For rotation, generate a replacement with `claude setup-token`, repeat the
atomic stdin provisioning command, then replace every installed runner role.
Coding still accepts an ordinary restart. Review must use the guarded helper:

```bash
ssh example-runner '
  sudo systemctl restart agent-runner.service
  sudo /usr/local/sbin/agent-runner-deploy restart-review
'
```

Omit a unit that is not installed on that host. If Review is busy, the helper
refuses with the drain hint. Run `agent-runner-deploy drain` so the current
reviews finish and the role stops, then rerun `agent-runner-deploy
restart-review` to start the credential-bearing daemon. Never append a token
with an interactive editor or pass it as an SSH argument. When more
providers gain environment-token support, send the complete replacement file
through the same stdin path so this remains the single provider-auth source.

Verify without printing the secret:

```bash
ssh example-runner '
  set -eu
  sudo stat -c "%a %U:%G %n" /etc/agent-runner/provider-auth.env
  for unit in agent-runner.service agent-runner-review.service; do
    systemctl -q is-active "$unit" || continue
    pid=$(systemctl show -p MainPID --value "$unit")
    sudo grep -zq "^CLAUDE_CODE_OAUTH_TOKEN=" "/proc/$pid/environ"
    printf "%s provider environment present\n" "$unit"
  done
  sudo journalctl -u agent-runner.service --since "10 minutes ago" --no-pager |
    grep "runner-provider-auth status=ok binary=claude"
'
```

Finally, run one disposable Claude probe card. On a provisioned host the startup
journal contains `runner-provider-auth status=ok binary=claude`, the capability
`provider-auth:claude` is ready, and the server may offer Claude cards. The five
waiting cards AGT-2490 through AGT-2494 are the live acceptance batch after host
provisioning. A unit test uses a dummy token only to prove environment transport;
only the real `claude auth status --text` probe and a probe card validate a real
token. Provider-auth details and task output must never contain the token.

The Execution Hosts dialog performs the same SSH-stdin provisioning without
placing the secret in a task. It atomically updates the shared file, restarts
Coding, requests the guarded Review replacement, verifies the variable name in
each replacement daemon's `/proc/<MainPID>/environ`, and waits for a fresh
runner probe. A busy Review replacement remains pending until it can drain; it
never bypasses the guard. Studio never persists the value in the database,
repository, task, log, or evidence artifact.

Codex renewal uses the adjacent **Sign in Codex** action when the provider state
is **Unavailable** or **Expiring**. Studio starts a 15-minute SSH session as the
runner user and returns only a session handle, the official verification URL,
and the one-time browser code. After the browser flow, the host runs
`codex login status`. A successful login best-effort restarts Coding and asks
the guarded helper to replace Review so their startup probes publish
`provider-auth:codex` promptly. A busy Review is left running and the ordinary
probe cadence remains the fallback. Studio discards the
URL and code at terminal completion and emits one `provider_sign_in` operator
event containing only host, provider, actor, and outcome. The token and Codex
auth file never leave the host.

**Sign in Claude** (AGT-2759) follows the same 15-minute bounded-session shape:
Studio returns only a session handle and the browser verification URL (Claude's
`setup-token` flow has no separate device code). The remote script redacts the
resulting token out of every line it streams back and instead writes it
directly into `/etc/agent-runner/provider-auth.env`, then verifies with
`claude auth status --text` under that same environment and best-effort
restarts installed units. Studio discards the URL at terminal completion and
emits one `provider_sign_in` event with the same host/provider/actor/outcome
shape. The token never leaves the host in any form, including transiently in
the SSH transcript Studio parses.

Provider capability snapshots refresh every 60 seconds. Execution Hosts shows
**OK**, **Retrying**, **Limited**, **Expiring**, **Unavailable**, or **Unknown**
per CLI, with the probe detail in the tooltip. Provider auth probes run at most
every five minutes, use a 30-second timeout, and run at lower CPU priority on
Linux. A timeout, network failure, token-refresh race, empty output, launch
failure, unsupported command, tool error, or otherwise indeterminate non-zero
exit keeps the last advertised verdict and writes a
`runner-provider-auth-probe-degraded` journal line. Rate limits retain a
provider-scoped **Limited** state until their parsed or bounded reset time. Two
consecutive explicit logout answers are required for `OK -> Unavailable`; only
that transition creates a sign-in-required operator notification and Ready-card
wait reason. A later successful probe writes
`runner-provider-auth-probe-recovered`, clears the matching capability circuit,
and advertises **OK** without a service restart. When credential metadata exposes
an issuer-backed credential expiry, Studio gives a quiet warning during the final 14 days.
Native Codex and Claude access-token expiry is only a refresh hint, not a login
deadline. When the daemon has `CLAUDE_CODE_OAUTH_TOKEN`, its native Claude file
is shadowed and its date does not apply to the active environment credential.
The capability snapshot records this source and whether the native file is
shadowed, without reading or exporting the environment value. Follow
[cli-relogin-runbook.md](./cli-relogin-runbook.md) for renewal.

Do not create provider-specific files such as `claude.env`.

Ready-card wait text follows the same evidence boundary. A fresh rate-limit
probe shows the bounded provider limit. Two consecutive explicit logout probes
show `Waiting for <provider> sign-in`. An unknown provider badge, an expired
capability snapshot, or a missing runner heartbeat instead names the runner as
unreachable, includes the last snapshot time, and points to the Task Server link
or runner service. An `unknown` badge never produces sign-in guidance.

## 2. Build agent-host

Run this procedure from an independently trusted, operator-controlled checkout
and build environment. The checkout, publish output, and approval source must
not be writable by the `agent` service account. On an existing host, complete
[Release approval migration](#release-approval-migration) first. The source
promotion block installs and enables the privileged work launcher only after
publishing succeeds.

```bash
git clone <origin> agent-taskboard && cd agent-taskboard && (
  set -uo pipefail
  release_time="$(date -u +%Y%m%dT%H%M%SZ)" || exit
  release_revision="$(git rev-parse --short=12 HEAD)" || exit
  release_id="$release_time-$release_revision"
  staging_root="$(mktemp -d)" || exit
  dotnet publish runner/AgentRunner.csproj -c Release -o "$staging_root" || exit
  printf '%s\n' "$release_id" >"$staging_root/release-id" || exit
  # Run this from the trusted operator checkout before every promotion.
  sudo ./scripts/harden-agent-runner-host.sh --apply || exit

  # Approve the complete trusted publisher output, before copying to incoming.
  release_digest="$(sudo /usr/local/sbin/agent-runner-deploy --release-digest "$staging_root")" || exit
  approval_file="$(mktemp)" || exit
  printf '%s\n' "$release_digest" >"$approval_file" || exit
  sudo install -d -o root -g root -m 0755 /etc/agent-host /etc/agent-host/release-approvals || exit
  sudo install -o root -g root -m 0644 "$approval_file" \
    "/etc/agent-host/release-approvals/$release_id.sha256" || exit

  incoming_root=/var/lib/agent-runner/deploy/incoming
  incoming_entry="$(sudo find "$incoming_root" -mindepth 1 -print -quit)" || exit
  [[ -z "$incoming_entry" ]] || exit
  # Read trusted output as the operator; write the upload as the service user.
  tar -C "$staging_root" -cf - . | sudo -u agent tar -C "$incoming_root" -xf - || exit
  sudo /usr/local/sbin/agent-runner-deploy
)
```

Run this block together. Each step checks its exit status explicitly, so the
block also stops on failure when used in a shell conditional. A publish failure
stops before hardening or approval installation. A digest failure stops before
approval installation.

The approval is one lowercase SHA-256 digest line, in
`/etc/agent-host/release-approvals/<release-id>.sha256`, owned by `root:root`
with mode `0644` and one hard link. All approval-directory ancestors must be
root-owned, free of symlinks, and not writable by group or others. The canonical
digest covers every relative file name, file content, and directory, including
`release-id`. Write that file before computing the digest; adding, deleting, or
changing any release entry invalidates approval. A dependency closure check,
`--version` success, or copying bytes into root ownership is not publisher
authentication.

Obtain the approval from independently trusted publisher output or a digest
transported through an authenticated publisher channel. Never generate an
approval from `incoming`, the installed release, or an agent-provided checksum.
`--release-digest` only computes a digest; it does not authenticate its input.
The digest and verification commands are root-only and are not in the service
account's sudo allowlist. Run them from the operator session.

The hardening step is a required, separate control-plane promotion. It installs
the checked-out `deploy/agent-host/agent-runner-deploy` at
`/usr/local/sbin/agent-runner-deploy`, and installs
`agent-runner-config-policy` and `agent-runner-deps-closure.py` under
`/usr/local/libexec` with their runtime names. All three files are `root:root`
mode `0755`. Run it before invoking the installed helper so a release cannot use
an older verification or dependency policy.

This step cannot safely be folded into the no-argument release promotion. The
normal incoming directory is writable by the unprivileged `agent` account and
is therefore suitable for daemon payloads that run as `agent`, but it is not a
trust source for code installed into a sudo-authorized root path. Keep the
checkout and this step operator-owned. In particular, a host upgrading from
v0.3.0 must run the step once before its next promotion because its installed
helper cannot update itself.

The selected output binary is `/opt/agent-host/current/agent-host`.
`/opt/agent-runner` is a transition symlink for existing automation; new
deployments and units use only `/opt/agent-host`. Every publish must create a
new release directory. Never publish into the active `current` target or over
the files of a running daemon. The CLR can load metadata and method bodies
lazily, so replacing only part of a live multi-file application can corrupt the
running process even before systemd receives the planned restart.

After the restart the helper records the promotion in
`/var/lib/agent-runner/deploy/last-promotion` and runs its post-restart
completion check: within ten minutes of the activation at least one completion
must be accepted, otherwise it prints the rollback command and exits nonzero.
See [Post-restart completion check](#post-restart-completion-check).

The root-owned deploy helper rejects an invalid or incomplete publish before
changing `current`. It authenticates the private root-owned snapshot against
the publisher approval, then resolves the selected target in `agent-host.deps.json`
and requires every managed runtime assembly by its flattened publish name. It
then runs `agent-host --version` from the staging directory as the
`agent` service user with a 10-second timeout. The sanitized smoke-check
environment receives the root-resolved .NET installation path so it matches the
host runtime even when .NET is installed outside `/usr/share/dotnet`. Only a
candidate that passes provenance, dependency, smoke, and Review restart checks
becomes an immutable release. Missing or mismatched approval refuses promotion
before any candidate executable runs and leaves `current` unchanged.

The validator uses the host's `/usr/bin/python3` standard library. The hardening
migration refuses to install the helper when that interpreter is absent.

Promotion replaces both fixed service processes, then observes their systemd
`NRestarts` counters and active state for 15 seconds. Review is replaced first:
it receives SIGTERM only on its active MainPID, the helper waits for the clean
handoff exit, and then explicitly starts the replacement without stopping
detached workers. The Coding unit then uses an ordinary restart. The single
planned Review replacement may advance `NRestarts` once; any further
counter change, replacement failure, or inactive unit makes the command fail
and prints the previous release id plus an operator rollback one-liner. The
failed release remains immutable for investigation.

Two more commands serve [`studio-deploy`](studio-deploy.md#runner-hosts), which
closes the host in Studio first. Both need the publisher approval of the release
and skip the completion check, because a closed host gets no work:

| Command | Effect |
|---|---|
| `agent-runner-deploy --closed-host <publish-directory>` | Copies the directory to `/var/lib/agent-runner/deploy/closed-host-upload`, drains Review and promotes the copy. The normal incoming directory stays untouched. Fails with `stop-timed-out:<unit>` when the old Coding process needs more than 90 seconds to stop. |
| `agent-runner-deploy activate <release-id>` | Selects a release that is already installed, for example the last one after a failed promotion, and restarts both services. Also ends a crash loop. It has no busy-slot guard, so close the host and wait until it is idle first. |

### Release approval migration

Existing hosts need approvals for the active release and each retained rollback
release before installing the new helper and work launcher. Hardening does not
create these approvals. The launcher verifies the complete resolved release on
every request, including `--stdio`, cleanup, and `--probe`; an unapproved active
release therefore blocks container operations even when no new release is
being promoted.

1. Arrange a maintenance window. Pause claim admission for Coding and Review
   through the existing operator controls and drain active work while the old
   launcher is still available. Preserve the normal Review drain and handoff
   checks; `--force` does not bypass release provenance.
2. For each active or rollback release, recover the exact original publish tree
   from the independently trusted publisher, including all directories and any
   archived `release-id`. Confirm the release identity against the publisher's
   authenticated records and the existing release directory name. Match the
   layout produced by the helper that originally promoted that release:

   **Legacy promotion removed `release-id` from the installed tree.** Hash a
   disposable copy of the trusted publisher artifact with only that marker
   removed if present. An original `dotnet publish` artifact may already lack
   the marker because the old procedure added it only to incoming. Keep the
   original artifact intact. From the trusted operator checkout, before
   upgrading the installed helper:

   ```bash
   trusted_publish=/absolute/trusted/publish
   (
     set -euo pipefail
     approval_tree="$(mktemp -d)"
     trap 'rm -rf -- "$approval_tree"' EXIT
     cp -R --no-preserve=all "$trusted_publish/." "$approval_tree/"
     rm -f -- "$approval_tree/release-id"
     sudo bash ./deploy/agent-host/agent-runner-deploy --release-digest "$approval_tree"
   )
   ```

   **New promotion retains `release-id`.** For a release promoted by the new
   helper, hash the complete trusted publisher tree, including the unchanged
   marker, with `sudo bash ./deploy/agent-host/agent-runner-deploy --release-digest
   /absolute/trusted/publish`. Do not apply the legacy conversion to this layout.

   Install the resulting digest as above under that release's existing
   directory name. The verifier hashes the complete installed tree in both
   cases; it does not ignore `release-id` or modify installed releases. Do not
   hash the host's current tree and bless it. A publisher digest for the original
   tree including `release-id` cannot approve a legacy tree without the marker;
   obtain the trusted artifact or an authenticated digest for the legacy layout.
   If neither is available, leave admission paused and restore or promote a new
   independently approved release before resuming container work.
3. Verify the active release and each intended rollback target with the new
   checked-out verifier before enabling the new launcher:

   ```bash
   (
     set -uo pipefail
     active_release="$(readlink -f /opt/agent-host/current)" || exit
     sudo bash ./deploy/agent-host/agent-runner-deploy --verify-release "$active_release" || exit
     # Repeat for each real, retained rollback release directory.
     sudo bash ./deploy/agent-host/agent-runner-deploy --verify-release "/opt/agent-host/releases/<rollback-id>" || exit
     sudo ./scripts/harden-agent-runner-host.sh --apply || exit
     sudo /usr/local/sbin/agent-runner-deploy --verify-release "$active_release"
   )
   ```

   Run this block together. Explicit exit checks preserve the verification
   precondition even inside a shell conditional. Both release verifications
   must succeed before launcher installation can proceed. Verification is
   silent on success and exits nonzero on refusal. Investigate a refused tree
   or restore it from trusted publisher output. Keep its existing approval
   while investigating unexplained changes. If installation or the final
   installed-verifier check fails, keep admission paused and resolve that
   failure before continuing.
4. Resume admission only after the installed verifier succeeds and the existing
   work-container canary verifies launcher admission. Keep approval files for
   every active, detached-worker, or rollback release as long as that release is
   retained. Before using a printed rollback command, verify its target with
   `--verify-release`; switching `current` alone does not admit an unapproved
   release.

## 3. Configure

Every value has an environment-variable default (systemd-friendly); the per-task
identifiers can also be passed as flags. `agent-host --help` prints the full
list.

`RUNNER_*` remains the bootstrap-compatible canonical prefix. Every variable
also accepts the matching `AGENT_HOST_*` alias, for example
`AGENT_HOST_SERVER_URL`; when both forms are set, `RUNNER_*` wins. Stable
identity values such as `RUNNER_ID=example-runner` are not renamed.

| Env var | Flag | Default | Meaning |
|---|---|---|---|
| `RUNNER_SERVER_URL` | `--server` | `http://localhost:5030` | Task Server base URL (or the tunnelled address). |
| `RUNNER_POST_MERGE_STATE_URL` | `--post-merge-state-url` | `RUNNER_SERVER_URL` | Studio API URL for T3 containment facts. Set it when the integration host connects directly to the Task Server. |
| `RUNNER_POST_MERGE_ENABLED` | `--post-merge` | `true` | Set to `false` in a coding role to keep after-merge claims off that role. |
| `RUNNER_POST_MERGE_MAX_LOAD_PER_CORE` | `--post-merge-max-load-per-core` | `0.5` | Load per core up to which an after-merge check starts on this host, from 0.1 to 4.0. Another value stops the start. The coverage run keeps `COVERAGE_RUN_MAX_LOAD_PER_CORE`. |
| `RUNNER_POST_MERGE_DEDICATED` | `--post-merge-dedicated` | `false` | Set to `true` to set this coding host aside for after-merge checks. Other hosts leave the windows to it while it asks for them. See [dedicated host](#post-merge-develop-checks). |
| `RUNNER_ID` | `--runner-id` | `agent-runner-<host>` | Stable lease owner identity. Fencing is per task, not per pid. |
| `RUNNER_NAME` | `--runner-name` | `example-runner` | Board-facing runner/project name. |
| `RUNNER_CLIENT_ID` | `--client-id` | (none) | Optional attribution label. It is not authentication and grants no access. |
| `RUNNER_GIT_REMOTE` | `--git-remote` | (none) | Startup push-probe repository and legacy one-shot fallback. It is never inherited by a project clone. |
| `RUNNER_WORKSPACE_GIT_REMOTE` | `--workspace-git-remote` | (none) | Exact private workspace origin to check independently at daemon startup. Use a credential-free GitHub URL. |
| `RUNNER_WORKSPACE_GIT_REQUIRES_PUSH` | `--workspace-git-requires-push` | `false` | Require a managed temporary-ref push and delete proof for the workspace origin. |
| `RUNNER_GIT_PUSH_REMOTE` | `--git-push-remote` | (fetch URL) | Startup push-probe and legacy one-shot write URL. It is never inherited by a project clone. |
| `RUNNER_BRANCH` | `--branch` | (base branch) | Branch to check out for the run. |
| `RUNNER_BASE_BRANCH` | `--base-branch` | `main` | Fallback when the task branch is absent on origin. |
| `RUNNER_WORKDIR` | `--workdir` | `$TMPDIR/agent-runner-work` | Where repo checkouts, result files, and attempt evidence live. |
| `RUNNER_ROLE` | `--role` | `coding` | `coding`, the separately registered `review` service, the separately registered `gate` service, or the separately registered `integration` service. The gate role uses its own runner identity, credential, state directory, and disposable `RUNNER_REVIEW_WORKDIR`; see the [claimable gate contract](../../system/domains/runner.md#claimable-gate-host-and-task-api). The integration role (AGT-3061) claims accepted deliveries from a standalone Task Server under the project's publication lease, merges them into the registered integration ref in a disposable repository below `RUNNER_STATE_DIR`, and pushes without force; its enrolled identity needs write access and project binding. |
| `RUNNER_REVIEW_WORKDIR` | `--review-workdir` | `$TMPDIR/agent-review-work` | Disposable review-only workspace, cache, temp, and evidence root. Must differ from `RUNNER_WORKDIR`. Settled attempt workspaces are removed after report acceptance; inactive attempt remnants older than 72 hours are swept hourly, with a combined size budget across this root and its `-stale` sibling. The reusable `.baseline-cache` and `.dependency-cache` are preserved; the obsolete `.verify-cache` of older releases ages out like an attempt workspace; the shared NuGet folder `.dependency-cache/nuget-packages` drops package versions older than 30 days while no attempt is active. Attempt temp directories live in `/tmp/rv-<digest>` and are removed with their attempt; see [Baseline verify result cache](#baseline-verify-result-cache) and [Verification receipts](#verification-receipts). |
| `RUNNER_PREPARATION_COPIES_MAX_GB` | env only | `20` | Combined coding preparation copy budget in decimal GB across projects under the work directory. The lower of this budget and 15 percent of disk capacity applies. The oldest unreferenced copies are evicted first. |
| `RUNNER_REVIEW_RETENTION_GIB` | none | `20` | Combined budget in GiB for inactive review attempts and their temp directories, including the review work root's `-stale` sibling. Oldest attempts are removed first. Active attempts and current-root reusable caches are preserved; abandoned caches in the stale sibling count toward the budget. Divide the host budget across containers with separate work roots. |
| `RUNNER_REVIEW_CREDENTIAL_ENV` | `--review-credential-env` | (none) | Legacy review credential allowlist. It does not admit credentials into RT-6 project commands; semantic review and Git fetch use separate authentication paths. |
| `TEST_ENVELOPE_CORES` | env only | `3` | Shared CPU token for review, build-test gate and post-merge commands. Integer `1..64`; invalid values use `3`. Sets `DOTNET_PROCESSOR_COUNT` and Linux worker `cpu.max`. Configure consistently on every execution service; see [Shared test command envelope](#shared-test-command-envelope-rt-6). |
| `RUNNER_REVIEW_GIT_CREDENTIALS_FILE` | `--review-git-credentials-file` | (none) | Local profile review only. Owner-only `git credential-store` file with one read-only, repository-scoped `https://` credential per private repository. Registers `review:repository-read:<host>/<owner>/<repo>` and is used only by the review clone and fetch processes; see [Private repositories](#private-repositories). |
| `RUNNER_REVIEW_NO_CPU_PROGRESS_SECONDS` | `--review-no-cpu-progress-seconds` | `900` | Floor for the hang watchdog on review commands. A command's whole process tree must burn at least one percent of one core within the *effective* window; otherwise the tree is killed and the attempt is reported as `ReviewInfra/NoCpuProgress`. The effective window is `max(this value, 50%` of that command's own budget`)` (AGT-2851), so a legitimately quiet suite with a large budget is not killed for sitting near 0% CPU during a real test wait. `0` disables the watchdog outright, ignoring the budget-derived floor. Linux only: the tree's CPU time is read from `/proc`. See [Review parallelism and build-server isolation](#review-parallelism-and-build-server-isolation). |
| `RUNNER_REVIEW_TOOL_STEP_PARALLELISM` | `--review-tool-step-parallelism` | `3` | Tool steps (build, test, lint) one Remote Review attempt runs at the same time when its plan marks them independent (AGT-4654). Also capped by the test-envelope cores and by four lanes. `1` restores the serial loop. See [Tool steps side by side](../../system/domains/review.md#tool-steps-side-by-side-agt-4654). |
| `RUNNER_REVIEW_ASPECT_PARALLELISM` | `--review-aspect-parallelism` | `4` | Agent review aspects one Remote Review attempt runs at the same time, after its tool commands have finished (AGT-3424). `1` runs them serially; values above `4` are capped at `4`. The aspects share the attempt's review slot, so this does not admit more attempts. See [Aspect execution within one attempt](../../system/domains/review.md#aspect-execution-within-one-attempt-agt-3424). |
| `RUNNER_STATE_DIR` | `--state-dir` | `$RUNNER_WORKDIR/.runner-state` | Durable slot, attempt, PID, worker result, and file-backed output state used for planned restart reattachment. Keep it on persistent local storage. The daemon removes this variable and its `AGENT_HOST_STATE_DIR` alias from coding and review child processes. |
| `AGENT_STUDIO_CLEAN_CONTEXT_ROOT` | none | `$XDG_STATE_HOME/agent-studio/clean-context` or `~/.local/state/agent-studio/clean-context` | Persistent non-temporary root for task-isolated Claude and Codex homes. Keep it on host-local storage. The same task reuses its marker-validated home across attempts and daemon restarts; inactive homes and their transcripts expire after 90 days, including homes for completed or archived cards. |
| `RUNNER_CLI_TYPE` | `--cli-type` | `claude` | Default coding provider. Accepted values are `claude` and `codex`; a card-level typed run spec may select either available provider. |
| `RUNNER_CLAUDE_CLI_BIN` | `--claude-cli` | `claude` | Claude binary used for Claude-pinned cards when the primary CLI is Codex. The native setup flow writes the discovered path. |
| `RUNNER_CODEX_CLI_BIN` | `--codex-cli` | `codex` | Codex binary used for Codex-pinned cards and the GPT-only project chat path when the primary CLI is Claude. The native setup flow writes the discovered path. |
| `RUNNER_CODEX_IMAGE_TASKS` | | Empty | Comma-separated task keys or `*` that opt detached Codex coding launches into image generation. [Tool group settings](../../system/domains/cli.md#tool-groups-in-detached-codex-coding-runs). |
| `RUNNER_CODEX_WEB_TASKS` | | Empty | Comma-separated task keys or `*` that opt detached Codex coding launches into web search, for claims taken directly from Task Server and for direct starts with `--task`. For Studio claims the card's `allowWebAccess` decides once this host runs a runner that enforces it; an older runner still reads this list too. [What decides the web search of Codex](../../system/domains/cli.md#rollout-of-the-web-access-level). |
| `RUNNER_REPOSITORY_KEY_FILE` | none | (none) | Owner-only file with this host's key for fetching GitHub App repository tokens in the local profile. See [GitHub App](github-app.md). A networked host needs none. |
| `RUNNER_AUTH_TOKEN_FILE` | `--auth-token-file` | (none on loopback) | Protected file containing the owner-enrolled Runner service credential. Used for bearer mode and initial certificate issuance. |
| `RUNNER_HOST_CERTIFICATE_FILE` | `--host-certificate-file` | (unset) | Enable [mutual TLS](networked-task-server.md#host-identity-with-mutual-tls-wi-7) with an absolute owner-only PEM path outside the work and state directories. The runner renews from half-life. |
| `RUNNER_AUTH_TOKEN` | none | (none) | Compatibility environment input. Prefer the credential file so the secret is absent from process diagnostics. |
| `RUNNER_TTL_SECONDS` | `--ttl` | `900` | Requested lease TTL; the server clamps it. The default grants a bounded 15-minute authority window so an already-claimed run can survive ten minutes of transport loss. |
| `RUNNER_HEARTBEAT_SECONDS` | | `30` | Renew cadence, kept below the TTL. |
| `RUNNER_RUN_TIMEOUT_SECONDS` | none | `86400` (24 hours) | Host fallback for a normal coding CLI launch when the claim supplies no run timeout. See [Coding time limits](#coding-time-limits). |
| `RUNNER_CHAT_SESSIONS` | `--chat-sessions` | on | Project chat turns run in one open Claude Code or Codex session per conversation (AGT-5167); `0` or `false` keeps one CLI process per turn. A turn that gets no session runs one-shot. |
| `RUNNER_CHAT_MAX_OPEN_SESSIONS` | none | `8` | Chat sessions this host keeps open at most. Each holds one CLI process and one `project-chat-<n>` checkout until it is idle for 15 minutes. |
| `RUNNER_MODEL_ACCEPTANCE_PROBE_TIMEOUT_SECONDS` | env only | `120` | Deadline for each coding or review model acceptance probe, in seconds. Positive integers are capped at `600`. A timeout stops the probe tree and records an inconclusive result that expires after ten minutes. |
| `RUNNER_MAX_PARALLELISM` | `--max-parallelism` | `2` | Bootstrap slot ceiling for both roles. Neither role uses it as the live control any more. Coding is bounded by the centrally managed Execution Hosts ceiling; since AGT-2820 Review adopts the review plane's own `RoleMaxParallelism` recommendation from the minutely capability advertisement and falls back to this value only until the first advertisement is answered. Managed hosts accept only values 1 through 6 through the sanctioned role-config command below. |
| `RUNNER_COMMAND_SILENCE_WATCHDOG_SECONDS` | none | `600` | Review output silence window in seconds. `0` selects the 600-second fallback. The window applies only when it is shorter than the effective command budget. See [Review command watchdogs](#review-command-watchdogs). |
| `RUNNER_POLL_SECONDS` | `--poll-seconds` | `5` | Delay after an empty claim poll. |
| `RUNNER_SERVER_REQUEST_TIMEOUT_SECONDS` | `--server-request-timeout-seconds` | `60` | Hard deadline for every Task Server HTTP request, including capability advertisement and worker-loss release. |
| `RUNNER_GIT_NETWORK_TIMEOUT_SECONDS` | none | `120` | Per-command deadline for runner-owned Git clone, fetch, remote ref lookup, and push. |
| `RUNNER_GIT_LOCAL_TIMEOUT_SECONDS` | none | `45` | Deadline for each local Git command, stale-lock check, and shared-repository gate wait. |
| `RUNNER_GIT_CLEANUP_TIMEOUT_SECONDS` | none | `60` | Independent budget for stopped-work salvage and probe cleanup, including their termination allowance. Deleting the folder after the result is verified has its own fixed budget of 5 minutes. |
| `RUNNER_GIT_TERMINATION_TIMEOUT_SECONDS` | none | `3` | Maximum wait to kill Git and drain its output, capped at one quarter of the cleanup budget. |
| `RUNNER_IDLE_WATCHDOG_MINUTES` | `--idle-watchdog-minutes` | `5` | A daemon with no active slots exits after this long without starting a claim poll. The fatal journal line is followed by a service-manager restart. |
| `RUNNER_PROVIDER_UNKNOWN_LIMIT_MINUTES` | env only | `60` | Coding and review provider-auth caches release a limit with no reset time after this many minutes since the latest limit observation. Positive integers only; invalid values use the default. Recovery advertises `ready` with `unverified` health and logs `provider-auth recovered provider=... after=...`. Known reset times take precedence. |
| `RUNNER_CLAIM_MAX_LOAD_PER_CORE` | `--claim-max-load-per-core` | `1.5` | Bootstrap load-per-core ceiling for new work. Coding uses the sustained gate below; Review checks it immediately before each single-slot claim. Since AGT-4781 the threshold is a central setting of the runner record: a value set in Studio (`studio-op host set <runner> --load-threshold <x>`) wins and applies without a restart; see [Claim load threshold](#claim-load-threshold). This variable applies only while the record has no central value. |
| `RUNNER_LOAD_GATE_SUSTAINED_SECONDS` | none | `120` | Continuous high-load duration before Coding claim admission closes. Review admission does not use this delay. |
| `RUNNER_DOCKER_DATA_ROOT` | none | `/var/lib/docker` | Filesystem the Review executor measures before a compose scenario step. Falls back to the review workspace when the path does not exist. See [Docker scenario image retention](#docker-scenario-image-retention). |
| `RUNNER_ZONE_POLICY_STATE` | none | unset | Applied zone network policy state (`/var/lib/agent-studio/zone-policy/applied.json` on a host that applies it) the daemon reports as its informational `zone-policy` capability (version, zone, last verification). Unset or a missing file reports nothing. See [Zone network policy on Docker hosts](zone-network-policy.md). |
| `RUNNER_COMPOSE_SCENARIO_MIN_FREE_PERCENT` | none | `10` | A compose scenario review step (`scripts/scenario.sh --target compose`, `scripts/compose-smoke-test.sh`) is refused as `ReviewInfra` / `ComposeScenarioDiskLow` when `RUNNER_DOCKER_DATA_ROOT` has less free space than this. `0` keeps the `review-compose-scenario-disk` log line and disables the refusal. |
| `RUNNER_PARENT_MACHINE` | `--parent-machine` | unset | Enclosing machines of this host as a slash-separated path, outermost first (`home-lab/linux-vm`). The Structure view nests the host under them without a manifest. See [structure-placement.md](./structure-placement.md#machine-kind-and-nesting-from-the-hosts). |
| `RUNNER_CONTAINER_NAME` | `--container-name` | unset | Name of the container the daemon runs in, for the Structure view. |
| `RUNNER_SALVAGE_DIR` | `--salvage-dir` | `~/salvage` | Host salvage store owned by the coding daemon's retention sweep. See [Salvage store retention](#salvage-store-retention). |
| `RUNNER_SALVAGE_RETENTION` | `--salvage-retention` | `apply` | `apply` deletes what the policy selects, `report` only logs `would-delete` lines, `off` only measures the store for the host report. Worktree retention and [shared repository maintenance](../temp-and-cache-hygiene.md#5-shared-project-repositories-one-pack-no-interrupted-transfers) run only in `apply`. |
| `RUNNER_SALVAGE_RETENTION_DAYS` | none | `14` | Days a salvage entry survives after its card became completed or archived. |
| `RUNNER_SALVAGE_MAX_PER_CARD` | none | `3` | Newest tarballs kept per card regardless of card state; for refs, applies only to eligible refs. |
| `RUNNER_SALVAGE_SWEEP_HOURS` | none | `6` | Hours between retention sweeps. The first sweep runs five minutes after the daemon starts. |

The SSH build/test worker on the gate host is configured through the dispatching
API's `RemoteGate__GateSlots=3` and `RemoteGate__ProcessorCount=6`. Its 24-core,
48 GB Docker VM then admits three suites with a six-processor dispatch
budget each. RT-6 project commands use `TEST_ENVELOPE_CORES` for their actual
processor count and worker quota, overriding the inherited processor hint.
Dispatch admission remains separate from `RUNNER_ROLE=gate` claim capacity. See the
[remote gate capacity procedure](../remote-hosts.md#remote-buildtest-gate-capacity)
before changing either value.

### Coding time limits

`RunnerOptions` accepts a positive integer for `RUNNER_RUN_TIMEOUT_SECONDS`.
An unset, invalid, zero, or negative value uses the built-in
`CodingEmergencyLimit` default of 86,400 seconds (24 hours).

Studio puts the effective limit and its source in the claim's `RunSpec`. An
applied operator limit for the card takes precedence, followed by the project
setting, the workspace setting, and the 24-hour platform default. For a normal
launch, the detached coding worker enforces `RunSpec.RunTimeoutSeconds` when
supplied and uses the host setting when the field is absent. The runner logs
the planned seconds and source in `coding-emergency-limit` before launch.

A mechanical session resume uses the lower of the supplied `RunSpec` limit and
300 seconds, or 300 seconds when the field is absent. The worker excludes CPU
wait recorded as full stall in its cgroup when that measurement is available.
If the worker falls back to a fresh session, it uses the normal launch limit.
For example, a 7,200-second card limit on a host configured for 3,600 seconds
gives a normal launch 7,200 seconds and a mechanical resume a 300-second budget.

### Review command watchdogs

`RunnerOptions` parses `RUNNER_COMMAND_SILENCE_WATCHDOG_SECONDS` as a positive
integer. An unset, invalid, zero, or negative value uses 600 seconds. The
detached review worker uses the parsed value saved in its worker spec. An older
spec without the field uses the same environment parser and fallback.

The silence detector tracks output on stdout and stderr. It runs only when
its window is strictly shorter than the effective command budget, which the
worker clamps to 1 through 7,200 seconds. A positive setting at or above that
budget leaves the silence detector inactive for the command. For example,
with a zero setting and a 7,200-second review command budget, the effective
silence window is 600 seconds. If the command stays silent and the detector
fires first, the worker stops it and reports `ReviewInfra` / `CommandStalled`
with `detector=silence`. `ReviewPlanResourcePolicy` adds
`--logger "console;verbosity=normal"` to review `dotnet test` commands so their
progress output resets the silence timer.

`RUNNER_REVIEW_NO_CPU_PROGRESS_SECONDS` controls a separate detector that
samples the process tree's CPU use on Linux. It accepts `0` to disable that
detector. With a positive value, the window is the greater of the configured
floor (900 seconds by default) and half the effective command budget, rounded
down to a whole second. When both detectors are active, the first to record a
stall claims the kill. A CPU-progress stall is reported as `ReviewInfra` /
`NoCpuProgress` with `detector=no-cpu-progress`.

### Sanctioned role configuration changes

Do not grant the Runner service account editor, shell, or general write access to
`/etc/agent-runner`. Install or update the root-owned bounded helper from an
operator-owned root session through the host provisioning path:

```bash
cd /path/to/agent-studio
sudo ./scripts/harden-agent-runner-host.sh --apply
```

The migration installs `/usr/local/sbin/agent-runner-deploy`, its root-owned
dependency-closure validator, configuration policy, and the exact sudoers
allowlist. It also preserves the existing no-argument immutable-release
promotion command. An Agent CLI runs with `NoNewPrivileges=true`; initial
installation or replacement of these root-owned assets therefore remains an
operator provisioning action.

The installed helper currently accepts one variable only:

| Role | Service control | Preferred role EnvironmentFile | Clean-install fallback | Accepted value |
|---|---|---|---|---|
| `coding` | Restart `agent-runner.service` | `/etc/agent-runner/runner-coding.env` | `/etc/agent-runner/runner.env` | `RUNNER_MAX_PARALLELISM=1..6` |
| `review` | Signal the MainPID and adopt the `agent-runner-review.service` replacement | `/etc/agent-runner/runner-review.env` | `/etc/agent-runner/review.env` | `RUNNER_MAX_PARALLELISM=1..6` |

The helper selects only an approved file that the target unit actually loads,
requires `root:agent` mode `0640`, replaces the value atomically, and replaces
only the mapped role process. Systemd applies `EnvironmentFile=` values after
`Environment=` values, so the selected role file's
`RUNNER_MAX_PARALLELISM` value overrides a default such as
`Environment=RUNNER_MAX_PARALLELISM=2` in the main unit. After restart, the
helper waits up to 120 seconds for the unit to be active with a nonzero MainPID
that differs from the pre-restart MainPID. It then allows up to five seconds for
an `ExecStart` re-exec or immediate replacement generation to settle. On each
attempt it reads `/proc/<MainPID>/environ` and rechecks that systemd still owns
the same active MainPID, which avoids selecting the old daemon or a detached
worker preserved by `KillMode=process`. The value in that stable process
environment is the effective unit value. A replacement, handoff timeout,
unreadable effective environment, or stable mismatch restores the previous file
and retries the old configuration. Every accepted change writes an
`authpriv.notice` journal record tagged `agent-runner-deploy` with the role,
variable, old value, new value, unit, PID, and result. The sudoers policy
independently enumerates both roles and every integer from 1 through 6. It does
not permit another variable, unit, path, or argument shape.
The only other grant, `AGENT_RELEASE_GATE_WINDOW`, lets the develop to main
promotion train lower and restore the runtime `CPUQuota` of the two runner
units while its gate runs; see the
[gate capacity window](../develop-main-promotion.md#gate-capacity-window).

Set Review to four slots and prove the effective process value without reading
any credential file:

```bash
sudo /usr/local/sbin/agent-runner-deploy \
  config review RUNNER_MAX_PARALLELISM 4

review_pid="$(systemctl show -p MainPID --value agent-runner-review.service)"
tr '\0' '\n' <"/proc/$review_pid/environ" |
  grep '^RUNNER_MAX_PARALLELISM=4$'

# Run this journal check from the operator session used for provisioning.
journalctl -t agent-runner-deploy --since '-5 minutes' --no-pager |
  grep 'action=config role=review .* new=4 .* result=applied'
```

Since AGT-2820 a Review value set this way is a bootstrap and a ceiling of last
resort, not the live control. The review plane publishes its own recommended
parallelism, the capability advertisement delivers it as `RoleMaxParallelism`
once a minute, and the daemon claims against that number. Each change is
visible in the journal as `review slot ceiling adopted=<n> previous=<n>
bootstrap=<RUNNER_MAX_PARALLELISM>`. A lowered ceiling stops new claims and
never cancels an active review. Pin the environment value only to hold a host
below the recommendation while an incident is open, and remove the pin
afterwards so the host follows the recommendation again.

The hard limit of 6 is a host-flood guard, not a capacity recommendation. Keep
Review admission load-aware, compare active slots with host telemetry, and
lower the value if load, memory, or I/O pressure persists. A Coding change sets
the local bootstrap/fallback ceiling; the Task Server remains authoritative for
its centrally versioned live capacity.

### Claim load threshold

The claim load threshold is a central setting of each runner record, like its
slots (AGT-4781). Set it from any terminal with
`studio-op host set <runner> --load-threshold <load per core>`; the write needs
`workspace.settings.write`, the permission of the slots. Do not edit
`RUNNER_CLAIM_MAX_LOAD_PER_CORE` in `/etc/agent-runner/runner-coding.env` or
restart the unit to change it. The running daemon adopts the central value on
its next claim poll (coding) or capability advertisement (every role, at most a
minute) and logs:

```text
claim-load-gate threshold=2.00 previous=9.00 source=central; applied without a restart
claim-load-gate closed loadPerCore=4.51 threshold=2.00 source=central sustainedSeconds=120 activeSlots=3
```

`RUNNER_CLAIM_MAX_LOAD_PER_CORE` stays the bootstrap value: the daemon starts
with it and uses it while the record has no central value, after
`studio-op host set <runner> --load-threshold default`, and against a server
that does not carry the field (the standalone Task Server). Every runner
reports the threshold it applies and its source (`central` or `bootstrap`) in
the `claimLoadGate` of its heartbeat; `studio-op hosts` shows it per runner.
The review role reports its immediate admission as the gate: closed while
load per core is at or above the threshold.

**Coding CPU envelope (AGT-4900).** Coding admission uses the smaller of the
envelope and observed host core counts. It reserves one core per review slot
declared in the coding daemon's environment and caps the coding ceiling at the
remaining cores. For example, 12 cores with 10 coding and 5 review slots
admit up to 7 coding slots, subject to the live role quota and pressure checks.
When the declared review share leaves no core for coding, the runner reports
`envelope-budget-exhausted`.

Coding resource refusals travel in the capability heartbeat as
`telemetry.claimHold`, with `code`, `reason`, `since` and `observedAt` in UTC.
The runner advertises changes on its next poll and refreshes the observation
on ordinary heartbeats. Recovery clears the hold. Older runners may omit the
field. A coding host that would admit, but holds its slots for a due
post-merge window, reports `post-merge-reservation` (AGT-5237); see the
[post-merge contract](../../system/contracts/post-merge-api.md#bounded-coding-execution). The sustained load gate still reports separately. Ordinary full slots
are reflected in occupied capacity. The coding daemon repeats the admission
closure line at most once every five minutes during a continuous closure.

**Memory next to load (AGT-4234).** Both roles also close claims on memory,
immediately and without a sustained interval: while `MemAvailable` is below
15 % of the host's memory (`memory-available`), or while
`/proc/pressure/memory` `some avg10` is at or above 10 % (`memory-pressure`).
The gate in the heartbeat is then `closed` with `reason` set to that typed
value and carries `memoryAvailableBytes`, `minimumMemoryAvailableBytes`,
`memoryPressureAvg10` and `maximumMemoryPressureAvg10`; a load closure carries
`reason=load`. The card's waiting line and the Operations capacity view name
memory instead of load. A memory fact the host cannot read (no `MemAvailable`,
a kernel without PSI) never closes claims; it is listed in `memoryFactsMissing`
and in the admission line of the journal:

```text
coding slot admission closed, memory-available: 7.5GiB available is below 9.3GiB (15% of the host's memory), sample age 0.012s, envelope 1.00 cores/slot, occupiedSlots=10
```

**Pressure from one worker (AGT-5623).** The kernel counts a worker it slows
down at its own `memory.high` as memory pressure of the whole host. When
`some avg10` reaches the 10 % limit, both roles therefore compare it with the
worker cgroups of every `*.service` unit beside their own. The gate stays open
when all of these hold:

- exactly one worker is throttled (its `high` counter grew in every sample of
  60 seconds and its `some avg60` is at or above 40 %);
- the pressure this worker leaves unexplained and the `some avg10` of every
  other worker are each below 10 %;
- `MemAvailable` is known and above the 15 % minimum.

The open gate then carries `reason=worker-throttled` and
`throttledWorker=<unit>/<cgroup>` next to the memory fields. In all other cases
the gate closes as described above, also on a host without cgroup v2 or PSI for
its workers. What the runner does about the throttled worker is in the memory
paragraph below [the derivation](#per-worker-resource-envelope).

- Check both load gates when free slots and claimable work coexist. Read the
  daemon's effective load-per-core threshold (the environment variable above
  is its bootstrap) and the Task Server capacity record's `targetLoadPercent`
  for balanced or conservative ramping. Check the server debug log for that
  hold. Keep both limits in place while a gate is saturating the host.

### Review parallelism and build-server isolation

Review slots used to be limited by a resource the workspace fence did not cover.
`RemoteReviewWorkspace` roots every writable path of an attempt under the attempt
directory (`HOME`, `DOTNET_CLI_HOME`, `XDG_CACHE_HOME`), gives it a short private
`TMPDIR` below `/tmp/rv-<digest>`, shares one host-stable `NUGET_PACKAGES`
folder in the dependency cache (AGT-3429), and the Task Server hands each attempt a private
`ResourceNamespace` and an eight-port window. The .NET build servers sit outside
that fence: on Linux, Roslyn's `VBCSCompiler` listens on `/tmp/<pipename>` derived
from the compiler directory and the user name, and reusable MSBuild worker nodes
listen on `/tmp/MSBuild<pid>`. One host, one service account and one SDK therefore
shared one compiler server and one node pool across every concurrent attempt, and
those servers kept the working directory of whichever attempt started them. After
that attempt's workspace was deleted, later attempts connected to the same socket
and blocked - a `dotnet test` tree at a fraction of a percent of CPU holding its
review slot until the command budget expired (AGT-2831, 2026-09-15).

Since AGT-2831 review commands fence host-shared build servers via
`runner/ReviewBuildServerIsolation.cs`. AGT-5217 gives every Linux test-envelope
command (review, gate and post-merge) its own Roslyn server. The envelope
overrides project and plan declarations:

| Variable | Value | Why |
|---|---|---|
| `MSBUILDDISABLENODEREUSE` | `1` | Worker nodes exit with the build instead of lingering on a host-global socket for a later attempt to adopt. |
| `DOTNET_CLI_USE_MSBUILD_SERVER` | `0` | No long-lived `dotnet` MSBuild server outlives the attempt. |
| `UseSharedCompilation` | `true` with an owned ID, otherwise `false` | Enables compilation reuse within the Linux command. |
| `SharedCompilationId` | Random per-command ID | Selects a unique Roslyn pipe. Envelope disposal reaps only the compiler with that pipe name and the current user, even without a delegated cgroup. |
| `MSBUILDDEBUGPATH` | attempt `tmp` | MSBuild debug and crash files stay attempt-local. |

A second guard covers anything that blocks on a host-shared handle anyway.
`RUNNER_REVIEW_NO_CPU_PROGRESS_SECONDS` (default 900) is a *floor*, not the
effective window: the runner samples the tree's cumulative CPU time from
`/proc` and kills the process tree when it fails to burn one percent of one
core within the window, but the effective window for a given verify command is
never smaller than half that command's own budget (AGT-2851). A healthy
integration suite run with `ParallelizeTestCollections=false` can sit near 0%
CPU for long stretches between test classes; a fixed 900 s floor killed reviews
on this host that would otherwise have finished in 20-25 minutes. The attempt
is reported as `ReviewInfra/NoCpuProgress`, which is retried as infrastructure
rather than graded as a product regression. The attempt's environment evidence
carries `buildServers=per-attempt` and `hangWatchdogFloorSeconds` (the
configured floor, not the effective per-command window), so a report proves
which fence it ran under.

**Never mislabeled.** The silence watchdog and the no-CPU-progress watchdog run
concurrently and a blocked tree can trip both; whichever one reaches its own
threshold first claims the kill, and the stall report names the detector that
actually fired (`detector=silence` or `detector=no-cpu-progress`) together with
its effective window and what was measured. Raising one operator knob past the
other's default therefore changes which detector fires, and the report reflects
that instead of always naming the same one.

**Safe parallelism.** With the fence in place, review parallelism is bounded by
host CPU, memory and I/O, not by a shared build server. Each attempt runs
`dotnet test` with `-maxcpucount:2`. This limits MSBuild nodes, not xUnit
collection threads. Budget the observed CPU demand and the peak resident
set of one test run per slot. Four slots on a 12-core host is the validated
configuration; the helper's hard ceiling of 6 remains a host-flood guard rather
than a recommendation.

**Raising it.** Change one step at a time and keep the previous value to hand.

1. Confirm the fence is live on the host before adding slots:

   ```bash
   scripts/review-build-server-isolation-probe.sh 4
   ```

   The `isolated` mode must report `PASS` with zero surviving worker nodes and
   zero compiler servers holding an attempt working directory.

2. Raise the role value by one through the sanctioned helper below, for example
   `config review RUNNER_MAX_PARALLELISM 3`.
3. Watch one full review cycle. Load per core must stay under the runner's
   claim load threshold (`studio-op hosts`), and the host card must not raise a sustained
   oversubscribed, memory-pressure, or VM-throttled finding.
4. Check that no attempt was reported as `ReviewInfra/NoCpuProgress`. One such
   report means a command still blocked on something shared; find the handle
   before adding another slot rather than raising the watchdog window.
5. Repeat from step 2 while all three signals stay clean.

Lower the value again if load, memory or I/O pressure persists. The watchdog is a
backstop, not a capacity control: a host that needs it regularly is oversubscribed
or still has a shared resource, and
[common-problems/review-parallelism-shared-build-server/](../common-problems/review-parallelism-shared-build-server/)
lists the checks that identify which.

### How the review ceiling is derived

`AdaptiveReviewParallelismAdvisor` (`backend/Features/Runner/AdaptiveReviewParallelismPolicy.cs`)
is the sole source of the review plane's `RoleMaxParallelism` recommendation
introduced by AGT-2820 (see [Review-plane parallelism](../../system/domains/review.md#review-plane-parallelism)
and the AGT-2645 results dossier). Its input is one combined backlog number,
exposed on `GET /api/runner/auto-review-queue`:

- `legacyQueueDepth` — cards still waiting in the local `AutoReviewPostProcessingQueue`.
- `pendingReviewAttempts` — current ReviewAttempts in attempt-authority state
  `Pending` (queued, unclaimed by any executor).
- `queueDepth` — the sum of the two above; this is what
  `AdaptiveReviewParallelismPolicy.Evaluate` and `AutoReviewQueueStagnationWatchdog`
  react to.

AGT-2848: before this, the advisor read `legacyQueueDepth` alone. That queue is
only ever populated by the local (non-remote) post-processing worker, so on a
fleet running canonical Remote Review it stayed at zero no matter how many
ReviewAttempts were queued in attempt-authority. The advisor never saw a
backlog, never raised, and the review plane ran at its configured baseline
regardless of host capacity or the actual queue — the symptom was a daemon
log line naming a lower ceiling than `RUNNER_MAX_PARALLELISM` while
attempt-authority held several pending attempts and host load had headroom.

Two follow-on effects of feeding the advisor the right number:

- **A raised baseline takes effect without a backend restart when the host has
  headroom.** The running recommendation used to be seeded once at startup;
  raising `AutoReviewQueueAdaptiveParallelism:BaselineParallelism` in
  configuration only reached it once an unrelated raise or lower crossed the
  new value in passing. The advisor now adopts a higher configured baseline on
  its next refresh whenever the combined queue is non-empty and a fresh review
  host snapshot shows no saturation, ahead of and unblocked by the raise
  cooldown. Without a fresh plane budget, or while the host is saturated, it
  holds and names the reason.
- **The recommendation never exceeds a host's own bootstrap.** The
  capability-advertisement endpoint (`PUT /api/v1/runners/{runnerId}/capabilities`)
  clamps the executor's own recommendation to its registered
  `RUNNER_MAX_PARALLELISM` (its `BootstrapMaxParallelism` at registration)
  before handing it back as `RoleMaxParallelism`. The bootstrap value is the
  operator's declared safe ceiling for that machine, so a recommendation can
  lower it (see
  [Review-plane parallelism](../../system/domains/review.md#review-plane-parallelism))
  but never raise it past what the host itself claims to support.

The raise/lower hysteresis also reads the review plane budget advertised by the
review daemon. A review worker requires at least **2 CPU cores** of role quota,
so the recommendation cannot exceed
`floor(effective role CPUQuota cores / 2)`. The daemon reads the role unit's
`cpu.max`, not the per-worker child cgroup, and reports the raw value, effective
plane cores, host cores, per-worker envelope, current ceiling, rolling duration
of the last 20 completed reviews, and `throttled_usec` delta divided by wall
time. The same advertisement carries the host snapshot (`Load1`, CPU cores,
used and total memory), and the advisor reads both from that one observation.

Every adaptive raise requires all of the following (AGT-3073):

- queue depth at or above `RaiseQueueDepthThreshold` (default 5). A stagnant
  queue below the threshold holds. A threshold far above any real queue (1000
  was live on 2026-11-29) switches every raise off; the advisor logs
  `auto-review-parallelism-threshold-above-default` once per value, and the
  capacity view flags it. Use `RaiseOnStagnation: false` to stop stagnation
  raises alone (AGT-4653);
- `RaiseOnStagnation` not set to `false` while the queue is stagnant. `false`
  holds a stagnant queue even at the threshold;
- a fresh review plane budget (at most 3 minutes old). Without one the advisor
  holds with `raise refused: no fresh review plane budget`;
- no host saturation: role throttled share below `HighThrottledShareThreshold`
  (10%), load per core below `MaxLoadPerCore` (1.0), available memory at or
  above `MinAvailableMemoryShare` (15%), and the rolling review duration at most
  `SlowdownThreshold` (25%) above the duration at the baseline;
- an elapsed `RaiseCooldownMinutes`. Start-up counts as the last change;
- room in the machine share (AGT-4653). Review executors whose host snapshots
  report one placement (`KernelId`, else `ParentMachineId`) share that
  machine's cores. When a gate executor reports from the same machine,
  `GateReserveCores` (default 4) stay free for merge checks. A raise holds with
  `raise refused: machine has ...` once the co-located recommendations would
  need more than the remaining cores at 2 cores per review. Without a reported
  placement an executor is its own machine.

Each review executor is evaluated from its own host snapshot and keeps its own
recommendation, cooldowns and duration reference (AGT-4653). A saturated host
holds or lowers only itself; before AGT-4653 one global number was read from
the host with the smallest review plane and applied to every executor. The
queue depth and stagnation flag stay shared. To raise review capacity on a
shared review VM, raise the bootstrap of one container by one
(`sudo agent-runner-deploy config review RUNNER_MAX_PARALLELISM <n+1>`), watch
the gate merge-check duration for 24 hours, then take the next container. The
advisor stops below the gate reserve whatever the bootstraps allow.

The duration reference is the rolling duration when the advisor first raised
above the baseline. It is kept through further raises and lowers and dropped
once the recommendation is back at the baseline. Above the baseline, any
saturation signal, including a duration regression alone, lowers one step per
`LowerCooldownMinutes` until the baseline is reached, even with a backlog. The
runner repeats the role-quota clamp before every claim, so a stale or mis-set
central ceiling cannot overbook the unit.

Execution Hosts shows the review role's quota, adopted ceiling, and throttled
share. Two consecutive samples at or above 10% raise the existing degraded-host
alarm with the remediation: raise the review role quota or lower the ceiling.

Provider selection and executable configuration:

When both CLIs are installed, keep both provider-specific binary variables even
though only one CLI is primary. Capability advertisement and card routing use
the provider-specific paths symmetrically. A missing or unauthenticated provider
is advertised as unavailable and only blocks cards pinned to that provider.

- Select the default with `RUNNER_CLI_TYPE=claude` or
  `RUNNER_CLI_TYPE=codex`.
- Set `RUNNER_CLAUDE_CLI_BIN` and `RUNNER_CODEX_CLI_BIN` when an executable is
  not on `PATH`. Do not add headless, JSON, permission, model, or resume flags;
  CodingAgentRunner renders them from the typed request.

### Per-worker resource envelope

#### Shared Studio host CPU priority

On a host that also runs the Studio API, web, and engine containers, run the
host hardening install with `--shared-studio-host`, or run
`sudo bash deploy/runner-host/apply-containment.sh` during the next host install.
The setting is opt-in; omit it on a host that runs only agents. The install
places Coding, Review, and the combined host-agent service in `agent-work.slice` with `CPUWeight=50` and
`IOWeight=50`. The Studio containers use `studio.slice` at weight 100 for both.
The weights are relative under contention; the existing role quotas and worker
envelopes still apply. To set site-specific weights, pass
`--agent-cpu-weight`, `--studio-cpu-weight`, `--agent-io-weight`, and
`--studio-io-weight` to either install command. The agent CPU weight must be
lower than the Studio CPU weight. For example:

```bash
sudo bash scripts/harden-agent-runner-host.sh --apply --shared-studio-host \
  --agent-cpu-weight 50 --studio-cpu-weight 100
```

The installer writes service `Slice=` drop-ins and both slice units. It does
not move running processes: drain Coding and Review, restart Coding, and replace
Review through `agent-runner-deploy restart-review`. Recreate the Studio
containers with `deploy/compose/monolith-networked/compose.runner-host.yaml`
and the engine with its Compose file after the slices are installed. Docker
must use its systemd cgroup driver. Detached workers, their CLIs, build tools,
Node processes, and browsers inherit the service cgroup and stay under
`agent-work.slice`, including across a daemon restart. Existing workers remain
in their previous cgroup until they exit, so drain before switching.

```bash
sudo bash deploy/runner-host/apply-containment.sh --check
systemctl show -p CPUWeight -p IOWeight studio.slice agent-work.slice
systemctl show -p Slice -p ControlGroup agent-runner.service agent-runner-review.service
systemd-cgls --unit agent-work.slice
```

The read-only `--check` probe reports weights and placement. Its tree should
show the runner units and their `worker-*` descendants. Run
`sudo bash deploy/runner-host/apply-containment.sh --remove` to disable the
shared-host setup at the next drained restart. It removes the installed units
and drop-ins; processes move only after the relevant services and containers
are restarted or recreated.

A role's `CPUQuota` bounds the whole plane; it cannot stop one run from eating
that plane. On 17.09.2026 three coding runs on this host, all asked to reproduce
a flaky test "under contention", started 24, 49 and 104 CPU busy loops and drove
the one-minute load average to 76, 35 and 41. The runs delivered; an unrelated
review suite flaked and a promotion gate crawled, and each time an operator had
to kill the loops by hand. Since AGT-2866 every detached worker, coding and
review alike, runs inside its own cgroup with its own ceiling.

**Mechanism: cgroup v2 delegation, not a transient scope.** The unit carries
`Delegate=cpu pids` and `DelegateSubgroup=daemon` (systemd 254 or newer), which
hands the daemon its own subtree below
`/sys/fs/cgroup/system.slice/<unit>.service` and parks the daemon itself in a
`daemon/` leaf. The daemon then creates one `worker-<id>/` per detached worker.
The leaf is systemd's job, not the daemon's: cgroup v2 forbids one cgroup from
both holding processes and distributing controllers, and a daemon that stepped
aside by hand would leave the unit cgroup distributing controllers while
`KillMode=process` keeps it alive, so systemd could not place the replacement
main process into it. Verified: that variant fails the restart with
`Failed to attach to cgroup ...: Device or resource busy` and
`status=219/CGROUP` for as long as one worker survives. The alternative,
`systemd-run --scope -p CPUQuota=... -p TasksMax=...`, was rejected for two
reasons: the service account would need a polkit grant for
`org.freedesktop.systemd1.manage-units` before it may create a scope at all, and
a scope is a unit of its own, so every worker would escape the role aggregate
above it and the review plane would silently lose the ceiling
[resource governance](../haertung-verteilte-ausfuehrung/target-architecture/resource-governance.md)
decided for it. The per-worker envelope nests *under* the role envelope instead
of replacing it.

**Derivation.** One number, read identically by both roles:

| Value | Derivation | 12 cores, 2 coding + 2 review |
|---|---|---:|
| cores per slot | `cores / (RUNNER_HOST_CODING_SLOTS + RUNNER_HOST_REVIEW_SLOTS)` | 3.00 |
| `cpu.max` | cores per slot x `RUNNER_WORKER_CPU_BURST`, at least 1 core, never more than the host | `600000 100000` (600%) |
| `cpu.weight` | 100 for every worker; the `daemon/` leaf gets 1000 | 100 |
| `pids.max` | cores per slot x 512, clamped to 1024..4096 (counts threads; a fork bomb fuse, not a throttle) | 1536 |
| `memory.max` | (`MemTotal` minus a reserve of 10 %, at least 4 GiB) / all declared slots, at least 8 GiB, never more than the host minus its reserve | 14.0 GiB on 62 GiB |
| `memory.high` | 90 % of `memory.max`: the kernel reclaims and throttles the worker before it kills | 12.6 GiB |
| `memory.max` of a throttled worker | 150 % of the limit in force, at most twice per worker, while `MemAvailable` minus the same host reserve covers the difference | 21.0 GiB, then 31.5 GiB |
| `memory.high` of a throttled worker | 90 % of the raised `memory.max` | 18.9 GiB, then 28.4 GiB |
| `memory.swap.max` | `0`: a worker that outgrows its memory is stopped inside its envelope instead of swapping the host | 0 |
| Full post-merge suite `memory.max` | 150% of the latest command peak on this host, at least 8 GiB. First measurement uses 16 GiB. Cap either at `MemAvailable` minus the same host reserve and round down to a page. | 18 GiB for a 12 GiB peak with 36 GiB available |
| Full post-merge suite `memory.high` | 90% of the test leaf maximum, rounded down to a page | 16.2 GiB |

The role aggregate and worker envelope solve different problems. On the
12-core reference host with 2 coding and 2 review slots, onboarding derives the
review role quota as `12 * 2 / (2 + 2) = 6` cores, or `CPUQuota=600%`. The
worker fair share remains 3 cores and its unchanged 2.0 burst envelope remains
`CPUQuota=600%` per worker. The review slot ceiling is therefore at most
`floor(6 / 2) = 3`. Coding retains `CPUWeight=100` versus Review's 30 and the
review derived default is capped below the whole host. An operator profile can
override the quota after measurement, but cannot change the 2-core admission
floor or the per-worker envelope sizing.

`RUNNER_HOST_CODING_SLOTS` and `RUNNER_HOST_REVIEW_SLOTS` are host facts, not
role facts: both roles read both numbers, so a coding worker and a review worker
on the same machine agree on what one slot is worth. Each role environment file
declares only the *other* role's count, because this role's own count is its
`RUNNER_MAX_PARALLELISM`; a sanctioned `config review RUNNER_MAX_PARALLELISM 3`
therefore moves that role's envelope with it instead of leaving a stale number
behind. Both default to `2`, and a single-role host sets the other role to `0`.
When you change one role's parallelism, update the peer role's declaration in
the same pass, otherwise the two planes disagree about the budget. The burst
factor is the
concession to "an idle host behaves as it did": at 2.0 a worker may take twice
its fair share while its siblings idle, which covers every build, test and lint
tree measured on this fleet and is still two orders of magnitude below the
incident. `cpu.weight` is uniform, so no worker of a role can starve a sibling
or the daemon that renews its lease; priority *between* the coding and review
planes stays where resource governance put it, on the role units.

**Interaction with `KillMode=process` and `PrivateTmp=false` (AGT-2750).** A
cgroup is a directory, not a mount, so nothing can be torn out from under a
worker the way a private `/tmp` was. `Delegate=` is systemd's promise not to
touch the subtree, the unit cgroup cannot be removed while a surviving worker
still lives in it, and the worker joins its own cgroup itself and then `exec`s,
so the pid the daemon persisted is still the worker's pid. A replacement daemon
reattaches exactly as before and reads the same `cpu.stat`. Worker cgroups of a
previous generation whose processes are gone are swept at daemon start; one that
still holds a worker is not empty and is never removed.

**Nothing outlives its worker (AGT-2868).** The first rollout of the envelope
delegated on neither role unit of this host. cgroup v2 refuses to enable
controllers while any process sits directly in the unit cgroup, and what sat
there were seven MSBuild worker nodes on the review unit, two more plus six
`qs-dev-stack` fixture servers and a stopped `git remote-https` on the coding
unit, between 1.7 and 20 days old. No worker owned them any more, and
`KillMode=process` carried them across every restart. The envelope logged
`applied=no` and every run continued uncapped, so the protection did not exist
on a host that had run anything before. Three changes close that, in the order
a leftover would have to get past them:

1. *Build workers disable MSBuild server reuse.* Every detached coding and
   review worker is launched with `MSBUILDDISABLENODEREUSE=1` and
   `DOTNET_CLI_USE_MSBUILD_SERVER=0`, which every build the agent starts
   inherits. This is the only place the runner can fence it: the agent writes
   its own `dotnet` command lines. Coding workers on Linux also receive a random attempt-owned
   `SharedCompilationId` (AGT-5219) and enable shared compilation, so the
   compiler remains in the worker's own cgroup. Before writing the result
   they reap that exact compiler by ID and user. They use a private temp directory and run
   `dotnet build-server shutdown --msbuild --razor` before writing their result.
   See [coding worker temp and compiler accounting](../temp-and-cache-hygiene.md#2a-coding-workers-private-temp-and-compiler-cpu-accounting-agt-4745).
   Review workers keep their existing shutdown and plan isolation (see
   *Review parallelism and build-server isolation*).
2. *Worker teardown kills the worker's cgroup.* A worker's process tree is its
   cgroup, so whatever is still in `worker-<attempt>/` when the run ends is a
   leftover by definition: test fixtures, dev servers, and watchers cannot
   survive the run. The `worker-envelope` line reports how many were killed.
3. *Daemon start empties the unit cgroup.* Before asking for delegation, the
   daemon lists `cgroup.procs` of its own unit cgroup, logs everything that is
   not itself with pid, age, command, and the worker generation it belonged to
   when that can be resolved, and moves it into a `strays/` leaf. A stray that
   belongs to a generation this daemon is not adopting and is older than
   `RUNNER_RUN_TIMEOUT_SECONDS` is also killed. Parked strays are judged again on
   every start, so one that was merely too young or not yet attributable does
   not retire in the leaf. Membership in the unit cgroup is the only signal;
   there is no name matching, so an operator shell or an unrelated build on the
   host is never a target.

**Memory (AGT-4234).** On 27.11.2026 two test hosts on a 12-core, 62 GB host
grew to 15 and 18 GB beside ten coding cards; the host swapped at a load of 311
and only an operator could stop it. Every worker now also carries the three
memory rows of the table above. When a process inside the worker exceeds
`memory.max`, the kernel kills that process, usually the largest test host,
inside the worker only; the agent keeps running. The worker watches its own
`memory.events` and writes one line into the run log:

```text
[runner] worker-memory-limit oomKills=1 memoryMax=8589934592 pid=41233 The worker memory limit of 8.0GiB stopped 'dotnet exec ... testhost.dll ...': the kernel killed it inside this worker. Run a narrower test selection, for example one test class with a filter, instead of the whole suite.
```

If the kernel killed the agent CLI itself, the run ends with the typed outcome
`OutOfMemory` and this sentence as its reason, and a lost worker hands the same
sentence to the next round, instead of an unexplained CLI crash. The memory
controller needs `Delegate=cpu pids memory` on the unit, which the shipped
units carry. Without it the daemon logs at start
`worker memory limit not enforced: ... has no cgroup v2 memory controller`, the
worker keeps its CPU and task ceiling, and the `worker-envelope` line says
`memoryLimit=not-enforced`.

**A worker throttled at `memory.high` (AGT-5623).** Between `memory.high` and
`memory.max` the kernel does not kill, it only slows every process of the
worker down. On 28.12.2026 a build stood there for 45 minutes while the host had
39 GB available. The daemon now reads `memory.events` and `memory.pressure` of
each running coding and review worker every 15 seconds. A worker is throttled
when the `high` counter grew in every sample of 60 seconds and `some avg60` is
at or above 40 %. Then:

1. *Raise.* The worker gets the raised limits of the table above. A second raise
   needs another throttled minute. There is no third. The count is kept in
   `memory-raises.json` in the worker directory, so a daemon restart does not
   reset it.
2. *Wait.* When the host has no memory to spare, both raises are used, or the
   raise failed, the daemon waits 5 minutes. Memory that becomes free in that
   time is used for a raise that is still allowed.
3. *Stop.* Then the daemon ends the largest command of the agent with
   everything below it and the compiler server it left behind. The agent CLI
   keeps running and sees a failed command (exit code 137). It does not see
   the reason, which is in the journal and in the run evidence.

The minute and the wait are kept in memory, so a daemon restart begins them
again. A worker without a memory limit, without cgroup v2 or without PSI is left
alone. The limits of the full post-merge suite and of the separate cgroup for
review tool commands do not change.

Each raise and each stop is one line in the journal, with the limits before and
after and the available memory:

```text
[runner] worker-memory-throttle action=raised attempt=<id> worker=worker-<id> memoryMaxBefore=8.0GiB memoryMaxAfter=12.0GiB memoryHighBefore=7.2GiB memoryHighAfter=10.8GiB memoryAvailable=36.3GiB pressureAvg60=80.0% raise=1/2 The kernel slowed this worker down at 7.2GiB for a minute and the host had memory to spare, so the limit was raised.
[runner] worker-memory-throttle action=stopped attempt=<id> worker=worker-<id> memoryMaxBefore=8.0GiB memoryMaxAfter=8.0GiB memoryHighBefore=7.2GiB memoryHighAfter=7.2GiB memoryAvailable=9.0GiB pressureAvg60=80.0% obstacle=host-memory pid=41233 processes=14 rss=6.1GiB The kernel slowed this worker down at 7.2GiB for more than 5 minutes and the host had no memory to spare, so the runner stopped its largest command 'dotnet exec ... csc.dll ...'. The agent keeps running. Run fewer builds side by side or a narrower test selection.
```

`obstacle` is `host-memory`, `raises-used` or `raise-refused`. The same line is
in the run log of a coding card, which the run view shows. For a review it is in
the section "Worker memory limit" of the review report and in the report
artifact `worker-memory.log`. `action=raise-failed` and `action=stop-failed`
report an attempt that changed nothing and are in the journal only.

**Reading the report.** Every finished run logs one line, in the journal and in
the run summary shipped with the delivery:

```
[runner] worker-envelope attempt=<id> applied=yes memoryLimit=enforced attachment=verified \
  accounting=measured method=cgroup cpuSeconds=2000.5 peakTasks=271 memoryMax=14.0GiB memoryPeak=6.2GiB \
  oomKills=0 memoryPeakBytes=6657199309 cores=12 slots=4 coresPerSlot=3.00 cpuQuota=600% cpuWeight=100 tasksMax=1536 \
  memoryMax=14.0GiB memoryHigh=12.6GiB memorySwapMax=0 killedLeftovers=0
```

`method=cgroup` reads CPU usage and peak bytes from the worker's kernel
counters before cleanup. Each review has a parent cgroup with separate leaves
for the worker and its commands. The parent's `cpu.stat` and `memory.peak`
include every leaf and capture the highest simultaneous memory use.
Reviews started with the older sibling layout retain their summed CPU time
and report an unknown memory peak.

On Linux without a worker cgroup, `method=process-tree` measures the worker
and its descendants at launch, every five seconds and at completion. The
runner reads user, system and waited child CPU ticks from `/proc/<pid>/stat`.
A descendant seen before reparenting stays in the sample while its PID and
start time match. Memory is the largest sampled sum of `Pss` from
`smaps_rollup`, with resident bytes as the fallback per process. Short
memory spikes can fall between samples. A shared, read-only cgroup mount
and ordinary same-user process access suffice. A daemon restart leaves the
detached sampler running. The journal and the coding log use `memoryPeak`
for display and `memoryPeakBytes` for the byte count of the reading.
Unobserved counters are unknown. Sampling changes neither `applied` nor
`memoryLimit`. A process-tree run reports `applied=no` and
`memoryLimit=not-enforced`.

`applied=no` means the runner could not verify the CPU and task ceilings.
`memoryLimit` states memory
enforcement the same way, and `memoryPeak` and `oomKills` are what the worker
reached and how often the kernel killed inside it. `cpuSeconds` is what the card
actually cost, so a run that needed 2,000 CPU seconds of real work is
distinguishable from one that spun. `killedLeftovers` above zero means the run
left processes behind in its own cgroup; they are gone, but a fixture that keeps
appearing there is a test defect worth a card.

```bash
# What is in force right now for a running worker.
systemctl show agent-runner.service -p Delegate -p DelegateSubgroup
cat /sys/fs/cgroup/system.slice/agent-runner.service/worker-*/cpu.max
cat /sys/fs/cgroup/system.slice/agent-runner.service/worker-*/pids.max
cat /sys/fs/cgroup/system.slice/agent-runner.service/worker-*/memory.max
grep oom_kill /sys/fs/cgroup/system.slice/agent-runner.service/worker-*/memory.events

# Processes no worker owns any more. Empty on a healthy host; the daemon parks
# whatever it finds in the unit cgroup here at start.
cat /sys/fs/cgroup/system.slice/agent-runner.service/cgroup.procs
cat /sys/fs/cgroup/system.slice/agent-runner.service/strays/cgroup.procs

# What the envelope refused, and what the startup sweep found.
journalctl -u agent-runner -g 'worker-envelope|worker cgroup attach failed|worker memory limit'

# Raised limits and stopped commands of throttled workers.
journalctl -u agent-runner -u agent-runner-review -g worker-memory-throttle
journalctl -u agent-runner -g 'unit cgroup stray|unit cgroup sweep'
```

**Troubleshooting.** `... not in a 'daemon' subgroup` means the unit is missing
`DelegateSubgroup=daemon` (or the host predates systemd 254);
`... cannot delegate ...` means it is missing `Delegate=cpu pids`. Both are
fixed by re-running `remote-runner-onboard.sh` for that role followed by
`systemctl daemon-reload`. `... cannot delegate ... (Device or resource busy)`
on a host that has run before was the AGT-2868 failure: processes no worker owns
any more were sitting in the unit cgroup. The startup sweep now moves them out
before the controller write, so this should not recur; if it does, the sweep
lines in the journal name every process it found and what it did with it. `... the cpu and pids controllers are not delegated
to this subtree` means the lines are present but systemd has not applied them
yet, which a restart of that role fixes. A card that legitimately
needs more than its envelope is a slot-count question, not a quota question:
lower the declared slot counts for that host rather than raising
`RUNNER_WORKER_CPU_BURST`. `RUNNER_WORKER_ENVELOPE=0` disables the envelope
entirely and is an incident escape hatch, not a configuration.

**Proving containment on a host.** The runaway case has a real-kernel
regression test. It needs a delegated cgroup subtree, so an unwrapped
`dotnet test` skips it with that reason. Run it inside a transient delegated
scope, or on an agent-host unit that already has `Delegate=cpu pids`:

```bash
systemd-run --user --scope -p Delegate=yes -- \
  dotnet test runner.Tests/AgentRunner.Tests.csproj \
  --filter FullyQualifiedName~WorkerCgroupTests
```

It starts forty detached loops inside an eight-task envelope and asserts that
`pids.peak` never leaves the envelope and that the shell reported the refused
forks.

**Admission reads the same budget.** The review daemon clamps its centrally
recommended ceiling to the number of slots the host's cores can still carry, and
refuses a claim when the declared slot counts leave less than one core per slot,
naming the two variables rather than blaming the current load. Load-aware
backpressure for an already running worker stays out of scope: the envelope is
the mechanism, and the silence and no-CPU-progress watchdogs are unchanged.

### Shared test command envelope (RT-6)

RT-D10 option B applies one test envelope to Remote Review, the build-test gate
and post-merge commands. The shared builder clears the inherited environment,
then supplies tool and OS variables, the project's declared `environment`, and
run-owned `HOME` and temp roots. Provider, Git and token credentials are
excluded even from declarations. Daemon variables are never inherited. A
forbidden daemon variable explicitly declared by the project, such as
`RUNNER_SERVER_URL`, remains visible so the base canary diagnoses the declaration.
Preparation-owned dependency caches and review resource namespaces still apply.

Set `TEST_ENVELOPE_CORES=3` in the service environments of the review executor,
the gate execution process and the coding daemon that schedules post-merge
checks. Three cores is the default; accepted values are integers from 1 through
64, and invalid values fall back to 3. Use the same value on every execution
host. The builder sets `DOTNET_PROCESSOR_COUNT` to this value, overriding any
inherited or project-declared processor count. Configure this through the
operator-owned provisioning path: `agent-runner-deploy config` currently accepts
only `RUNNER_MAX_PARALLELISM`, not `TEST_ENVELOPE_CORES`. Apply environment changes
when replacing the affected service process after its active work has drained.

On a delegated Linux host every command creates a fresh sibling
`worker-test-*` leaf under the service subtree. With the default token its
`cpu.max` is `300000 100000`. Changing the token changes the quota to
`<cores * 100000> 100000`. The role aggregate and detached coding worker burst
settings above still serve their existing purposes. Command teardown kills
remaining residents of the test leaf. Keep `Delegate=cpu pids` and
`DelegateSubgroup=daemon` on native host units. A dedicated coding container can use its inherited
limit as described under [Container checks](#container-checks). A coding
daemon without either boundary reports an unavailable envelope.

**Full post-merge suites (AGT-5385).** The coding host sizes each full
`worker-test-*` leaf at launch. Routine suites, project test commands and
unfiltered `dotnet test` commands use the table above. A command matches the
latest peak by project, execution host and command digest. The 16 GiB initial
budget leaves 14.4 GiB before reclaim, twice the 7.2 GiB high threshold that
stalled run `61722ec3`. With 62 GiB total and 36 GiB available the budget can
grow to 29.8 GiB after the 6.2 GiB reserve. A smaller host can give less than
8 GiB. With no usable page above the reserve the run ends inconclusively.
The work slice still bounds all leaves together. Coding, review and physical
gate reservations keep their existing limits. Focused repeats use the worker
budget on the coding daemon.

Each command samples its own `memory.events` high count and `memory.pressure`
full total before and after execution. The 15-second sampler and final read
emit one `memory throttled` line per leaf once both a high event and ten
seconds of full stalls accumulate. A nonzero exit or timeout with both signals
ends the run as `inconclusive` before retries or attribution. Check the
receipt's `reason` for the limits, peak and stall time. A passing command's
pressure cannot excuse a later failure. Missing counters stay null.

Review, gate and post-merge receipts carry the envelope fingerprint, including
the allowlist and declared-environment digests, cgroup kind and measured quota,
processor count, SDK, shard plan and start and peak load per core. Compare these
fields when investigating different outcomes at the same SHA. A failed
`TestEnvelopeCanaryTests` base check is environment evidence and makes the run
inconclusive, never red. The serial one-process reference repeat uses the same
CPU token and allowlist, recorded as `reference=1`.

The [pipeline envelope contract](../../system/domains/pipeline.md#shared-test-envelope-rt-6)
and [runner post-merge contract](../../system/domains/runner.md#automatic-post-merge-checks)
describe receipts, canary handling and confirmation repeats.

### Stale MSBuild nodes and preparation hangs

AGT-3005. Measured 29.09.2026, the central run host carried 89 `MSBuild.dll` and
`VBCSCompiler` reuse nodes, 101 hours old and idle, and every repository
preparation sat in `Determining projects to restore...` until
`prepare:timeout`. Killing the nodes made the same restore finish in four
seconds. Three measures now keep the host free of them:

- **Fence on every process.** The agent host sets `MSBUILDDISABLENODEREUSE=1`
  and `DOTNET_CLI_USE_MSBUILD_SERVER=0` in its own environment at startup, in
  every process it spawns (`ProcessRunner`, even with a cleared environment),
  and in the `.agent-studio/prepare` environment. The preparation applies the
  fence after the repository definition's `environment:` block, so a
  definition cannot re-enable node reuse. The merge gate uses the same pair
  (AGT-2820).
- **Stale-node sweep.** Both daemons run a sweep at startup and once per hour.
  A process is terminated when it is an MSBuild node or server
  (`MSBuild.dll /nodemode:`), the Roslyn compiler server (`VBCSCompiler`) or a
  `dotnet build-server` command. The sweep identifies the executable or .NET
  entry point. The process must belong to the runner user, be at least 30
  minutes old, have no ancestor among runs this daemon tracks, have no working
  directory inside an active workspace, and have no live build driver
  anywhere in its ancestry (only nodes whose chain up to init consists of
  init, the systemd manager and other build nodes qualify, so a compiler
  server under an MSBuild node under a running `dotnet test` is kept). If any parent in the chain is unavailable, the
  sweep keeps the node because it cannot rule out an active run ancestor.
  Each kill logs `build-node-reaped`; each pass logs
  `build-node-sweep dotnetProcesses=<n> staleNodes=<n> terminated=<n>`.
  The review daemon reads active worker PIDs from persisted review slots and
  verifies their process generation before each sweep. Descendant nodes stay
  protected even when their working directory cannot be read or lies outside
  the review workspace.
- **Host report.** `GET /api/v1/management/remote-hosts` carries
  `telemetry.dotnetProcesses`, `telemetry.staleBuildNodes` (last sweep),
  `telemetry.staleBuildNodesReaped` (total since daemon start) and
  `telemetry.buildNodeSweepAt`.

A preparation still running at half its budget logs
`project-prepare slow elapsedMs=... phase=<phase> lastLine="..."`. The phase
is read from the restore output: `determining-projects` with no later progress
points at MSBuild contention (check `staleBuildNodes`), `package-download`
points at the network or the package feed, `restored` means the restore is done
and a later script step is slow.

Manual check on a suspect host:

```bash
ps -u agent-runner -o pid,ppid,etime,args | grep -E 'MSBuild.dll|VBCSCompiler' | grep -v grep
```

### Temp and cache hygiene

The host's shared `/tmp` is neither a cache root nor a workspace root. Attempt
workspaces, the suite temp root of a `dotnet test` run, and the repository
preparation cache each have an owner, a bound, and one documented reset, and the
review executor empties its own per-command temp directory once the command's
process tree is gone. The breakdown of what used to accumulate there, the
journal lines to look for, and the reset commands are in
[temp and cache hygiene](../temp-and-cache-hygiene.md) (AGT-2858).

Keep `PrivateTmp=false` on the runner units. Detached workers outlive a daemon
restart and a namespace-scoped `/tmp` is unmounted underneath them on every
restart (AGT-2750); the hygiene above is what bounds the shared root instead.

### Docker scenario image retention

Every `scripts/scenario.sh --target compose` run builds four images named
`<project>-{task-server,studio-bff,orchestrator-engine,agent-host}:local`
(about 2.6 GB), and `scripts/compose-smoke-test.sh` builds its `-dev` images.
Before AGT-2993 nothing removed them: on 28.09.2026 the central run host carried
257 images (159 GB) and 143 GB of BuildKit cache, the disk reached 95-96 %
twice, and the operator pruned by hand.

Three layers now bound it:

1. **Per run.** Both scripts remove the images of their own Compose project
   when they exit, after success, after a failure, and on `SIGTERM`/`SIGINT`
   (`scripts/docker-scenario-images.sh`, keyed by the
   `com.docker.compose.project` label). Published images are never touched.
   `COMPOSE_SMOKE_KEEP_ON_FAIL=1` keeps the stack and its images for
   debugging. A `SIGKILL` cannot run the cleanup; the next layer covers it.
2. **Retention.** `scripts/docker-scenario-retention.sh` removes scenario and
   smoke images that no container (running or stopped) uses and whose
   creation and last tag are both older than 6 hours, then caps the BuildKit
   cache at 40 GB (`docker builder prune --max-used-space`, or
   `--keep-storage` on Docker clients before 28). Images are found by the
   `io.agent-studio.disposable-image` label that the scenario overlay and the
   smoke override write, whatever the project is called, plus the
   `agent-studio-scenario-` and `agent-studio-smoke-` name prefixes for older
   unlabelled images. `scripts/scenario.sh` runs it before every compose run
   (`SCENARIO_DOCKER_RETENTION=0` skips it). A retention failure is logged and
   the scenario continues.
3. **Admission.** The Review executor logs
   `review-compose-scenario-disk step=... freePercent=... decision=admit|refuse`
   before a compose scenario step and refuses the step below 10 % free on the
   Docker data root. A step counts only when it executes
   `scripts/scenario.sh --target compose` or `scripts/compose-smoke-test.sh`
   (directly, through `sh -lc`, or behind environment assignments); a mention
   in an `echo`, quoted data, or a comment is not gated. The refusal is a `ReviewInfra` outcome typed
   `ComposeScenarioDiskLow`, so the review is retried and no verdict is
   recorded against the change (`RUNNER_COMPOSE_SCENARIO_MIN_FREE_PERCENT`,
   `RUNNER_DOCKER_DATA_ROOT`).

Install the daily timer on each runner host that runs compose scenarios, from
the trusted operator checkout:

```bash
sudo install -m 0755 scripts/docker-scenario-retention.sh \
  /usr/local/libexec/agent-docker-scenario-retention
sudo install -m 0644 deploy/systemd/agent-docker-scenario-retention.service \
  deploy/systemd/agent-docker-scenario-retention.timer /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now agent-docker-scenario-retention.timer
# Optional overrides, read by the unit:
#   /etc/agent-runner/docker-retention.env
#   DOCKER_SCENARIO_RETENTION_MAX_AGE_HOURS=6
#   DOCKER_SCENARIO_BUILD_CACHE_KEEP_STORAGE=40GB
```

Check and run it by hand:

```bash
systemctl list-timers agent-docker-scenario-retention.timer
journalctl -u agent-docker-scenario-retention.service -n 50
scripts/docker-scenario-retention.sh --dry-run      # what it would remove
docker system df                                     # images and build cache
```

Scenario runs from before the label, under a custom
`COMPOSE_SCENARIO_PROJECT` such as `agt2739-verify`, are not matched by the
default prefixes. Clear them once with an explicit prefix; the age and in-use
filters still apply: `scripts/docker-scenario-retention.sh --dry-run --prefix agt`,
then the same without `--dry-run`.

**Disk alarm threshold.** Alert at 80 % used on the Docker data root
(`df -P /var/lib/docker`) and treat 90 % used (10 % free) as critical: from
there the Review executor refuses compose scenarios. At the alert, check that
the timer ran and that `docker system df` shows no reclaimable scenario
images, then look for other residue.

- Include unused BuildKit entries when pruning a build cache under disk
  pressure. For the age-based emergency cleanup, use
  `docker builder prune -af --filter until=48h`. Without `-a`, the prune can
  reclaim nothing even when the cache is large. Check the installation's
  scheduled retention before adding another job. Dispatch can hold claims
  at the configured disk threshold (example from November 2026: 85 %).
  Get the Owner's approval before removing salvage tarballs or rehearsal data.

### Scheduled coverage run

The operator enables `agent-coverage-run.timer` on an enrolled coding host
after deployment. The timer starts `agent-host coverage-run` at night. Studio
receives the merged counts. Quality Studio can also scan the same reports.
Review and integration gates keep their normal test commands. One run:

1. **Yields to the host.** It skips, and logs `status=skipped-busy`, when any
   coding (`*.slot.json`), review (`reviews/*.review-slot.json`) or gate
   (`gate-claim.json`) claim exists under `COVERAGE_RUN_STATE_DIRS`, or when
   the 1-minute load divided by the host's online CPUs is above
   `COVERAGE_RUN_MAX_LOAD_PER_CORE` (default 0.5). A state directory the run
   cannot read counts as busy. The timer fires at 01:15, 03:15 and 05:15, so
   a skipped night still gets two more chances.
2. **Measures each tip once.** It fetches `COVERAGE_RUN_BRANCH` (default
   `develop`) and skips with `status=skipped-unchanged` when the history
   already holds a completed run for that commit. `--force` measures again.
3. **Runs outside the review queue at low priority.** In the dedicated
   checkout `COVERAGE_RUN_CHECKOUT` it detaches HEAD at the fetched commit,
   deletes `coverage/`, then runs the `prepare` and `build` commands and every
   `release`-category suite from `.agent-studio/project.yml`, one at a time,
   each as `nice -n 19 sh -c '<command>'`; the unit adds `Nice=19` and
   `IOSchedulingClass=idle`. A suite gets twice its `expectedDurationSeconds`
   (at least 10 minutes), prepare and build 45 minutes each. A red suite still
   writes coverage, which is ingested; the unit then ends failed so the red
   tip is visible. A red prepare or build ends the run as `setup-failed`. It
   refuses a checkout with tracked changes.
4. **Sends the run to Studio.** The host reads the deploy base and uploads
   per-file counts for the measured commit with its enrolled credential.
   It merges Cobertura under `coverage/dotnet/` and `coverage/frontend/lcov.info`.
   A failed suite or missing or unreadable report produces `status=incomplete`
   with the suite IDs. Studio keeps the usable counts. A rejected upload or a
   failed base lookup produces `upload-failed`. Both states exit 1 and allow
   another attempt on the same commit.
5. **Optionally asks Quality Studio to scan.** With `QUALITY_STUDIO_BASE_URL`
   and a repository mapping, the host calls
   `POST <QUALITY_STUDIO_BASE_URL>/api/repos/<mapped repository id>/sensors/coverage/scan`.
   Set `QUALITY_STUDIO_SETTINGS_PATH` to Studio's project settings and
   `QUALITY_STUDIO_PROJECT_NAME` to its display name. The host reads
   `qualityStudio.repositoryId`. `QUALITY_STUDIO_REPO_ID` is the legacy fallback.
   A failed scan leaves the Studio upload available and the commit retryable.
6. **Records the run.** The journal gets one summary line, and the same
   record is appended to `COVERAGE_RUN_HISTORY` (JSON lines) and written to
   `coverage/coverage-run.json` in the checkout:

   ```text
   coverage-run status=complete commit=<sha> branch=develop duration=5412s suites=4 failedSuites=0 reports=4 scan=ingested
   ```

Use a dedicated full checkout owned by the coding service user. The timer can
initialize an empty directory from `COVERAGE_RUN_REPOSITORY_URL`. Set the
project ID or display name in `COVERAGE_RUN_PROJECT` and use the matching
repository and integration branch. Set `RUNNER_SERVER_URL` to the Studio
origin serving the runner code-quality routes. Copy the enrolled coding
service's `RUNNER_ID`, absolute `RUNNER_STATE_DIR`, and protected
`RUNNER_AUTH_TOKEN_FILE` or `RUNNER_HOST_CERTIFICATE_FILE` path into the
timer environment. The identity needs claim and completion scopes and a
binding for this project. The run uses the host's Git credentials for fetch.
`COVERAGE_RUN_STATE_DIRS` separately controls which slots make the host busy.
The unit reads only the coverage environment file and clears the credential
variables before running prepare, build and test commands.

For optional Quality Studio scans, register the same dedicated checkout
and enable its [coverage sensor](../../system/domains/pipeline.md#quality-studio-analysis-steps).
Leave `QUALITY_STUDIO_BASE_URL` unset for Studio alone. To set up the optional
sensor, use a shell with access to the dedicated checkout and the sensor API:

```bash
coverage_registration_script="$PWD/scripts/register-quality-studio-coverage.mjs"
(cd /var/lib/agent-runner/coverage/agent-studio &&
  node "$coverage_registration_script" http://localhost:5127 agent-studio-coverage)
```

Install from the operator checkout after deployment:

```bash
sudo install -m 0640 -o root -g agent-runner deploy/systemd/agent-coverage-run.env.example \
  /etc/agent-runner/coverage-run.env      # then edit the values
sudo install -m 0644 deploy/systemd/agent-coverage-run.service \
  deploy/systemd/agent-coverage-run.timer /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now agent-coverage-run.timer
```

Check the timer and the journal after the first scheduled attempt:

```bash
systemctl list-timers agent-coverage-run.timer
journalctl -u agent-coverage-run.service -n 50 | grep 'coverage-run '
tail -n 5 /var/lib/agent-runner/coverage-runs.jsonl
sudo -u agent-runner /opt/agent-host/current/agent-host coverage-run --dry-run \
  --checkout /var/lib/agent-runner/coverage/agent-studio     # commands only
```

A run with `status=complete` and `scan=not-configured` has reached Studio alone.
The [coverage read operation](../../system/contracts/filesystem.md#code-quality-reads)
reports the measured commit and time, any incomplete suites and the current
code-quality measurement's commit and time.

### Post-merge develop checks

Coding roles ask Studio for eligible projects using the `fast` or `balanced`
testing strategy. Studio applies the Runner credential's project binding and
the Task Server host project policy when present. The project registry supplies
the repository URL and integration branch. Model review aspects still run
before integration in every strategy. See the
[testing strategy overview](../../system/domains/pipeline.md#testing-strategy-agt-3965).

To trial a second machine with coding work only, set
`RUNNER_POST_MERGE_ENABLED=false` in that machine's coding role environment
file. For the supervised host agent, use the environment file configured for
its coding role. The systemd coding role normally reads
`/etc/agent-runner/runner-coding.env` or `/etc/agent-runner/runner.env`, as listed
in the role table above. Apply the setting with the role's normal drain and
restart procedure. Settings → Environment shows **After-merge work** on the
coding role, with **Excluded** after the new role advertises. The default is
**Enabled**. During rollout, deploy Studio first and upgrade the participating
runners to the claim protocol. Older coding daemons cannot claim windows.

To set one machine aside for the check, add both options to its coding role
environment file and apply them with the same drain and restart procedure:

```bash
RUNNER_POST_MERGE_DEDICATED=true
RUNNER_POST_MERGE_MAX_LOAD_PER_CORE=1.5
```

This host then starts a check up to a load of 1.5 per core. With a delegated
worker subtree it keeps taking coding cards while the window waits. Other hosts
and gates leave a project's window to it for five minutes after its last
dedicated request or until it yields the window. Deploy Studio first: an older Studio
ignores both options. The [API contract](../../system/contracts/post-merge-api.md#dedicated-host-and-load-limit)
describes the exact rules.

#### Container checks

Run one coding daemon per dedicated Linux container. Give the container a
finite hard memory limit through its runtime, private process and cgroup
namespaces, and a read-only cgroup v2 mount at `/sys/fs/cgroup`. Keep the
ordinary role permissions. The runner reads its own `0::` path from
`/proc/self/cgroup`. Its leaf must expose `cgroup.procs` and a numeric
`memory.max` in bytes. Use the same user for the daemon and the commands so
the runner can identify and signal surviving children through `/proc`.
The daemon checks that its own PID appears in the process list and that all
listed PIDs are visible in the container. A missing or unreadable list, a PID
outside the namespace or a writable mount prevents the check from starting.
Keep the container exclusive during a check. The runner compares the process
list before and after each command and stops detached descendants even when
they clear their environment.

Set `RUNNER_ROLE=coding`, `RUNNER_POST_MERGE_ENABLED=true` and
`RUNNER_POST_MERGE_DEDICATED=true` in the role environment. Keep the existing
load-per-core setting for this machine. Size the container for the largest
`stages[].memory` in the project's `.agent-studio/project.yml` and leave
headroom for the daemon, tools and file cache. The runner uses 16 GiB for a
plan with no memory declarations. A role with a delegated worker subtree
continues to use `worker`. A shared role or an unlimited container without
delegation stays unavailable.

After the runner rollout, drain and restart the coding role with these
settings. Check **Capacity and leases** for **container envelope**. A sizing
refusal includes both byte counts. Raise the runtime limit to cover the plan
and let the runner check it again. Keep other roles and unrelated processes
in their own containers because their memory and events would be counted too.

When a due window needs this container, the daemon pauses new coding claims
and lets running cards finish. For example, with two cards running it reports
`container is busy: 2 coding cards running, the check needs an empty container`.
Once the container is idle and the other admission checks pass, the daemon
starts the check and keeps coding claims closed through completion.

If a card is still running after 50 minutes, the daemon takes coding work
again. Its next claim gives up priority for this project so another host can
take the window immediately after the placement grant is released. The daemon
keeps polling and can start the check if the container empties. After 50 minutes
of yielding it can reserve again. The [reservation limits](../../system/contracts/post-merge-api.md#dedicated-host-and-load-limit)
also cover a wait for load alone.

Check the terminal receipt for `envelope.cgroupKind: container` and
`commandMemory`. On this mount the runner inherits the kernel limit, reads
memory and pressure counters, and checks `cgroup.procs` for surviving command
children. The [command memory evidence](../../system/contracts/post-merge-api.md#command-memory-evidence)
distinguishes command deltas, the sampled run peak and the container lifetime
peak. An OOM kill identifies a memory failure. A failed canary makes a red
measurement inconclusive.

A coding host probes the configured integration branch with its service
account's Git credentials. Failed access produces one log line per outage for
that repository and branch. The host backs off the probe and can resume
automatically after access is restored. Studio grants only one eligible coding
host custody of a project's window at a time, subject to open host admission.
When a post-merge gate is connected, a busy coding host can receive a
placement-only grant to observe the window and queue it on the gate. Local
execution requires a grant issued with free coding capacity. During a local
suite the runner keeps polling other eligible projects with separate
placement-only grants. It records their windows and can queue due work on a
connected gate. A role drain ends new claims and lets the owner finish and
release its current grant. Another eligible host can then claim the project.
After a process loss, the grant expires and the existing exact-tip receipt
recovery rules apply. See the
[after-merge API contract](../../system/contracts/post-merge-api.md).

The host uses its existing Runner service credential, registered client
identity and TLS settings. When `RUNNER_SERVER_URL` addresses Task Server
directly, set `RUNNER_POST_MERGE_STATE_URL` to Studio. Dedicated checkouts live
below `RUNNER_STATE_DIR/post-merge/<project-id>`. A grant holder can continue
observing a moving branch through a separate Git ref while its suite tests a
pinned tip. The host discovers local sibling state roots and reuses
`COVERAGE_RUN_STATE_DIRS` when configured.

A connected gate executor advertising `gate:post-merge` takes due windows
and nightly runs through the existing gate claims. The coding grant holder is
the fallback when there is no connected gate executor. Window sizing comes
from the project's look-ahead minutes and maximum batch size. Project
**Operations** lists the recorded host on each run, including the active run.
Older receipts can show **Unknown** for host.
`/api/develop-states` includes `pendingWindow` with the fetched tip, opening
and observation timestamps,
window minutes, admission reason, and `starved`. Operations shows an alert when
admission kept a changed branch waiting longer than its window. An admitted
window clears its pending observation. These facts do not change a test verdict
or create a repair card.

The host polls each minute. Routine nightly checks normally follow windows
between 02:15 and 06:15 UTC. From 02:15 UTC a green or red nightly result
whose run started more than 24 hours ago gives that project the next free
turn, also after 06:15. Admission still requires available slots, memory and
load within the host limit. While the overdue nightly runs, a due local
window waits. After two starts without a result the next overdue attempt
waits until the next UTC date. The host reads stored receipts after restart.
See [nightly admission and testing status](../../system/contracts/post-merge-api.md#nightly-admission-and-testing-status).
Nightly checks run even if an affected window already made the tip green.
Release suite policy is separate. Test runs remain sequential on the host.
Observation has a two-minute deadline per project; execution retains the legacy
three-hour window and twelve-hour nightly service limits.
The server's existing exact-tip run fencing prevents competing executors from
running the same project concurrently.
Commands use the [shared test envelope](#shared-test-command-envelope-rt-6),
including the coding daemon's `TEST_ENVELOPE_CORES` setting. A delegated host
uses a separate `worker` leaf for each command. A host without delegation
can run the check in a [dedicated container](#container-checks). If neither
envelope is available at startup, the daemon advertises `unavailable` with
the reason in **Capacity and leases** and skips polling.

#### Retiring hand-installed timers

The stock `agent-post-merge-*` timers call the standalone `agent-host
post-merge-run` command. That command sends a Runner bearer from
`POST_MERGE_TOKEN_FILE`. Studio rejects its writes because the command lacks
both a window grant and the client identity required for trusted local manual
writes. Where a standalone command is in use with authorized state writes, set
the coding service's absolute `RUNNER_STATE_DIR` in the timer environment. Git
fetch then uses that coding role's current App token. Use the enabled coding role to schedule after-merge work. It can place
the work on a connected gate executor.

After deploying the updated coding Runner, verify a host-owned window receipt
and its checkout path in the Runner log. Then disable the legacy timers, wait
for any already-running services to finish, and remove only their project files:

```bash
instance=agent-studio # the installed project's instance name
sudo systemctl disable --now "agent-post-merge-window@$instance.timer" \
  "agent-post-merge-nightly@$instance.timer"
systemctl is-active "agent-post-merge-window@$instance.service" \
  "agent-post-merge-nightly@$instance.service"
# Once both services are inactive:
sudo rm "/etc/agent-runner/post-merge-$instance.env"
sudo systemctl daemon-reload
```

Keep the Runner credential: automatic scheduling reuses it. A legacy checkout
may be removed after confirming it is dedicated to these retired services and
no process uses it. Do not remove shared unit templates while other projects
still use them. Neither migration nor this feature updates a live installation
by itself.

For user-installed copies, disable the timers with `systemctl --user` as the
account that installed them. The
[after-merge API contract](../../system/contracts/post-merge-api.md#window-updates-and-run-history)
describes the authorization conditions for trusted local manual writes.

Every project on testing strategy `fast` (the default since AGT-3965) or
`balanced` needs T3 runs: those strategies integrate before the tests run, and
T3 is develop's only check. `GET /api/runner/post-merge/projects` lists the
eligible projects in the coding daemon's scope. A project whose develop
moved without a receipt for six hours shows "Post-merge runs missing" on its
settings page and Operations view and a `post-merge.missing` item in Needs
you until a receipt arrives. A project that cannot get T3 runs yet chooses
`strict` on its settings page. The window run reads `windowSuites` from the
state route: `affected` for fast, `routine` (every routine suite) for balanced.
Both run the project's `base` suites first (AGT-3966); a docs-only window runs
the base suite alone.

### Salvage store retention

The coding daemon owns the host salvage store and sweeps it on its own timer
(AGT-2999). There is no host cron for it. The store has two parts:

- **Tarballs** in `RUNNER_SALVAGE_DIR` (default `~/salvage`), named
  `[<project>-]<card>[-<suffix>]-<HHMM>.tgz` or
  `<card>-<yyyyMMdd>-<HHmmss>.tgz`. They were written by the retired host
  snapshot script `~/salvage/snap.sh`. Do not reinstall that script: durable
  salvage is the Git ref below. For manual salvage, write to a temporary name
  outside the tarball pattern in this directory, close the file, then rename it
  to its final name. Publish a replacement the same way. A published tarball
  is immutable. Other files and directories in the store
  (`snap.sh`, `snap.log`, `*.bundle`, `runner-state-quarantine/`) are measured
  but never deleted.
- **Salvage refs** `agent-studio/salvage/<runner-id>/<card>/<attempt>/fence-<n>/<sha>`
  on each project origin. The sweep lists only this runner's namespace, so
  another runner's refs are never touched.

On Linux, the runner keeps tarballs whose file system reports no creation time,
restores any it has already claimed, and reports the count and reason once per
sweep in the journal and `lastSweep.error`.

Policy, decided per entry by `SalvageRetentionPolicy`:

| Entry | Kept | Deleted |
|---|---|---|
| Any entry of a card with an active run on this host | Always | Never |
| Name without a recognizable card key | Always | Never |
| Tarball | Always for 24 hours after the last write. Within the per-card limit, also while the card is open, missing, or its state is unknown, and for `RUNNER_SALVAGE_RETENTION_DAYS` after completion or archival | Only if the last write was at least 24 hours before inventory began and either the card's retention window elapsed or the tarball falls outside the newest `RUNNER_SALVAGE_MAX_PER_CARD` tarballs |
| Salvage ref | While the card is not completed or archived, or its commit is not contained in the integration branch, or containment is unknown | When the card is completed or archived **and** the commit is on the integration branch, after the window or beyond the newest `RUNNER_SALVAGE_MAX_PER_CARD` integrated refs of the card. Refs not on the integration branch do not consume these slots. |

Card state comes from the Task Server (`GET /api/v1/projects/{project}/tasks/{card}`
with the runner's `tasks:read` scope). The project is taken from the tarball
prefix or the clone directory, else from the project whose task key prefix
matches. The completion time is the later of the card's last update and its
archive time, so a late edit only extends retention. A Task Server that cannot
answer leaves the card state unknown; only the per-card limit applies then. The
integration branch is the branch the project's stable checkout
(`$RUNNER_WORKDIR/<project>/repo`) was last prepared on. The sweep fetches that
clone under the same repository gate as task preparation. A ref is deleted
with a lease-guarded push (`--force-with-lease=<ref>:<sha>`), so a ref that
moved since it was read is rejected rather than deleted. The Git credential on
the host therefore needs delete permission on
`refs/heads/agent-studio/salvage/<runner-id>/**`; without it, deletion fails
visibly and the ref is kept.

The active-run set (accepted permits, running workers, and persisted attempts
awaiting finalization) is read before the decision and at each deletion
boundary. Claim admission and deletion share a gate: a claim cannot become
active during a tarball deletion or a salvage-ref push. A run that starts
between deletions protects its card from the remaining deletions.

Each sweep writes one journal line per deletion and one summary:

```text
salvage-retention deleted kind=tarball entry=PROJ-002-AGT-2177-1430.tgz card=AGT-2177 bytes=40033694 reason=retention-elapsed
salvage-retention deleted kind=ref ref=agent-studio/salvage/example-runner/AGT-2869/attempt-1/fence-2/8c3c943... card=AGT-2869 sha=8c3c943... integration=main reason=over-per-card-limit
salvage-retention sweep mode=apply status=completed tarballs=2050 tarballsEligible=... tarballsDeleted=... bytesDeleted=... refs=... refsDeleted=... protectedByActiveRun=... failures=0 kept=[active-run:..,card-open:..,within-retention:..]
```

```bash
journalctl -u agent-runner --since '-1 day' | grep salvage-retention
```

The host report shows the store without a shell on the host.
`GET /api/v1/management/remote-hosts` carries `telemetry.salvageStore` for each
coding host: `path`, `sizeBytes`, `entryCount`, `tarballCount`,
`unrecognizedCount`, `oldestEntry`, `oldestEntryAt`, the effective `mode`,
`retentionDays`, `maxPerCard`, and `lastSweep` (start and end, status, eligible
and deleted tarball and ref counts, deleted bytes, `protectedByActiveRun`,
`failures`). The store is measured every 15 minutes. The last sweep is persisted
in `$RUNNER_STATE_DIR/salvage-retention.json`, so it survives a daemon restart.

```bash
curl -sS https://tasks.example.com/api/v1/management/remote-hosts \
  | jq '.[] | {hostId, salvage: .telemetry.salvageStore}'
```

Rollout on a host with a large backlog: set `RUNNER_SALVAGE_RETENTION=report`,
restart the coding daemon, and review the `would-delete` lines and
`lastSweep.tarballBytesEligible` after the first sweep. Then remove the setting
to return to `apply`. Moving old tarballs into Git refs is out of scope; copy a
tarball out of the store before a sweep if it must be kept.

### Baseline verify result cache

After a candidate verify command fails, the executor runs the same command once
more on the merge-base to tell new failures apart from failures the integration
branch already had. Both runs cost the same wall clock, and several attempts on
one integration branch resolve the same baseline SHA within the hour, so each
baseline result is stored once per host and reused (AGT-2843).

**Where it lives.** `$RUNNER_REVIEW_WORKDIR/.baseline-cache`, beside the
disposable attempt directories and outside every attempt fence:

```text
$RUNNER_REVIEW_WORKDIR/.baseline-cache/<repository-hash>/<baseline-sha>/<command-hash>.<toolchain>.json
```

One JSON file per repository, baseline SHA, verify command line and toolchain
fingerprint. It holds the parsed failure list and the complete stdout and stderr
of that baseline run, so a reused result is reported with the same artefacts a
fresh one would have produced. Files are written atomically under a per-entry
`.lock`, so concurrent attempts on the same baseline never write a torn entry.

**What it never does.** A cache hit only replaces the baseline run. The
candidate command always executes in the attempt's own workspace, and the flake
retry still re-runs it, so a hit cannot turn a real regression into a pass.
It also never stores or reuses a test baseline that exited non-zero without a
parsed failure name. Such a run never executed its suite, and the attempt ends
as `ReviewInfra/BaselineUnavailable` (AGT-3089). Entries written before parser
version 4, including the `ExitCode 1 / Failures []` records of older workers,
are ignored by an upgraded worker.

**When entries go away.** Automatically, before the first lookup of an attempt:
any entry older than 24 hours, and every baseline SHA the freshly fetched
integration ref no longer contains (a rebased or force-pushed line). The hourly
workspace sweep does not touch the cache.

**How to see whether a grade used it.** The review grade carries
`baselineReused: true` in its frontmatter, a `Baseline` column in the command
evidence table, and the sentence `baseline result reused from attempt <id>
(<age>)` in the build-tests verdict summary. The same sentence is on the card's
review projection. The journal lines are
`review baseline cache hit|fill|prune ...`.

**How to clear it.** Stop the review unit, delete the tree, restart. Clearing it
is always safe: the next attempt re-runs the baseline and refills the entry.

```bash
sudo systemctl stop agent-runner-review
sudo -u agent-review rm -rf "$RUNNER_REVIEW_WORKDIR/.baseline-cache"
sudo systemctl start agent-runner-review
```

To drop one repository or one baseline only, delete the matching
`<repository-hash>` or `<baseline-sha>` subdirectory instead of the whole tree.

### Verification receipts

A review reuses the green build, test and lint results of an earlier review of
the same Git tree when the command, check plan, toolchain and host class are
identical (AGT-4753). The receipts live on the Task Server, below
`.metadata/review-verify-receipts/` in its workspace, so they survive host
restarts and serve every review host. The host keeps no copy. The daemon
journal shows the exchange for each attempt:

- `review verify receipts attempt=<id> keys=<n> hits=<n> steps=<ids>`: lookup
  before the worker starts.
- `review verify receipts published attempt=<id> results=<n> stored=<n> conflicts=<n>`:
  publish before the report.
- `review verify receipt lookup skipped` or `publish skipped`: the call failed.
  That attempt runs every command, or its results are not offered to later
  reviews. The review itself is unaffected.

The grade shows each reused command in `verifyReuse` and
`verifyReuseSources` (source attempt, host and original duration), the
saving in `verifyReuseSavedSeconds`, and red runs that contradict a receipt in
`verifyReceiptConflicts`. Receipts expire after
`ReviewVerifyReceipts:MaximumAgeDays` on the Task Server (default 14). The
`.verify-cache` directory of older releases is no longer read and is removed
by the hourly retention sweep once it is older than 72 hours.

### Multi-repository clone layout and eligibility

The claim response contains the durable project id, repository URL, and default
branch. The daemon uses the project id as the cache key, so two projects never
share git metadata even when their task keys happen to look alike:

```text
$RUNNER_WORKDIR/
  PROJ-001/repo
  PROJ-001/worktrees/AGT-2141
  PROJ-007/repo
  PROJ-007/worktrees/QS-104
```

The Task Server resolves the repository URL only from the project's registry URL
entry whose id or label is `repo` (label `repository` is also accepted). The
registered local `RepositoryPath` may supply default-branch metadata, but its
origin is never used as a remote fallback. An assigned project without that
registry URL is reported as not remote-capable and skipped before a lease is
created. The server logs `remote-runner-project-not-remote-capable`; the card
remains Ready and no project clone is created.

On every project-clone contact, including the first clone, the daemon replaces
the complete `remote.origin.url` and `remote.origin.pushurl` value sets with the
project registry URL. This repairs stale existing clones and prevents the
startup probe or one-shot fallback from redirecting project pushes. The runner
emits `git-remote-configured` with `source=project-registry`, the project id,
and both effective URLs.

`RUNNER_GIT_REMOTE` and `RUNNER_GIT_PUSH_REMOTE` are used by the daemon's
one-time startup write probe. They verify baseline host capability only. Every
claimed project must have write credentials for its registry URL; the global
probe URLs do not rewrite project clone remotes.

#### Runner Git deadlines and recovery

Set the Git deadline variables in the runner service environment. Each takes
an integer from 1 through 86400 seconds. An unset or invalid value uses the
documented default. Preparation, result handoff, project chat, attachment
exclusions, and the salvage ref sweep share a gate per canonical Git common
directory. Git commands in unrelated clones use independent gates.
If the termination wait expires, the caller returns within its budget and
the runner keeps the affected clone fenced until Git has stopped.

Look for `runner-git-timeout` in the runner journal. The detail identifies
the operation as `Network`, `Local`, or `Cleanup` and names the Git verb or
gate. A timed-out Git command may have reached the remote before it was
interrupted. Preserve these recovery records and rerun through the runner so
it can check the remote and enforce the attempt fence.

- **Worktree salvage.** The checkout and its lease can remain under
  `$RUNNER_WORKDIR/<project>/worktrees/`. A salvage timeout records
  `.leases/<card>.json.cleanup-pending.json` below that directory with the
  worktree path, attempt, and fence. Legacy worktrees omit the project
  directory. The runner retries from the retained checkout and removes the
  marker when it clears the lease after successful teardown.
- **Unfinished worktree creation.** While `git worktree add` runs,
  `.leases/<card>.json.creating.json` marks the folder as incomplete. If the
  command fails or times out, the runner deletes the folder and its Git
  registration and logs `worktree-create-incomplete-removed task=... reason=...`.
  After a runner restart, the next run of the card on this host does the same.
  Do not delete the marker by hand: without it the partial folder is treated as
  work to salvage. See
  [Coding repository preparation](../../system/domains/runner.md#coding-repository-preparation-and-host-holds).
- **Deferred worktree removal.** Once the result is verified on the remote,
  the runner deletes the folder with a separate budget of 5 minutes, outside
  the shared repository gate. If the deletion fails or runs out of time, the run
  still completes with its result. The runner logs
  `worktree-removal-deferred path=... reason=...`, and the same marker carries
  `"secured": true`, `resultSha`, and `resultRef`. The next run of the card on
  this host deletes the folder first. Otherwise the
  [retention sweep](#salvage-store-retention) deletes the folder, lease, and
  marker in any lane, once no run of the card is active on this host and
  `git branch -r --contains <resultSha>` in the project's `repo` clone names a
  branch. A folder that stays is logged as `runner-worktree-retention kept`
  with the reason. A marker without `"secured": true` always keeps its folder.
- **Remote probe refs.** The runner writes a `*.pending` file under
  `.git-probe-cleanup/<scope-hash>/` before pushing each probe ref. Project
  preflight stores these records under `$RUNNER_WORKDIR/<project>/`. The
  startup probe stores them under `$RUNNER_WORKDIR/`. The next matching
  probe skips records held by an active publisher and retries abandoned
  records using the same runner identity and remote. A record with an
  unconfirmed publish remains pending while the ref is absent, regardless of
  its age. A successful publish, explicit remote rejection, or observation of
  the ref confirms the publish outcome. The runner records that confirmation
  before cleanup so it can clear the record after deletion or confirmed absence,
  even if cleanup has to resume after a restart.
- **Disposable startup clones.** A sibling
  `.git-push-probe-<id>.clone-pending` file under `$RUNNER_WORKDIR/`
  tracks each clone from creation through deletion. Startup retries
  abandoned records and skips those held by a live probe or its deletion
  worker. If `runner-git-push-probe-cleanup-pending` persists, check host
  disk and permissions. Older clones with no marker can be removed after
  the runner is stopped and the directory is verified to be a startup probe.

### Push identity setup

Enrolled workers use the [GitHub App](github-app.md#give-a-host-access-in-a-networked-profile).
Bind each fetch and publication repository to the coding identity. Project
clones derive both URLs from the registration. The legacy one-shot and
startup probe settings may name a separate HTTPS publication URL, which also
needs coverage. Keep URLs free of embedded credentials. Before replacing a
service, check its remotes against the [enrolled Git transport rules](github-app.md#enrolled-git-transports).
The runner converts standard `github.com` SSH URLs to HTTPS. Replace other SSH
remotes in the service and its scheduled checkouts with a supported transport.

When a private workspace repository is part of the installation, set
`RUNNER_WORKSPACE_GIT_REMOTE` to its exact origin. The daemon checks that origin
separately from `RUNNER_GIT_REMOTE`. A product fallback success does not make a
failed workspace fetch healthy. Set `RUNNER_WORKSPACE_GIT_REQUIRES_PUSH=true`
only when workspace policy permits publication. The push proof creates and
deletes a temporary ref. A failed cleanup remains a failed proof and needs
operator cleanup. This startup check is host diagnostics; project claim
admission still uses its own registered repository preflight.

### Token requirements

The following token and deploy-key procedures apply to local-profile legacy Git.

The coding runner publishes ordinary source changes. Workflow deliveries use
the [protected publication and retained result procedure](github-app.md#protected-repository-publication-sm-10).
Use one of these permission sets for the ordinary credential:

| Token type | Repository selection | Required permissions |
|---|---|---|
| Fine-grained personal access token, preferred | Resource owner: the organization that owns the repository, or the personal account for a personally owned repository. Select only repositories assigned to this runner. | Repository permissions: **Contents: Read and write**. GitHub adds Metadata read access. |
| Personal access token (classic), compatibility fallback | The token follows all repository access of its user. Use only when organization policy or a fine-grained-token limitation requires it. | Scope **`repo`** for a private repository or **`public_repo`** for public-only access. |

PATs are always tied to the user that creates them. A personal token is not an
organization identity. For an organization repository, prefer a dedicated
machine account, choose the organization as the fine-grained token's resource
owner, and wait for organization approval when its policy requires approval.
The account itself must have repository write access. Authorize a classic token
for the organization's SAML SSO when applicable. For a long-lived integration
that acts on behalf of an organization rather than one user, use a GitHub App
instead of sharing a human user's PAT.

Git credential lookup is path-sensitive when `useHttpPath` is enabled. The
repository URL with `.git` and the same URL without `.git` are different exact
keys. Store the same token under both keys. Run this as the systemd runner user
after configuring an appropriate credential helper:

```bash
git config --global credential.https://github.com.useHttpPath true

read -rp 'GitHub machine-account username: ' runner_github_user
read -rp 'Repository slug (OWNER/REPOSITORY): ' runner_repo_slug
read -rsp 'GitHub token: ' runner_github_token
printf '\n'

for runner_repo_path in "$runner_repo_slug" "$runner_repo_slug.git"; do
  printf 'protocol=https\nhost=github.com\npath=%s\nusername=%s\npassword=%s\n\n' \
    "$runner_repo_path" "$runner_github_user" "$runner_github_token" |
    git credential approve
done
unset runner_github_token

for runner_repo_url in \
  "https://github.com/$runner_repo_slug" \
  "https://github.com/$runner_repo_slug.git"; do
  GIT_TERMINAL_PROMPT=0 git ls-remote "$runner_repo_url" HEAD >/dev/null &&
    printf 'credential ok: %s\n' "$runner_repo_url"
done
unset runner_github_user runner_repo_slug runner_repo_path runner_repo_url
```

Never paste the token into a remote URL. `git credential approve` passes it on
standard input so it does not enter shell history. On a headless host, make sure
the selected credential helper persists for the runner user and protects its
storage with user-only permissions.

Record token subtype, owner, exact repository grants, repository purpose, and
runner hosts separately. Use issuer expiry when known; leave it unknown when
the issuer does not supply it. Rotate before a known expiry:

1. Create and approve the replacement token with the same repository selection
   and permissions.
2. Remove both old exact-match entries, then repeat the copy-paste storage block
   above with the replacement token:

   ```bash
   read -rp 'Repository slug (OWNER/REPOSITORY): ' runner_repo_slug
   for runner_repo_path in "$runner_repo_slug" "$runner_repo_slug.git"; do
     printf 'protocol=https\nhost=github.com\npath=%s\n\n' "$runner_repo_path" |
       git credential reject
   done
   unset runner_repo_slug runner_repo_path
   ```

3. Re-run both `git ls-remote` checks and restart `agent-host.service`.
   Confirm `Fallback repo: ok` and the contents-only workflow status in
   **Workspace Settings -> Execution Hosts**.
4. Revoke the old token only after every assigned repository and runner is
   green and all deploy keys created with that token have been checked.
   GitHub deletes deploy keys created with a personal access token when that
   token is deleted, and deletes keys created with an OAuth app token when
   that token is revoked. A token owner's departure or repository-access
   removal also invalidates the runner identity and requires immediate
   rotation.

The renewal adapter stages a replacement in a host-only 0600 Git helper file,
proves fetch and required push against the exact origin with that generation,
then updates the active helper after active transports drain. A denied grant,
failed proof or interruption leaves the old helper generation in place. The
host journal keeps only operation IDs, generations and proof states. Protected
human consent remains necessary to obtain a new bearer; it is never written
to a task command, prompt or result. Revocation is a separate authorized
step because the provisioning token may own deploy keys.

The guided installer tracked by AGT-2334 must link to this section and include a
**Create token** step before credential storage. That step shows the
fine-grained and classic checklists above, records both URL forms, runs both
read checks, then waits for the daemon capability result. Installer UI and
secret-handling implementation remain on the installer card.

A repository deploy key also works when the host uses an exact per-repository
Git URL rewrite for transport. Generate it as the systemd runner user. Only the
public key leaves the host:

```bash
install -d -m 0700 ~/.ssh
ssh-keygen -t ed25519 -f ~/.ssh/agent-studio-deploy -C 'example-runner:agent-studio' -N ''
cat ~/.ssh/agent-studio-deploy.pub
```

In GitHub, an organization owner must first allow repository deploy keys in the
organization security/settings policy. If the GitHub API returns `422 Deploy
keys are disabled for this repository`, this organization policy is still off.
After it is enabled, add the public key under repository Settings, Deploy keys,
select **Allow write access**, and keep the private key on the runner. Pin its
use without changing the stored project remote:

```sshconfig
Host github-agent-studio
  HostName github.com
  User git
  IdentityFile ~/.ssh/agent-studio-deploy
  IdentitiesOnly yes
```

```bash
git config --global url."git@github-agent-studio:agent-orc/agent-studio.git".insteadOf \
  https://github.com/agent-orc/agent-studio.git
RUNNER_GIT_REMOTE=https://github.com/agent-orc/agent-studio.git
RUNNER_GIT_PUSH_REMOTE=git@github-agent-studio:agent-orc/agent-studio.git
```

The exact rewrite keeps `remote.origin.url` and `remote.origin.pushurl` equal to
the registry value while Git uses the deploy-key SSH transport. Add one exact
rewrite per assigned repository. The `RUNNER_GIT_PUSH_REMOTE` value above is
still only the startup probe input.

For managed replacement, the host adapter creates a new ed25519 key under a
protected directory and journals its public fingerprint. An authorized
administration session registers only the public key and records the GitHub
key ID and the provisioning credential ID. Missing administration permission
is a guided repository-administrator step. Before switching the exact
repository rewrite, the platform Git layer proves fetch with the candidate
identity alone and, when policy requires write access, proves a real
temporary-ref push and delete. Active transports must drain first. The old
GitHub key and known host-local private key are retired only after proof and
switch. A retry searches GitHub by fingerprint before creating a key, so a
lost registration receipt does not duplicate the key. The host must supply
its active-transport drain check and old key path to complete an automatic
rotation; otherwise the receipt stays pending for guided retirement.

The `agent-host --renew-repository-access` maintenance command is the host
entry point for these two flows. Put a metadata-only JSON request outside any
checkout and run it as the target host's runner account. Use the
`RepositoryHttpsRotationRequest` or `RepositoryRotationRequest` fields in the
runner contract. The request includes the exact origin, repository purpose,
expected generation and stable operation ID; it must contain no bearer or
private key. The command writes a redacted status and exit code `0` when
complete, `3` when a guided step or proof is pending, or `2` on a failed
operation. Reuse the same operation ID on retry.

The host operation has a five-minute deadline; each workstation
administration command has a two-minute deadline.

A deploy-key request has this shape; replace each fixture identifier with the
current registry and GitHub values. `OldHostLocalRef` is the existing host
key path outside the checkout. The host generates the replacement path.

```json
{
  "OperationId": "rotation-2026-10-fixture",
  "HostId": "runner-host-fixture",
  "ExpectedGeneration": "old-generation-fixture",
  "Owner": "example",
  "Repository": "private-workspace",
  "Purpose": "workspace",
  "Origin": "git@github.com:example/private-workspace.git",
  "RequiresPush": true,
  "OldGitHubKeyId": 42,
  "ProvisioningCredentialId": "workstation-oauth-record",
  "OldHostLocalRef": "/protected/old-deploy-key"
}
```

Use `agent-host --renew-repository-access discover-https
/protected/discovery-request.json` before R4 when subtype or grants need
discovery. The metadata request names the credential ID, exact origin,
repository purpose, required push policy, and issuer subtype or expiry if
actually known. Supply the current bearer on protected standard input. The
command queries the exact GitHub repository and prints subtype, fetch and
push grants, and issuer expiry as separate metadata fields. Unknown issuer
expiry remains unknown. Never put the bearer in the JSON request.

```json
{
  "CredentialId": "runner-https-record",
  "RepositoryPurpose": "workspace",
  "Origin": "https://github.com/example/private-workspace.git",
  "RequiresPush": true,
  "IssuerSubtype": null,
  "IssuerExpiresAt": null
}
```

An HTTPS renewal request uses the discovered metadata as its `Metadata`
object. Unknown issuer expiry is represented by `null` and `unknown`:

```json
{
  "OperationId": "https-rotation-fixture",
  "ExpectedGeneration": "old-generation-fixture",
  "Metadata": {
    "CredentialId": "runner-https-record",
    "TokenSubtype": "unknown",
    "RepositoryPurpose": "workspace",
    "Origin": "https://github.com/example/private-workspace.git",
    "RequiresPush": true,
    "FetchGrant": true,
    "PushGrant": true,
    "IssuerExpiresAt": null,
    "ExpiryKnowledge": "unknown"
  },
  "OldCredentialId": "prior-runner-https-record"
}
```

For HTTPS renewal, supply the new token through protected standard input to
`agent-host --renew-repository-access https /protected/request.json`. The token
input must be closed after the value so the command can continue. The token
is staged in a host-only Git credential file and never appears in the request
or result. For deploy-key renewal, run
`agent-host --renew-repository-access deploy-key /protected/request.json` on
the target host. Configure `RUNNER_GITHUB_ADMIN_SSH_HOST` to a trusted SSH
alias for the provisioning workstation. The fixed workstation command uses
that account's authorized `gh` provisioning session for GitHub administration;
only the public key and repository metadata cross SSH. The workstation must
have `agent-host` on `PATH`, `RUNNER_WORKSTATION=1`, and a comma-separated
`RUNNER_GITHUB_ADMIN_REPOSITORIES` allowlist of exact `owner/repository`
names in its SSH command environment. Restrict the SSH identity to this
administration command. A workstation that is itself the target host may use its local
`gh` session with `RUNNER_WORKSTATION=1`. Record the actual provisioning-token
subtype from its issuance receipt; do not infer OAuth from `gh auth token`.
If no protected administration
session is available, the command returns `administrator-action-required`
without creating a host key. After the runner has completed active Git
transports, repeat the same command with `--drained` to permit the switch and
retirement. The flag is an operator assertion that active transports have
finished; do not set it while a Git operation is in flight. Keep the old
GitHub key and host key until the exact-origin fetch and required push proof
have passed. Subsequent rotations fence the active HTTPS generation with a
host-local marker and the active deploy-key generation with the resolved
managed SSH alias. Token revocation remains a separate administrator action after
checking its dependent deploy keys.

At daemon startup, the runner first performs `git push --dry-run` to
`refs/heads/runner-capability-probe/<runner-id>`. It then commits a disabled
throwaway workflow with `[skip ci]`, pushes it to a unique branch below that
namespace, and immediately deletes the branch. This second push proves the
GitHub workflow permission that a dry-run cannot prove.

The runner publishes one of three statuses:

- `ready`: contents and workflow pushes succeeded.
- `ready-no-workflow-scope`: contents pushes succeeded, but GitHub rejected the
  workflow change. Claims remain enabled because card file scope is not known
  before execution.
- `read-only`: the configured fallback push path failed. Project claims still
  depend on their own repository delivery preflight.

Execution Hosts shows separate **Fallback repo** and **Fallback workflow**
badges for the fallback repository. Contents-only is the expected status
for managed repositories. The same classifier recognizes a workflow rejection
when publishing retained work. Its `worktree-blocked` message directs the
operator to the [reviewed publication procedure](github-app.md#recover-a-retained-remote-workflow-result).
Restarting the unit after an ordinary credential rotation refreshes the
fallback status.

### Remote completion protocol

The Task Server returns the operator-authored `prompt.md` verbatim. Immediately
before spawning either CLI, the standalone runner appends the same mandatory
completion protocol used by the local runner. It requires exactly one final
`[[TASK_DONE]]`, `[[TASK_BLOCKED:<reason>]]`,
`[[TASK_NEEDS_INPUT:<reason>]]`, or `[[TASK_NOOP]]` line. This assembly happens
inside the shared task execution path, so daemon claims and one-task diagnostics
cannot drift. The shipped log contains
`remote-completion-protocol appended to task prompt` before the spawn line.

Codex `exec --json -` output remains JSONL on stdout. The scanner consumes the
complete stdout buffer after the process and asynchronous readers have drained;
the sentinel inside an `item.completed` agent message is recognized without a
Codex-version-specific event parser.

## 4. Assign projects and run the daemon

Assignment is stored through the Task Server API. The following assigns a
remote-capable project to this daemon; use an empty `executionRunner` to hand it
back to the local runner:

```bash
curl -X PUT "$RUNNER_SERVER_URL/api/projects/my-project/execution-runner" \
  -H 'Content-Type: application/json' \
  -H 'X-Client-Id: <registered-operator-client-id>' \
  -d '{"executionRunner":"example-runner","remoteExecutionEnabled":true}'
```

Start the foreground daemon with no task argument or with `--poll`:

```bash
export RUNNER_SERVER_URL=http://<studio-host>:5030
export RUNNER_NAME=example-runner
export RUNNER_MAX_PARALLELISM=2
/opt/agent-host/current/agent-host --poll
```

The daemon registers once, polls `POST /api/runner/claim`, and fills free host
slots. The server only returns pickup-eligible `2-ready` cards from assigned,
remote-capable projects and moves a successful fenced claim to `3-progress`.
Before the first lease for each host/project pair, the server offers the
registered repository without moving the card. The daemon creates or refreshes
`$RUNNER_WORKDIR/<project-id>/repo` (a full clone, the same checkout the first
claim prepares), sets both `origin` URLs to the registered
URL, verifies them with `git remote get-url`, fetches, and runs
a real write probe that creates and removes a temporary
`runner/<runner-id>/delivery-preflight-*` ref. It reports that result in a
second claim request. A failed probe refuses the claim with its Git error and
leaves the card in `2-ready`. A successful result is cached for following
cards. Changing the project's repository registration or integration branch
invalidates it automatically.

At startup the daemon reads `RUNNER_STATE_DIR` before registration or a new
claim. Each live worker directory contains a durable `lease-authority.json`
with the last server-issued expiry, a stop-before deadline one heartbeat before
expiry, and confirmed, uncertain, or rejected replay state. A persisted
deadline watcher runs while registration is unavailable. If stop-before is
reached, it reaps and verifies every process whose cwd belongs to the worktree,
records `authority-deadline-exhausted`, and retains the slot for honest server
reconciliation. It never starts a replacement while death is unproven.

A persisted coding attempt is adopted only when its worker PID still has the recorded
start time and `/proc/<pid>/cwd` resolves to the recorded worktree. The daemon
then restores the same lease, fence, Task Server run id, and attempt instance,
and follows the worker's JSONL output file from the persisted sequence. A
worker that finished during the short restart window is finalized from its
atomically written result file. The same inspection resolves both startup and
the attached-process poll. If the PID exits while that inspection is running,
the daemon re-reads the terminal result before it can classify the worker as
missing. The slot enters `launching` before
`Process.Start`, and the worker writes its own atomic `worker.json` identity
before starting the CLI. Startup briefly waits for that identity, closing the
child-start-to-slot-save handoff window without trusting an unverified PID. A
missing process, reused PID, or worktree mismatch is never heartbeated: the
lease is actively released and the Task Server returns the Progress card to
Ready with the next claim using a higher fence. This recovery preserves the
bounded attempt/autonomy contract; it does not create a second attempt or an
autonomous task store on the Runner.

The Review service uses the same positive process-proof boundary under
`RUNNER_STATE_DIR/reviews`. Before starting the ReviewPlan it persists the
immutable ReviewAttempt, subject, original lease/fence, and exact review
workspace. Its detached worker writes `review-worker.json`,
`review-progress.json`, and `review-result.json`. On restart the replacement
Review daemon verifies PID start time and `/proc/<pid>/cwd`, renews the persisted
lease instance, and completes the same attempt and fence. Completed review
commands and an in-flight command are not relaunched. Recovered slots resume
before the daemon evaluates host load for a fresh claim, so load admission can
close without discarding in-flight test time.

If the Review worker is missing, its PID was reused, or its cwd differs, the
replacement does not adopt it. While the lease is still valid it kills what is
left of the old worker's cgroup and starts a new worker for the same attempt,
which resumes from `review-progress.json`; a slot cut during workspace
preparation is prepared again (AGT-3647). If the old lease already expired and
the Task Server hands the attempt back, the daemon runs it again from a fresh
workspace under the new fence. After two relaunches a worker that dies again is
settled with a fenced `ReviewInfra / ExecutorRestarted` report containing the
failed proof, completed step ids, completed-command duration, and retry reason.
It never runs from the unproven process. The deterministic
`review-report:<attempt>:<fence>` key can replay the same terminal payload, but
the authority rejects a conflicting payload.

During a Task Server or transport outage, transient claim, heartbeat, event,
artifact, result-handoff, and completion failures do not terminate the daemon.
Already-claimed workers may continue only until their durable stop-before
deadline. Output and terminal facts accumulate in the monotonic local outbox;
new claims stop, and no queued report is replayed while authority is uncertain.
After connectivity returns, a successful exact-lease and exact-fence renewal
must reconcile authority before replay. Idempotency keys make retrying a lost
response safe. Task Server restart is different from transport recovery: it
quarantines the attempt as `process-unknown` and requires positive containment
proof before a higher-fenced replacement can start.

The per-project probe additionally gates the first claim because a project
must have a proven delivery path before the host takes any of its work. After a
daemon interruption, the next claim requeues
assigned Progress work once its lease is free and issues a higher fencing token.

### systemd deployment

Use the product-owned host controller for the first install and every update.
The Coding example is:

```bash
bash scripts/remote-runner-onboard.sh \
  --host <ssh-target> \
  --server <task-server-url> \
  --topology central \
  --runner-name example-runner \
  --role coding \
  --project PROJ-001 \
  --git-remote <fetch-url> \
  --git-push-remote <push-url>
```

Compare the host's code in Access and approve within 15 minutes. The controller
reuses the saved role identity when run again. For a role enrolled separately,
pass its `--runner-id` and protected `--auth-token-file`. Use `--role review`
to install or update `agent-runner-review.service` with a separate identity. The controller derives
role resource policy, writes it into the main unit, migrates legacy resource
drop-ins, runs `daemon-reload`, and replaces the selected service process.
Review installation writes the versioned `RefuseManualStop=true` and
`Restart=on-failure` drop-in before it signals the current MainPID or starts an
inactive unit. Do not copy
`deploy/systemd/agent-runner.service` directly for a managed host; that file is
the legacy static unit reference and cannot derive a host quota.

At minimum, `runner.env` sets `RUNNER_SERVER_URL`, `RUNNER_ID`, `RUNNER_NAME`,
`RUNNER_GIT_REMOTE`, and `RUNNER_GIT_PUSH_REMOTE`. A networked deployment also
sets `RUNNER_AUTH_TOKEN_FILE`; the credential itself stays in that separate
protected file. `RUNNER_CLIENT_ID` remains optional attribution. The controller
installs `agent-host.service` and declares the transitional `agent-runner.service`
alias; new operations target `agent-host.service`. The unit restarts after
failures, logs to journald,
requests graceful SIGTERM drain, and best-effort starts
`~/bin/stack-start.sh` before the daemon so host-local screenshot runs have a
clean Mode-A Studio stack.

The Coding and Review units also load
`/etc/agent-runner/provider-auth.env` after their role-specific runner
EnvironmentFile. Keep the provider file separate from `runner.env` so ordinary
configuration updates cannot expose or overwrite provider credentials.

The managed units deliberately use `KillMode=process`. This is required:
`control-group` kills detached job workers and makes safe reattachment
impossible. `StartLimitIntervalSec=300`, `StartLimitBurst=5`, and
`RestartSec=10s` bound a broken-binary restart loop while allowing ordinary
recovery. Review alone also loads `RefuseManualStop=true`, so direct
`systemctl stop` and `systemctl restart` requests are refused. Its
`Restart=on-failure` override restarts crashes but leaves a successful drain
stopped. Installing or changing the unit requires root, followed by
`systemctl daemon-reload`.

The coding and review daemons stop and await model acceptance probes on
shutdown. The unit's post-stop hook also reaps probe processes after the main
process exits, including after a forced stop. At startup each daemon sweeps
the probe workspace and the legacy workspace in its own unit before contacting
the Task Server. Cancellation checks the marker inherited from the current
probe. The unit sweeps also recognise the dedicated probe directories. On Linux,
cleanup verifies and signals each process through the same open `/proc` descriptor
so a recycled PID cannot redirect the signal. Detached task workers remain eligible
for reattachment.

The runner consults `codex debug models` for the service sign-in before
starting acceptance requests. The catalogue filters configured routes and
built-in candidates. If model discovery is unsupported or returns no usable
catalogue, the runner uses the configured candidates and installed CLI version
checks. A listed model still needs acceptance evidence from a real request.

### Restart, drain, handoff

#### Host-agent role migration

DP-S2 uses Dossier decision D2 option A. Start one `agent-host host-agent run`
service per machine with both roles disabled. Its config points to the existing
coding and review environment files. The two files must resolve to the same
Task Server and physical hostname, distinct runner IDs and state directories,
and distinct provider CLI homes. The host-agent service account must be able
to read both role credentials and state directories. Keep the existing
Task Server credentials and runner IDs: the host agent never mints an attempt
or performs a Git publication. DP-S1 placement is still shadow only.

```json
{
  "stateDirectory": "/var/lib/agent-host/host-agent",
  "coding": {
    "environmentFile": "/etc/agent-runner/runner-coding.env",
    "homeDirectory": "/var/lib/agent-runner/coding",
    "additionalEnvironmentFiles": ["/etc/agent-runner/provider-auth.env"]
  },
  "review": {
    "environmentFile": "/etc/agent-runner/runner-review.env",
    "homeDirectory": "/var/lib/agent-runner/review",
    "additionalEnvironmentFiles": ["/etc/agent-runner/provider-auth.env"]
  }
}
```

The host agent reads literal `KEY=value` environment assignments, with optional
single or double quotes. It does not evaluate shell expressions. Keep secrets
in the existing token files, with owner-only permissions. Use the existing
role-specific provider home paths in `homeDirectory`; do not copy live login
files into a new home. Install the supplied
[agent-host.service](../../../deploy/agent-host/systemd/agent-host.service) as `agent-host.service`, adjust
its service user and writable roots for those homes, create its state directory,
and reload systemd. Before migration,
deploy a binary containing the coding drain barrier to the old coding unit.
The review unit already has a drain barrier. Point both the old services and
the host config at the same role state directories. Then run one role at a
time:

```sh
sudo systemctl start agent-host.service
agent-host host-agent migrate-role /etc/agent-runner/host-agent.json coding
agent-host host-agent migrate-role /etc/agent-runner/host-agent.json review
agent-host host-agent inventory /etc/agent-runner/host-agent.json
```

`migrate-role` leaves a persistent barrier in the old role state directory.
The old daemon stops new claims, reconciles and finishes its attempts, writes
an acknowledgement with zero active slots, and exits. Only then does the
command persist the role as enabled. The host agent reads the existing slot
files and starts the adapter, which registers and reconciles through the Task
Server before taking claims. A timeout or unreadable slot holds migration;
do not delete the barrier to force an active lease across executors. After
the host adapter is observed claiming, disable the old systemd role unit so
it does not repeatedly start and drain. The role-local process lock protects
host-agent restarts when a previous adapter process remains alive.

Use `agent-host host-agent drain-role ... coding` or `... review` to stop one
adapter admitting work and wait for zero attempts. To roll back, run
`agent-host host-agent rollback-role <config> <role>`; it drains and disables
the host role before clearing the old daemon barrier. Then explicitly start
the old role unit. A failed drain leaves the claim barrier in place and does
not reopen the old unit. The host agent keeps a role-state file and a
`attempt-inventory.json` projection under `stateDirectory`; inspect those
alongside Task Server attempt records after a crash. Never edit these files
to transfer a lease.

For the DP-S2 canary, restart the host agent while one coding and one review
attempt run. Confirm each adapter reconnects with its original runner ID,
the Task Server shows one current authority holder per attempt, and each
attempt either finishes once or has fenced cleanup evidence. Check that the
old daemon's acknowledgement reached zero before the first new claim and that
no duplicate completion or publication was recorded. Record the host-agent
process CPU and resident memory over an idle five-minute window, excluding
its role children, before widening the canary. The container executor and
production placement switch belong to later slices.

#### Post-work cohort canary and rollback (DP-S8)

Post work stays on the backend queue until an operator switch. First set
`PostWork:Mode=shadow` on the backend (the Task Server default
`TaskServer:PostWorkMode=shadow` accepts subjects) and compare
`GET /api/projects/{project}/post-work/shadow`: every unfinished auto-review
card needs a subject, and the difference count names cards no advertised post
host could take. For a canary, set both switches to `canary`, add a `post`
role to the host-agent config with its own runner ID and state directory,
set `RUNNER_POST_WORK_IMAGE=<image>@sha256:<digest>` on Linux, advertise role
`post` in the host placement record, then run
`agent-host host-agent migrate-role <config> post`.

```sh
curl -X POST .../api/projects/<project>/post-work/cohorts \
  -d '{"cohortId":"canary-1","taskIds":["AGT-1","AGT-2"]}'
curl -X POST .../api/projects/<project>/post-work/cohorts/canary-1/advance
```

`advance` keeps the cohort `draining` while a backend pass still holds a card
and converts it to host ownership only after that pass recorded its outcome.
Repeat it until the phase is `host`. To roll back, call
`.../cohorts/canary-1/rollback` with a reason: live host leases are revoked,
late reports are refused, and the response lists the cards re-enqueued to the
backend queue. Keep the cohort record (`GET /api/v1/post-work/cohorts/<id>`)
with the canary evidence; the in-memory queue path is retired only after a
canary and a rollback record show no missed card or duplicate decision.

The first isolated worktree sample on 28 October 2026 ran the built host agent
for 30.02 seconds with both role adapters disabled. At 0.5-second intervals,
the supervisor used a mean 0.899% and p90 1.999% of one CPU core; median RSS
was 50.266 MiB and maximum RSS was 50.992 MiB. This is process overhead only.
It excludes adapter children, active attempts, systemd, and the five-minute
production canary window, so it is a baseline rather than a rollout threshold.

#### Optional Kubernetes Job canary

DP-S7 implements Dossier D6 option A for an installation that already has an
approved Kubernetes cluster. The operator supplies a kubeconfig restricted to
one namespace and a digest-pinned Linux role image. The host-agent claim and
AGT-3019 allocation happen first. No Kubernetes Job is an attempt or
publication authority. The switch defaults to `off`; `shadow` keeps process
execution, and `canary` enables the separate claimed-attempt command:

```sh
export RUNNER_KUBERNETES_JOB_MODE=canary
export RUNNER_KUBERNETES_NAMESPACE=<approved-namespace>
export RUNNER_KUBERNETES_KUBECONFIG=<namespace-scoped-kubeconfig>
agent-host work-container kubernetes-run --attempt <claimed-attempt.json> \
  --grant-half-cores <n> --allocation-version <v> --acknowledged-version <v> \
  --broker-url <task-server-url> --broker-bearer-file <runner-bearer-file> \
  --runner-id <runner-id> --instance-id <instance-id> --subject-id <subject-id>
```

Only a canonical GitHub HTTPS repository can use the brokered credential.
The credential is mounted as a projected Secret file in the Pod. The Job and
Secret are labeled with attempt, lease and fence; the Job requests and limits
the exact half-core grant and its matching memory. It has a finished-Job TTL
of five minutes, but normal teardown deletes it and its Pods and Secret at
once. A Job owner reference lets Kubernetes collect the Secret when TTL
deletes the Job after a host failure. Kubernetes ServiceAccount token automount is disabled. The cluster
needs a namespace policy that denies other workloads access to the projected
Secret and an encrypted Secret store. The host runner owns no cluster install
or upgrade path.

After host or cluster recovery, run reconciliation before new admissions:

```sh
agent-host work-container kubernetes-reconcile --host <host-id> \
  --inventory <host-agent-attempt-inventory.json> \
  --broker-url <task-server-url> --broker-bearer-file <runner-bearer-file> \
  --runner-id <runner-id> --instance-id <instance-id> --subject-id <subject-id>
```

Reconciliation remains available when the canary switch is `off` or `shadow`,
so disabling new Jobs never blocks cleanup of old ones.
The local Kubernetes state directory retains issuance and cleanup receipts
until reconciliation verifies deletion. A cluster list error prevents new
admissions. A Pod retry or reschedule stays within the original Job and does
not create another Task Server attempt. Windows remains on the process
executor; enable a cluster profile for it only through a separate acceptance.

#### Work container executor canary

DP-S3 uses Dossier decision D3 option A: a fresh Linux work container per
claimed attempt, with the process and cgroup executor retained as rollback
(option B). Windows keeps the worktree process executor in a Job Object and
never needs Docker. The switch is host-local; since SM-11 it defaults to
`contained` on Linux (see [below](#per-attempt-containment-by-default-sm-11)):

| Variable | Default | Meaning |
|---|---|---|
| `RUNNER_WORK_CONTAINER_MODE` | `contained` on Linux, `off` elsewhere | `contained` (SM-11) runs attempts in containers once the host's canary verdict is go and fails closed afterwards; `shadow` records `executor-shadow.json` beside each detached worker; `canary` enables `agent-host work-container run` without the SM-11 prerequisites; `off` is the rollback. |
| `RUNNER_WORK_CONTAINER_RUNTIME` | `docker` | `docker` or `podman`; the host agent calls the CLI, the work container never gets its socket. |
| `RUNNER_WORK_CONTAINER_IMAGES` | `/etc/agent-host/work-container-images.json` | Digest-pinned role image manifest. |
| `RUNNER_WORK_CONTAINER_MAX_CPUS` | host cores minus 2 | Host profile ceiling for one grant and for all live grants. |
| `RUNNER_WORK_CONTAINER_MAX_MEMORY_MB` | RAM minus max(4 GiB, 15%) | Host profile memory ceiling. |
| `RUNNER_WORK_CONTAINER_MEMORY_MB_PER_HALF_CORE` | `2048` | Memory limit granted per AGT-3019 half-core. |
| `RUNNER_WORK_CONTAINER_CACHE_VERSION` | `1` | Generation of the read-only npm, NuGet, Playwright and repository seed volumes. |
| `RUNNER_WORK_CONTAINER_NETWORK` | `agent-work` in contained mode, else `bridge` | `host` and `container:*` are refused; the launcher admits only networks of the applied work zone. |
| `RUNNER_WORK_CONTAINER_LAUNCHER` | `/run/agent-work-launcher.sock` in contained mode | Every runtime call goes to the socket-activated root launcher; set it in canary mode to use the launcher there too. |
| `RUNNER_WORK_CONTAINER_GIT_READ_TASK` | unset | Selects a single task key for the daemon checkout canary. Equivalent to `--work-container-git-read-task <TASK-KEY>`. |

Detached coding and review workers stay on the process executor in every mode.
The DP-S5 coding canary uses Task Server's brokered GitHub App read token,
injected through Docker or Podman stdin into the container's private tmpfs.
Provider CLI account sharing remains disabled until the refresh proof passes.
In canary mode, `agent-host
work-container run --attempt <attempt.json> --grant-half-cores <n>
--allocation-version <v>` executes one attempt that needs no provider
credential. Routing claimed gate subjects to it belongs to DP-S4.

**Breaking change in AGT-4449.** The optional `environment` object in
`attempt.json` can supply project-specific, non-secret string values. The
runner now rejects reserved names before creating the attempt container,
including for canaries without brokered credentials. A reserved entry fails
the command with `Environment '<name>' is reserved for the work container.`
The runner reserves the `AGENT_` and `GIT_` prefixes and the names below.
These checks are case-sensitive.

- Home and CPU settings `HOME`, `DOTNET_CLI_HOME`, `DOTNET_PROCESSOR_COUNT`.
- Cache settings `npm_config_cache`, `NUGET_PACKAGES`,
  `NUGET_FALLBACK_PACKAGES`, `PLAYWRIGHT_BROWSERS_PATH`,
  `PLAYWRIGHT_SKIP_BROWSER_GC`.
- Build-server settings `MSBUILDDISABLENODEREUSE`, `DOTNET_CLI_USE_MSBUILD_SERVER`.

Remove these entries from existing attempt templates, even when their values
match the runner defaults. Use `exactSha`, `repositoryKey`, `repositorySource`,
`sourceLineage`, and `prepareProject` to describe the checkout and preparation.
The runner supplies the container homes, CPU hint, private caches, and
build-server settings. Omit `environment` when the command needs no custom
values. Invalid or secret-shaped variable names are still rejected.

To prepare the DP-S5 repository credential canary, place a 32-byte base64
wrapping key in a mode-0600 file outside the Task Server data directory and
set `TaskServer:AttemptCredentialWrappingKeyFile` to its path. Keep the key in
the installation recovery set. Create a mode-0600 root JSON file under
`/dev/shm` with `AppId`, `InstallationId`, numeric `RepositoryId`, canonical
`RepositoryUrl`, and `PrivateKeyPem`. Import it offline with:

```sh
task-server attempt-credentials import-github-app \
  --store-dir <task-server-data-dir> --wrapping-key-file <key-file> \
  --repository-key <registered-repository-id> --root-json-file <protected-tmpfs-json>
```

Remove the plaintext import file after the command succeeds. Set
`TaskServer:AttemptCredentialCanaryEnabled=true` only for a fenced coding
canary. Pass `--broker-url`, `--broker-bearer-file`, `--runner-id`,
`--instance-id`, and `--subject-id` to `agent-host work-container run` along
with its normal claim and grant inputs. The bearer file remains on the host;
the attempt file contains no token. Exchange and renewal require the current
lease and fence. The broker requests one registered repository with
`contents:read`, records issuance metadata, and revokes on teardown; an
unavailable issuer leaves at most the token's one-hour expiry backstop.

#### Verify fenced container result export

Run this canary only after AGT-4106, AGT-4107, AGT-4113 and AGT-4147 are
integrated and proven, using the enrolled role identity and its restricted
launcher. Managed coding and review container launch remains opt-in work for
the role launch adapter. The ordinary detached process route remains the
default.

Prepare an authority-bearing attempt JSON with `exportResult: true`, an exact
input SHA, and `sourceLineage` for coding. The command must write the existing
detached-worker terminal schema to `$AGENT_WORKER_DIR/result.json` for coding or
`$AGENT_WORKER_DIR/review-result.json` for review. Coding writes artifact files
under `$JOB_RESULTS_DIR`. The stage returns a Git patch and tree ID along with
the coding sentinel. The bound is 256 artifact files, 8 MiB per artifact,
16 MiB for coding artifact and patch bytes combined, and 32 MiB for the
serialized export. Review artifacts travel in the existing typed review result.
Use an approved bare repository for this no-provider canary.

Set `ATTEMPT_JSON`, `GRANT_HALF_CORES`, and `ALLOCATION_VERSION` from the
current claim and the runner's acknowledged allocation. Use the same command
and inputs to resume a pending canary export under the original lease.

```bash
: "${ATTEMPT_JSON:?}" "${GRANT_HALF_CORES:?}" "${ALLOCATION_VERSION:?}"
agent-host work-container run --attempt "$ATTEMPT_JSON" \
  --grant-half-cores "$GRANT_HALF_CORES" --allocation-version "$ALLOCATION_VERSION" \
  --acknowledged-version "$ALLOCATION_VERSION"
```

Check the receipt's `exactSha`, `sourceLineage` and `cleanupVerified` against
the attempt. The host keeps pending result custody under
`$RUNNER_STATE_DIR/work-containers/result-spool`. For an enrolled role's durable
slot, check the Task Server's coding handoff and artifact acknowledgement or
its review report acknowledgement. A stale claim must obtain new authority
through the Task Server's existing recovery path.

#### Publish and verify prepared checkout seeds

On the maintenance host, use the following commands after the four launcher
prerequisites listed below are integrated and verified. Use an approved bare
source and a trusted dependency restore created using the same pinned role
image and input commit. Use a fresh cache version when preparing a new set.
The new `agent-seed-*` namespace excludes the legacy writable volumes.

From the release checkout, set `REPOSITORY_KEY` to the registered repository
key, `EXACT_SHA` to the claimed input commit, `TRUSTED_BARE_SOURCE` to the
approved local bare repository, and `TRUSTED_PREPARATION` to the retained
trusted restore directory containing `npm`, `nuget`, and `playwright`.
Use the same cache version in the enrolled runner's environment.

```bash
: "${REPOSITORY_KEY:?}" "${EXACT_SHA:?}" "${TRUSTED_BARE_SOURCE:?}" "${TRUSTED_PREPARATION:?}"
export RUNNER_WORK_CONTAINER_CACHE_VERSION=2
for seed in repo npm nuget playwright; do
  volume="agent-seed-$seed-$REPOSITORY_KEY-v$RUNNER_WORK_CONTAINER_CACHE_VERSION"
  sudo docker volume create --driver local \
    --label agent-studio.work-container=1 --label "agent-studio.repository=$REPOSITORY_KEY" "$volume"
  mountpoint=$(sudo docker volume inspect --format '{{.Mountpoint}}' "$volume")
  if [ "$seed" = repo ]; then
    sudo bash scripts/work-container-seed.sh mirror "$mountpoint" "$EXACT_SHA" "$TRUSTED_BARE_SOURCE"
  else
    sudo bash scripts/work-container-seed.sh package "$mountpoint" "$EXACT_SHA" "$TRUSTED_PREPARATION/$seed"
  fi
done
```

For each of two claimed attempts on the same commit, write a separate attempt
JSON file using the live claim and the authoritative prepared worktree. Use
this example as a template and replace the sample claim and repository values.

```json
{
  "hostId": "coding-host",
  "role": "coding",
  "attemptId": "run-example",
  "leaseId": "lease-example",
  "fence": 7,
  "authorityEpoch": 7,
  "repositoryKey": "repo_0e97036043bd9f6a4378dc5734c440d5d5ab77440eeaf086dc79131be2022e86",
  "repositorySource": "https://github.com/example/private.git",
  "exactSha": "3333333333333333333333333333333333333333",
  "sourceLineage": {
    "workBranch": "runner/coding-runner/PILOT-1",
    "integrationRef": "refs/heads/main",
    "deliverySha": "1111111111111111111111111111111111111111",
    "integrationSha": "2222222222222222222222222222222222222222"
  },
  "prepareProject": true,
  "command": ["dotnet", "build", "--no-restore"]
}
```

Use the enrolled host ID and copy the attempt ID, lease ID, fence and authority
epoch from the claim. For the coding canary, use the registered repository key
and its canonical GitHub HTTPS clone URL. Keep the broker bearer in the host
file passed via `--broker-bearer-file`.

The optional `environment` object accepts additional variables. Every attempt
rejects keys beginning with `AGENT_` or `GIT_` and keys that override values
set by the launcher. This also applies when `prepareProject` is omitted or
`false`. Remove reserved keys from existing attempt JSON files before reuse.
Launcher-owned settings include `HOME`, `DOTNET_CLI_HOME`,
`DOTNET_PROCESSOR_COUNT`, build-server settings, and the cache variables
`npm_config_cache`, `NUGET_PACKAGES`, `NUGET_FALLBACK_PACKAGES`,
`PLAYWRIGHT_BROWSERS_PATH`, and `PLAYWRIGHT_SKIP_BROWSER_GC`.

Copy `exactSha` from the prepared worktree's HEAD. The Git seed must contain
that commit or the registered GitHub HTTPS source must serve it. Set
`sourceLineage.workBranch` to the short work branch name. Set
`sourceLineage.integrationRef` to the full integration branch ref. The
container recreates the local work branch at `exactSha` and carries
`integrationRef` as metadata. Set `deliverySha` to the
retained delivery commit and `integrationSha` to the integration commit used
in continuation preparation. Omit either SHA or use JSON `null` when that
parent is absent. Each supplied SHA must be a full lowercase commit ID
reachable from `exactSha`, including `exactSha` itself. The checkout fails if
the Git seed and the approved source both fail to establish the required
lineage. When the seed can check out the commit but lacks the required
history, the container discards its private checkout and fetches the same
`exactSha` from `repositorySource`. The receipt records a repository cache
miss and identifies the rejected generation if the fresh checkout establishes
the required lineage. An active conflicted continuation requires the original
worktree and index.

Older attempt files may omit `sourceLineage` for a detached checkout and
`prepareProject` to run the command without project preparation. For this
verification, supply the prepared lineage and set `prepareProject` to `true`
so the command inherits the prepared environment. Use the enrolled runner's
configuration and supply the live grant and broker options for each claim
after the runner acknowledges the allocation version.

```bash
set -o pipefail
: "${GRANT_HALF_CORES:?}" "${ALLOCATION_VERSION:?}" "${BROKER_URL:?}" "${BROKER_BEARER_FILE:?}"
: "${RUNNER_ID:?}" "${INSTANCE_ID:?}" "${SUBJECT_ID:?}" "${ATTEMPT_JSON:?}"
agent-host work-container run --attempt "$ATTEMPT_JSON" --grant-half-cores "$GRANT_HALF_CORES" \
  --allocation-version "$ALLOCATION_VERSION" --acknowledged-version "$ALLOCATION_VERSION" \
  --broker-url "$BROKER_URL" --broker-bearer-file "$BROKER_BEARER_FILE" \
  --runner-id "$RUNNER_ID" --instance-id "$INSTANCE_ID" --subject-id "$SUBJECT_ID" |
  sed -n '/^{/,$p' |
  jq '{outcome,exitCode,exactSha,sourceLineage,shaVerified,seedVersion,cache,allocatedBytes,timings,cleanupVerified,rejectedMirrorGeneration}'
```

Compare `exactSha` and `sourceLineage` with the attempt JSON, and check
`shaVerified` and `cleanupVerified` on both successful attempts.
A verification command that returns 88 produces `outcome: "failed"` with
`exitCode: 88`. A `preparation-failed` outcome records a preparation failure
before verification started.

NuGet reads an exact-input seed as a fallback folder and writes missing
packages to its private global-packages directory. npm and Playwright use
reflinks when supported. For those caches, `cow-unavailable` means the attempt
restored into an empty private directory. A `hit` indicates a seed was bound. Playwright uses the attempt's browser directory, disables shared
browser garbage collection, and installs the Chromium revisions required by
the installed Playwright package. Builds, installed project dependencies and
browser writes stay in the attempt volume. The byte counts use filesystem
block accounting, which can attribute shared reflink extents to both trees.
The checkout sample precedes preparation, and the prepared and dependency
cache samples follow it.

If a receipt reports `rejectedMirrorGeneration`, withdraw that generation
using the name from the receipt. Keep the generation directory at its original
path while any attempt can still reference the seed version. Publish a new
validated generation or allow the container to fetch privately. Drain attempts
before removing retired versions and their generations.

```bash
: "${REJECTED_GENERATION:?}"
volume="agent-seed-repo-$REPOSITORY_KEY-v$RUNNER_WORK_CONTAINER_CACHE_VERSION"
mountpoint=$(sudo docker volume inspect --format '{{.Mountpoint}}' "$volume")
sudo bash scripts/work-container-seed.sh quarantine "$mountpoint" "$REJECTED_GENERATION"
```

#### Daemon checkout canary for one coding claim

After AGT-4106, AGT-4107, AGT-4113 and AGT-4147 are integrated and the selected
host has passed launcher and work-zone validation, use one test task with a
registered private GitHub repository. The coding daemon must be enrolled with
Task Server, have its server allocation applied and have platform Git access
to prepare and publish for that same registered repository. The input commit
must be fetchable from GitHub or present in the approved Git seed. Give the
test card a fresh published base and hold it until the host is ready. The
isolated checkout runs project preparation and a fixed verification command.
The coding CLI uses the host's existing preparation path. The platform publishes the
coding result through its existing fenced result handoff.

Set `RUNNER_WORK_CONTAINER_GIT_READ_TASK` in the daemon environment or pass
`agent-host --poll --work-container-git-read-task PILOT-1` with the enrolled
daemon's usual connection options and the canary settings below. The task key
matches case-insensitively after a normal claim. The selector leaves the claim
queue unchanged. A matching task fails preparation if the canary cannot run or
verify the checkout and credential cleanup. Leave the selector unset to skip
the check on all claims.

On the Task Server, finish the provisioning above and enable issuance in a
named override. Apply the restart during the approved maintenance window.

```sh
sudo systemctl edit --drop-in=80-attempt-git-read.conf agent-task-server.service
# Enter the following in the editor, then save.
# [Service]
# Environment=TaskServer__AttemptCredentialCanaryEnabled=true
sudo systemctl restart agent-task-server.service
```

On a standalone coding host, apply a separate override. Replace `PILOT-1`
with the test task key. For the host supervisor, set the same variables in the
coding role's configured environment file and restart `agent-host.service`
after draining. Use the network name covered by the applied work-zone policy
if it differs from `agent-work`.

```sh
sudo test -S /run/agent-work-launcher.sock
sudo systemctl edit --drop-in=80-attempt-git-read.conf agent-host.service
# Enter the following in the editor, then save.
# [Service]
# Environment=RUNNER_WORK_CONTAINER_MODE=canary
# Environment=RUNNER_WORK_CONTAINER_NETWORK=agent-work
# Environment=RUNNER_WORK_CONTAINER_LAUNCHER=/run/agent-work-launcher.sock
# Environment=RUNNER_WORK_CONTAINER_GIT_READ_TASK=PILOT-1
sudo systemctl restart agent-host.service
sudo journalctl -u agent-host.service --since "10 minutes ago" --no-pager
```

Queue the selected card for the enrolled coding host once registration and
capacity are ready. After it runs, match the attempt and fence from the daemon
log to the JSON below. The default location is
`$RUNNER_STATE_DIR/work-containers/receipts`. A running claim may complete
before its token needs a refresh.

```sh
printf 'Path to the selected attempt receipt: '
IFS= read -r receipt
jq -e '
  select(.outcome == "succeeded" and .shaVerified and .cleanupVerified
         and .secretDeletionStatus == "container-tmpfs-removed")
  | {attemptId, fence, exactSha, credentialIssuanceId, credentialRefreshCount,
     credentialRevocationStatus, secretDeletionStatus}
' "$receipt"
```

After the pilot drains, remove only the overrides created for it and reload
both services on their respective hosts. For a supervised role configured
through its role file, remove the canary variables there and restore any
previous values before restarting the host service.

```sh
# Coding host
sudo rm /etc/systemd/system/agent-host.service.d/80-attempt-git-read.conf
sudo systemctl daemon-reload
sudo systemctl restart agent-host.service

# Task Server
sudo rm /etc/systemd/system/agent-task-server.service.d/80-attempt-git-read.conf
sudo systemctl daemon-reload
sudo systemctl restart agent-task-server.service
```

Install a released role image manifest, or roll it back, with:

```sh
agent-host work-container image-promote --manifest /etc/agent-host/work-container-images.json \
  --role all --image ghcr.io/agent-orc/agent-work@sha256:<digest> --release <version>
agent-host work-container image-rollback --manifest /etc/agent-host/work-container-images.json --role all
```

Every release attaches `work-container-images.json`. Tags are rejected and the
previous digest stays available for rollback.

### Verify a container handoff on an admitted pilot

After the hardened launcher and the role's claimed container path are admitted,
use one disposable pilot attempt. Run these commands on the pilot host while
the attempt is running:

```sh
agent-host host-agent inventory /etc/agent-runner/host-agent.json
sudo systemctl restart agent-host.service
agent-host host-agent inventory /etc/agent-runner/host-agent.json
sudo journalctl -u agent-host.service -n 150 --no-pager
```

Compare the attempt ID, lease ID, fence and authority epoch before and after the
restart. The role renews the exact lease before following the existing
container. Check for one worker invocation and one accepted result. An exited
container can still export under the renewed lease. An interrupted launch or
missing result follows the role's lost-attempt path. The launcher removes the
fenced attempt's resources and releases its reservation after cleanup is
verified. Coding broker receipts track credential revocation and deletion.

To verify a full drain after the restart proof, run this while another pilot
attempt is active:

```sh
agent-host host-agent drain-role /etc/agent-runner/host-agent.json coding
agent-host host-agent inventory /etc/agent-runner/host-agent.json
```

The role stops taking claims when the barrier is set. Its in-flight attempts
keep renewing and can report and clean up before the drain acknowledges zero
and disables the role. Use `review` in the drain command for a review pilot.
When the pilot is ready to accept new claims again, use
`agent-host host-agent enable-role /etc/agent-runner/host-agent.json coding`
or the same command with `review`.

The manual host-wide sweep is available for operator recovery. Verify that every
live reservation is represented by current Task Server authority before supplying
the inventory. A role daemon uses its own confirmed attempt when it reconciles
on restart.

```sh
agent-host work-container reconcile --host <host-id> \
  --inventory /var/lib/agent-host/host-agent/attempt-inventory.json
```

The sweep flushes orphan logs before removal and never starts a container.
The runtime uses `--restart no` for attempt containers.
To roll back to the process executor, set the mode to `off` or `shadow` and
run `reconcile` once with an empty inventory after the last canary attempt.

#### Measure the current launcher in a disposable pilot

Run this proof after AGT-4106, AGT-4107, AGT-4113 and AGT-4147 are integrated
and proven. Use an operator-authorized disposable Linux guest on the pilot
machine. Provision it with the current approved `agent-host` release, its
launcher socket and daemon capability, the applied `agent-work` zone, and
rootful Docker with a fresh data root and content store. Keep the guest
unenrolled and its storage separate from production. An empty image listing
alone does not establish that the layer store is fresh. Start with a new
store and leave image pulls and builds to the proof.

Give the guest at least four online vCPUs so the launcher can reserve two for
the system. Allow at least 8 GiB for the two-CPU attempt and another 4 GiB
available for the launcher's memory floor. Cap the entire guest at two
CPU-equivalents so the Docker daemon, launcher, seed publication and process
baseline share the same upper bound. On a libvirt host an operator can apply
and record that cap for a running disposable guest named `work-container-pilot`:

```bash
sudo virsh schedinfo work-container-pilot --live --set global_period=100000 --set global_quota=200000
sudo virsh schedinfo work-container-pilot --live
```

In the guest, set and verify the launcher's work slice limit before running
the proof. The wrapper checks the slice's `cpu.max` and measures the limit
again in the two empty containers.

```bash
sudo systemctl set-property --runtime agent-work.slice CPUQuota=200%
sudo cat /sys/fs/cgroup/agent.slice/agent-work.slice/cpu.max
```

In the guest's root-controlled launcher release manifest
(`/etc/agent-host/work-container-release.json`), use the current registry
digest for the gate role and list the exact immutable bare source under
`sources`. Use a bare repository containing the project SHA to measure.
Provide trusted, nonempty `npm/`, `nuget/` and `playwright/` seed directories
built for that SHA in a private environment, with regular files and
directories. Use a Docker volume filesystem with reflink support for npm and
Playwright. Configure registry read access for the operator and launcher,
and install `skopeo` and `jq` in the guest. The approved work zone must allow
the project's cold dependency restore.

From the matching release checkout in the disposable guest, run the proof
with a new report directory. Set `PILOT_SHA` to the exact commit to measure,
`PILOT_SOURCE` to the approved bare repository, and `PILOT_WARM_CACHE` to the
private prepared cache directory.

```bash
sudo bash scripts/work-container-proof.sh --isolated-two-cpu-vm \
  /var/tmp/work-container-pilot "${PILOT_SOURCE:?}" "${PILOT_SHA:?}" "${PILOT_WARM_CACHE:?}"
```

The wrapper takes the pin from the launcher release and never builds an image
or prunes a store. It publishes only pilot-keyed seed volumes. Keep the whole
report directory with the hypervisor quota receipt. Use `pilot-result.json`
for the final status, including cleanup, and `proof.md` for the measurement and
threshold summary. `image-size.json` pairs the compressed layer descriptor
bytes for the selected platform with Docker's reported local image size.
Registry manifests, runtime inventory, launcher checksums and operator
command arguments are under `raw/`. `runtime-timings.json` records pull,
create and start round trips through the launcher. `state/logs/` retains
timestamped entry, Git and .NET output. The empty samples use a one-second
idle hold before reading cgroup v2 `memory.current`, then time
`git --version` and `dotnet --info`. Checkout samples time
`git status --short` and `dotnet --info`. Cold and warm preparation refer
to the pilot repository and package seeds. The guest page cache is left alone.
`proof.json` records warm-minus-cold timing and allocated-byte deltas.
The process baseline's in-guest cgroup label describes its local cgroup.
Use the hypervisor receipt to verify the guest-wide bound.

The default proof compares 100 serial attempts per executor with a two-CPU
grant. Both executors hash the tracked checkout and run the same fixed shell
loop. The preparation samples cover the real dependency restore. The first
container gate attempt uses the cold cache key and later attempts use the
warm seeds. `WorkContainerRolloutThreshold` requires all of the following.

- Verified cleanup for every attempt with zero residue.
- Denial of every over-budget launch before runtime mutation.
- Zero resurrected attempts.
- Warm grant-to-first-command within 3 s (p50) and 5 s (p90) above the process executor.
- Gate wall time within 1.10x (p50) and 1.20x (p90) of the process executor.
- Cold repository materialization within 1.5x (p50) of the process executor.
- A cold image pull within 180 s and a warm cache hit rate of at least 95%.

The proof also checks the exact-SHA refusal and exercises restart
reconciliation with fenced, exited and current attempts, then revokes the
remaining lease. The fixture leaves the launcher in its real persisted
state and calls the restart reconciliation path without restarting a service.

The wrapper exits nonzero on NO-GO, keeps partial evidence, and reconciles
with empty authority for the pilot identity before removing its seed volumes.
Keep the guest isolated if cleanup fails and retire it after collecting the
report. For the libvirt guest above, stop it with
`sudo virsh shutdown work-container-pilot`. The guest proof leaves host
admission and host rollout verdicts alone.
Review a GO before authorizing a separate one-claim canary. If that claim
fails, drain its role with `host-agent drain-role`, confirm zero in-flight
claims, restore the previous admission and process executor mode, and
reconcile the pilot lease before retrying.

The first proof ran on the central run host on 28 October 2026: 100 attempts per
executor, parallelism 4, grant 3 half-cores, Docker 29 with the containerd
snapshotter. All 100 container attempts succeeded with verified cleanup and no
residue. Three over-budget launches were denied before any runtime call, the
exact-SHA guard stopped before the work command, and reconciliation started
nothing. Container p50/p90 were 2959/4382 ms from warm grant to first command,
3134/3380 ms for cold materialization, and 870/993 ms of gate wall time. The
process baseline ran inside the proving worker's own 1.41-core cgroup and was
noisy; its gate p50 was 3500 ms in one run and 8397 ms in the next. Treat it
as an upper bound, not as a container speedup. The verdict is no-go only
because the role image layers were already local, so the cold pull is
unproven. Record a cold pull on a fresh canary host before widening.

#### Per-attempt containment by default (SM-11)

Security-model decision SM-D6 option H2: on Linux the work-container executor
is the default after its canary. The steps below apply to every host that
runs agents.

1. **Leave the runtime group, install the launcher.** As root, run
   `scripts/harden-agent-runner-host.sh --apply`. It removes the service
   account from `sudo`, `docker` and `podman`, installs
   `/usr/local/sbin/agent-work-launcher` (root-owned, mode 0755), creates
   `/etc/agent-host/work-container-launcher.env` from
   [`work-container-launcher.env.example`](../../../deploy/agent-host/work-container-launcher.env.example)
   if it is absent, installs and enables
   [`agent-work-launcher.socket`](../../../deploy/agent-host/systemd/agent-work-launcher.socket)
   with the service group as `SocketGroup`, and verifies that sudo grants no
   direct `docker` or `podman`. If the host agent runs under another account
   than the hardened service user, set `SocketGroup` to that account's group.
   End existing login sessions; they keep their old groups.
2. **Apply the work-zone egress policy** with `agent-host zone-policy apply
   --execute` and its timer, as in
   [Zone network policy](zone-network-policy.md#install-on-a-docker-host).
   The launcher reads `ZONE_POLICY_STATE` from its configuration and refuses
   every work container while that state is missing, failed, stale or from an
   earlier boot.
3. **Install the role image manifest** (`image-promote`, above).
4. **Qualify the launcher and scope the canary.** Run the disposable pilot
   proof above and retain the result for the admission decision. Its report
   is evidence for one separately authorized claim. Contained mode still
   requires a host-local `rollout-verdict.json` with a passing acceptance
   verdict before it becomes the default.
5. **Check and probe.**

   ```sh
   agent-host work-container check
   agent-host work-container probe --host <host-id> --repository-key <key> \
     --source <bare.git or https URL> --sha <exact-sha> --report <dir> \
     --forbidden-paths <runner credential file>,<provider login dirs>,<another project's checkout> \
     --blocked-addresses <address outside the allowlist>:443
   ```

   `check` prints the decision per role and exits 1 when any role is
   refused. `probe` runs one attempt through the executor and exits 0 only
   when the container saw none of the paths, no runtime socket, no
   secret-shaped variable and no other repository mirror, could not connect
   to the blocked addresses, ran as an attempt UID, and was cleaned up. Use
   a reserved IPv4 documentation address for the blocked
   probe. Keep `containment-probe.json` with the host's evidence.
   `scripts/work-container-containment-probe.sh <report-dir> <host-id>
   <paths> <addresses>` wraps both commands for a checkout of this repository.

After the verdict, the daemons require their `attempt-containment`
capability. When it reads `unavailable`, the Environment view shows the reason
(`runtime-group-member`, `launcher-missing`, `role-image-unpinned`,
`zone-policy-unavailable` or `network-outside-work-zone`) and the host claims
no coding or review work until it is fixed. To roll back, set
`RUNNER_WORK_CONTAINER_MODE=off`; removing `rollout-verdict.json` returns the
host to the pre-canary process executor.

Each attempt uses a dedicated UID and read-only per-repository seeds named
`agent-seed-<kind>-<repository>-v<n>`. Drain older attempts before removing
their legacy `agent-cache-*` volumes.
Detached Claude and Codex sessions keep the process executor until provider
attempt tokens exist; see the
[security overview](../security/overview.md#per-attempt-containment-sm-11).

#### Claimed gate migration (DP-S4)

DP-S4 uses Dossier decisions D4 option A and D5 option A. Merge, promotion
and batch verification gates become claimable gate subjects at the Task
Server; the SSH bridge stays the default until an operator switches it. All
switches are off by default:

| Setting | Default | Effect |
|---|---|---|
| `RemoteGate:Transport` (monolith) | `bridge` | `canary` claims merge and promotion gates for `RemoteGate:ClaimedCanaryProjects`; `claimed` claims every verification gate once `RemoteGate:ClaimedCanaryRequiredPasses` (default 1) passes are recorded, and keeps the bridge for other projects until then. A non-bridge value needs `TaskServer:BaseUrl`. |
| `BatchGate:Execution` (monolith) | `bridge` | `claimed` now also works with a remote Task Server: the subject declares the `batch` kind, so member task and run IDs stay monolith references. |
| `TaskServer:GateAdmissionMode` (Task Server) | `slot` | `canary` reserves a host grant on `TaskServer:GateGrantCanaryHostIds`; `grant` does so on every host. A grant takes one slot of the host's versioned runtime-capacity allocation, shared with coding leases, and records `GateGrantHalfCores` (default 2). |
| `TaskServer:GateBundleMaxBytes` (Task Server) | 1 GiB | Upload ceiling of `POST /api/v1/gates/bundles/{sha256}`. |

Roll the gate host and Task Server forward before the monolith switch. A
verification report must carry the host proof (plan digest, policy digest,
HEAD, bundle digest and size), so an older gate daemon cannot pass a claimed
merge, promotion or batch gate. Enable a grant canary on one gate host, then
set `RemoteGate:Transport=canary` for one project. Confirm in the monolith log
that `gate_transport_selected ... route=Claimed` appears, that the Task Server
shows one claim per subject, and that the integration receipt has the same
evidence fields as a bridge receipt. A switch never cancels an SSH invocation
already in flight; it drains on the bridge. `bridge_retirement_ready=true`
in that log line means the mode is `claimed`, a canary has passed, and no SSH
invocation is in flight. Retire the bridge default only after that. To roll
back, set `RemoteGate:Transport=bridge`. A claimed subject already waiting
finishes under its lease or is cancelled with its caller, which makes the
attempt terminal and returns its grant.

**Drain the Review Executor; never restart it while slots are busy.** A review
holds thirty to sixty minutes of gate work in a detached worker. Stopping the
daemon on top of it can cost that work and put the card back in the queue.
Systemd therefore refuses every direct Review `stop` or `restart`. The deploy
helper is the only service-control path: it asks that exact daemon generation
to close claim admission, signals only the active daemon MainPID after its
request-id-matched acknowledgement, waits for it to stop, and starts a
replacement only when the requested operation is a replacement. `ExecStop`
cannot veto a stop after systemd has scheduled it, so the unconditional
`RefuseManualStop` guard protects direct commands while the helper supplies the
conditional busy-slot check and drain hint.

```bash
# Would a restart discard review work right now?
sudo -u agent /opt/agent-host/current/agent-host --restart-guard --role review \
  --state-dir /var/lib/agent-runner-review/state   # 0 safe, 3 refused

# Replace an idle Review daemon, or get the drain hint when slots are busy.
sudo /usr/local/sbin/agent-runner-deploy restart-review

# Busy host: stop claiming, finish the running reviews, then stop the role.
sudo /usr/local/sbin/agent-runner-deploy drain
```

`drain` writes `review-drain-requested.json` into the review `RUNNER_STATE_DIR`.
The daemon stops claiming on its next poll and writes the matching
`review-drain-acknowledged.json` only after any claim request already in flight
has returned and its accepted slot is durable. The command does not accept an
empty file census before this acknowledgement. It also refuses when any slot
record is unreadable, because an empty slot set cannot then be proved.

After acknowledgement, the daemon logs `review daemon draining`, finishes its
running reviews, and exits successfully with `review daemon drained` once both
its active set and the readable busy-slot census are empty. The Review-only
`Restart=on-failure` policy leaves the service stopped. The request remains in
place so an accidental start cannot resume claims; the next explicit
`agent-runner-deploy restart-review`, configuration replacement, or release
promotion clears the completed drain state only after the old daemon is gone,
then starts the new generation. The wait is bounded by
`RUNNER_DRAIN_TIMEOUT_SECONDS` (default one hour); a missing acknowledgement,
unreadable record, or unfinished slot exits 3 and leaves admission closed.

The non-force restart guard uses the same control records in `restart-guard`
mode. An idle daemon acknowledges after any in-flight claim has returned, then
remains alive and claim-free while the deploy helper signals it. A refusal or a
standalone diagnostic withdraws only its own request ID so the daemon can resume;
an accepted helper guard keeps admission closed through old-MainPID exit. This
also works while startup registration or capability advertisement is retrying:
an idle drain is acknowledged and stops locally without waiting for the Task
Server, while persisted busy slots remain available for later reconciliation.

A direct `systemctl restart agent-runner-review.service` is refused even when
the role is idle. A helper refusal prints the drain hint and does not signal the
unit. A root operator can explicitly bypass the busy-slot check while retaining
the SIGTERM handoff path:

```bash
sudo /usr/local/sbin/agent-runner-deploy restart-review --force
# For an already staged release:
sudo /usr/local/sbin/agent-runner-deploy --force
```

The first upgrade from a daemon that predates the host-local control protocol
is deliberately fail closed: the installed control binary or the still-running
old daemon cannot complete the `--restart-guard` admission barrier, so an
ordinary promotion is refused without signaling the daemon or flipping
`current`. For that one-time migration, retire or otherwise pause the Review identity at the Task Server, wait until Execution Hosts reports
zero active Review slots, run the root-only forced promotion, then revive the
identity. Do not use `--force` while the old identity can still claim work.

The guard also covers `agent-runner-deploy config review RUNNER_MAX_PARALLELISM
<n>` and release promotion, because those paths replace the Review daemon too.
For an active unit, the helper reads the effective `RUNNER_STATE_DIR` from that
MainPID's `/proc/<pid>/environ`. Because `Type=simple` can expose the MainPID
before `ExecStart` has replaced the forked child, it waits up to five seconds
for the value, rechecking the MainPID, and fails closed if it remains absent.
Release promotion runs the already installed `agent-host` control binary as
`agent`, with a cleared environment, for the guard. The staged candidate is used
only for the service-user `--version` smoke check after provenance verification.
An installed control binary that predates the guard protocol fails closed; use
the one-time migration above rather than running staged code as root.
Onboarding and the native installer apply the same admission barrier before
signaling an existing Review daemon; only a genuinely inactive first install
skips it.
The service account's
sudoers policy deliberately does **not** allow `--force`: automation drains, and
only a human operator overrides.

A daemon replaced through the helper keeps its leases alive across the restart
window. Before Coding exits, each occupied slot stops its daemon-side heartbeat,
sends one final fenced renewal with `RUNNER_HANDOFF_LEASE_TTL_SECONDS` (default
300, clamped by the Task Server), persists the returned expiry, and logs
`coding handoff lease extended` followed by `coding daemon handoff`. The daemon
waits for all occupied slots to reach that boundary before logging `daemon drain
complete`. The detached worker keeps its PID and output files throughout this
handoff. The replacement's startup deadline watcher reads the later of the
persisted slot and lease-authority deadlines, then reattaches the same worker
before admitting a replacement claim.

Coding startup emits exactly one `coding-slot-reconciliation scope=startup`
line for every persisted slot. `outcome=reattached` means the PID/start-time/cwd
proof or atomic terminal result was accepted and the slot remains occupied.
`outcome=purged` includes the process-proof reason and means the dead attempt was
released before its durable slot was removed. `outcome=retained
reason=release-failed` is fail-closed and requires Task Server connectivity to
recover. A failed outgoing handoff renewal also leaves the worker and prior
deadline intact; the replacement may adopt only within that remaining authority
window.

Review uses the same handoff TTL. Before it hands off a worker, the outgoing
instance sends one final renewal and logs `review handoff lease extended`. The
replacement instance renews with exactly that persisted authority **before** its
first heartbeat and logs `review adoption lease verified`. If the Task Server
refuses that verification, the replacement re-registers and, failing that,
takes the attempt over under a higher fence (`review lease re-claimed ...
previousFence=N fence=N+1`), keeping the running worker and its workspace. Only
an attempt that is gone or was deliberately superseded ends as `review lease
authority lost`.

### Planned daemon restart and deploy

A planned Runner deploy uses the bounded Review drain rather than replacing a
busy role. On a hardened host, stage the complete application and invoke the
no-argument deploy helper as described in section 2. Drain the Review Executor
first, or the helper refuses. The helper records the previous release,
authenticates the staged snapshot against its independently installed publisher
approval, validates the dependency closure, runs the service-user boot smoke
check, atomically switches `/opt/agent-host/current`, starts the already-drained Review role, restarts Coding, waits for both
replacement processes, and watches for an immediate restart loop. It then runs
the [post-restart completion check](#post-restart-completion-check), which can
take up to ten minutes.

```bash
sudo /usr/local/sbin/agent-runner-deploy drain
sudo /usr/local/sbin/agent-runner-deploy
# Or, in one step, for a release that changes worker-side behaviour:
# sudo /usr/local/sbin/agent-runner-deploy --restart-review-drain
sudo journalctl -u agent-host --since '-2 minutes' \
  | grep -E 'planned shutdown|coding handoff lease extended|coding daemon handoff|coding-slot-reconciliation|persisted attempt accepted|recovered .* persisted slot|releasing dead persisted attempt'

sudo journalctl -u agent-runner-review --since '-2 minutes' \
  | grep -E 'planned shutdown|review daemon draining|review handoff lease extended|review daemon handoff|persisted review accepted|adopting persisted review|review adoption lease verified|review lease re-claimed|review adoption failed'
```

#### Post-restart completion check

A clean restart does not prove a working release. Stable 0.9.3 restarted
without a fault and then had every completion rejected with
`400 Session continuation evidence does not match the fenced attempt.` for
almost two hours, while each rejected run was requeued and re-run (AGT-2985).
After every promotion the helper records the new Coding service invocation ID
after the restart checks finish, then watches that invocation's journal for up
to ten minutes. It limits journal evidence to the ten-minute deadline,
including when the check is rerun later. A
completion logged by the outgoing daemon during restart cannot satisfy the
check:

- The first `task '<key>' handed back to the local board: <outcome>` line
  passes the check. The runner logs it only after the Task Server accepted the
  completion, on the legacy and the v1 plane alike.
- An accepted completion also has to deliver its artifacts (AGT-3095). The
  helper takes the task key from that line and reads the same journal (the new
  invocation, up to the deadline). If the task has an
  `artifact-transfer outcome=ArtifactTransferFailed task=<key> ` line whose
  reason contains `-> 409` or `invalidState`, the Task Server refused the
  upload because the RunAttempt had already settled. Release 0.9.4 settled
  before uploading, so every coding run lost its result files and reviewers saw
  the result scaffold. The helper then prints the previous release and the
  rollback command, writes
  `action=verify-completions ... result=failed reason=artifacts-rejected`, and
  exits nonzero. `ArtifactTooLarge` partials, skipped-only partials, a task
  that transferred nothing, and heartbeat
  `lease lost; terminating CLI process group: InvalidState - RunAttempt is Completed ...`
  lines never fail the check. The heartbeat line also appears on a fixed
  release when the server settles during the completion call.
- If the window closes without one, the helper reports how many completions
  were rejected (`/completion -> 4xx`) or that none was attempted, prints the
  previous release and the rollback command, writes an
  `action=verify-completions ... result=failed` journal record, and exits
  nonzero. The new release stays active; the operator decides.

```text
agent-runner-deploy: release <new> is active, but no completion was accepted within 600s of its activation; 14 completion(s) were rejected
agent-runner-deploy: previous release: <previous>
agent-runner-deploy: rollback command: sudo sh -c 'ln -sfnT /opt/agent-host/releases/<previous> /opt/agent-host/current && /usr/local/sbin/agent-runner-deploy restart-review --force && systemctl restart agent-runner.service'
```

```text
agent-runner-deploy: release <new> is active and a completion was accepted, but 4 artifact upload(s) of that task were rejected with 409: [..] [agent-host] task 'AGT-2951' handed back to the local board: Done
```

Rejected completions or rejected artifact uploads mean the release is broken
for this fleet: run the printed command. The Task Server logs each refused
write as `runner-artifact-after-settlement taskKey=... attemptId=... runner=...
state=... terminalAt=...` and raises one `artifact-upload-after-settlement`
pipeline health alarm once a runner had writes refused for three distinct
RunAttempts within one hour (see the
[runner domain map](../../system/domains/runner.md)). "No completion was attempted" means the host had no finished work in
the window, so the release is unproven rather than broken. Rerun the check once
cards are flowing; it reads only the recorded Coding invocation's journal
through the original deadline and waits only for the rest of the window. A
completion after that deadline cannot make a later rerun pass:

```bash
sudo /usr/local/sbin/agent-runner-deploy verify-completions
```

On SIGTERM the old daemon stops making claims, leaves detached coding and review
workers running, flushes its already-atomic slot records, and exits. Coding
waits for `coding handoff lease extended` and `coding daemon handoff` for every
occupied slot before the final drain line. The replacement then reports one
`coding-slot-reconciliation` line per persisted slot before opening any freed
slot to claims. Confirm every expected live slot says `outcome=reattached`, the
same PID remains live, `recovered N persisted slot(s)` reserves its capacity,
and output after the restart reaches the task log. An `outcome=purged` line must
be followed by a Ready card and a later higher-fence claim; investigate its
recorded reason before treating the restart as successful. For a guarded Review
replacement, confirm `review daemon handoff` is followed by `persisted review
accepted`, `adopting persisted review`, and `review adoption lease verified`
under the same attempt and fence. A verified adoption whose fence moved
(`review lease re-claimed`) is also a success: the worker kept running and the
report lands under the new fence. A `review adoption failed` line must be
followed by an accepted `ExecutorRestarted` infrastructure report with explicit
loss extent and retry reason. Do not change either unit back to
`KillMode=control-group`. Retain every release referenced by a
daemon or detached worker; garbage collection is a separate, process-aware
operation. If post-restart observation fails, use the exact rollback one-liner
printed by the helper. Rollback switches `current` to the recorded previous
release, restarts Coding, and signals the Review MainPID for replacement. It
never copies old files over the active release.

This procedure covers a planned daemon binary restart, not a machine reboot,
power loss, Task Server authority restart, or forced `SIGKILL`. Those cases
still use the existing fenced containment and `process-unknown` recovery
contracts.

### Which release grades an adopted review

A detached review worker deliberately outlives the daemon that launched it, so
after a replacement the adopted attempts keep running the **previous** release
until they end. The AGT-2863 evidence is the 17.09.2026 host: the worker-side
`TmpMountTornDown` fix and the AGT-2858 temp-residue change reached only the
attempts claimed after the restart, and nothing on the card said so. An adopted
worker is still never killed for a release mismatch; AGT-2753's rule that a
restart must not discard gate work outranks release uniformity.

**Mode 1, adopt and report (default).** The replacement finishes every adopted
attempt and keeps claiming beside it. Each adopted attempt whose worker build
differs from the daemon's produces exactly one journal line:

```
adopting persisted review attempt=review_e069ff44 fence=2 pid=3831614 phase=handed-off \
  worker-release=20260917T1010Z-v0.5.0-tmpguard-fcdb68b24 \
  daemon-release=20260917T1550Z-v0.6.0-551484dca
review worker release superseded attempt=review_e069ff44 \
  graded by release 20260917T1010Z-v0.5.0-tmpguard-fcdb68b24, current 20260917T1550Z-v0.6.0-551484dca \
  worker-binary=/opt/agent-host/releases/20260917T1010Z-v0.5.0-tmpguard-fcdb68b24/agent-host; \
  the adopted attempt finishes on its own release
```

The same fact reaches the operator without shell access. The grade file
`remote-review-grade-<attempt>.md` names `Worker release`, `Worker binary`, and
`Daemon release` in its *Immutable subject proof* block, and the card timeline
carries one `Remote review graded by release <old>, current <new>` entry. A
report whose worker release equals the daemon release states the build and adds
no notice; an attempt adopted from a daemon that predates this provenance reads
`unknown` and produces no notice, because a mismatch cannot be proved.

**Mode 2, release drain (opt-in).** When the release changes behaviour that
lives in the worker, an operator can ask for no mixed releases at all:

```bash
# Drain Review, then promote the staged release. The promote step is unchanged;
# only the bounded drain is added in front of it.
sudo /usr/local/sbin/agent-runner-deploy --restart-review-drain
```

This is the existing `agent-runner-deploy drain` followed by the ordinary
promotion, so it inherits the drain's acknowledgement protocol, its
`RUNNER_DRAIN_TIMEOUT_SECONDS` bound (default one hour), and its fail-closed
refusals. An already stopped Review role has nothing to drain and is promoted
directly. The service account may run this form; `--force` remains root-only.

The wait can also be asked of a daemon that has **already** adopted a
superseded worker, for instance after an unplanned restart. Set
`RUNNER_REVIEW_RELEASE_DRAIN=1` in the Review role environment
(`/etc/agent-runner/runner-review.env`) or pass `--review-release-drain 1`. That
daemon still adopts and finishes every persisted attempt, but holds claim
admission while any of them runs a superseded build:

```
review slot admission closed: release drain: 1 adopted attempt(s) still run \
  release 20260917T1010Z-v0.5.0-tmpguard-fcdb68b24; claims resume when they finish
review slot admission reopened: load/core 0.42 is below 1.50
```

Active slots are never cancelled by this decision, exactly like the load gate.
Leave the knob unset for the default behaviour, which keeps today's throughput.

## 5. Run one task end-to-end for diagnostics

1. On the **local board**, assign the ready task to project **`example-runner`**
   (the project the remote runner serves) and note its task key.
2. On the **runner host**:

   ```bash
   export RUNNER_SERVER_URL=http://<studio-host>:5030
   export RUNNER_GIT_REMOTE=<origin>
   export RUNNER_BRANCH=task/<the-task-branch>     # optional; falls back to base
   /opt/agent-host/current/agent-host <TASK-KEY>
   ```

The runner then, in order: **preflights connectivity** (probes `/healthz`, so a
dropped tunnel is reported cleanly *before* any lease or CLI work), **registers
its client identity** (see below), acquires the fenced lease, starts
heartbeating, checks out the branch from origin, fetches `prompt.md` over the
API, spawns the CLI in the working tree, journals and ships stdout/stderr,
snapshots `results/` under attempt evidence, secures the exact result on an immutable
remote ref, obtains the durable Task Server acknowledgement, removes the
worktree, transfers bounded artifacts and any partial-transfer receipt while
the lease is still active, posts the idempotent fenced completion, and releases
the lease.
Exit code `0` means a clean handoff; `1` a
blocked/needs-input outcome; `2` lease not granted; `3` lease lost mid-run; `4`
the task server was unreachable or rejected a call.

For unattended operation, run `agent-host --health-check` as a readiness probe
(exit `0` reachable, `4` not) before assigning a task, and keep the tunnel up as
a service. Both are covered in
[remote-runner-persistent-connection.md](./remote-runner-persistent-connection.md).

### Durable result handoff and artifacts

Result evidence is uploaded one file per request after the runner has pushed
the delivery ref and the Task Server has acknowledged that delivery, but before
the RunAttempt is settled. The Task Server advertises the request, file, and
total byte limits. The default per-file cap is 8 MiB; the request cap remains
25 MiB. Playwright `trace.zip` files and videos are withheld even when smaller
than the cap. Screenshots and reports within budget are transported. The
artifact manifest records each withheld file's `results/` path, byte size,
SHA-256 digest, and reason. The runner keeps those files under
`<RUNNER_WORKDIR>/evidence/<task-key>/<attempt-id>/results/` on the host, where
a later attempt cannot clear them.
`results/deliverables.md` lists them for the reviewer. A partial artifact
transfer is a typed card fact with retry details and does not block code
delivery. Transient file uploads are retried three times. If the host crashes
before settlement, durable recovery replays from the attempt evidence copy.
If an upload or its partial-transfer report still fails, the outbox retains
`artifact-replay` after completion. Later recovery sends any persisted report
and retries the bounded files with the original exact runner, lease, and fence.
The same artifact idempotency keys prevent duplicate storage, and a newer
fence denies stale replay. If the host stopped after the server accepted the
completion but before the local acknowledgement, the next recovery replays that
completion under the same fence and settles the outbox as `completed`. The
worker is not rerun.

While completion is being retried, the runner reports its persisted terminal
attempt in the active task set even though the coding process has exited. This
keeps lease-grace recovery from treating a finished worker as a dead worker.

When a stopped or lost worker needs salvage, the runner publishes its work
under `agent-studio/salvage/<runner-id>/<task-key>/<attempt-id>/fence-<n>/<sha>`
before releasing the lease. The release names both the salvage branch and
commit. Operators can fetch that ref to inspect or continue the exact attempt.

The runner never removes a checkout that contains work available only on the
host. This rule applies to success, missing terminal sentinels, failure,
cancellation, timeout, graceful systemd shutdown, and debris recovered when the
next process starts:

1. Inspect `git status` in the task worktree.
2. Commit dirty and untracked files as `<TASK-KEY>: <card title>` (about 72
   characters, cut at a word boundary), or `<TASK-KEY>: salvaged work (outcome <X>)`
   when the title is unavailable. The subject drops every task-key-shaped token
   of the title, because the server's attribution guard rejects a delivery
   range whose commit subject names another card (AGT-3717); the full title
   stays in a `Card:` line of the body. The body says the runner committed
   changes the agent left uncommitted. The commit carries `Agent-Studio-Task`,
   `Agent-Studio-Run`, `Agent-Studio-Salvage: teardown`, and
   `Agent-Studio-Outcome` trailers. Earlier commits with the
   `wip(runner): salvage before teardown` subject remain valid history.
3. Preserve the moving salvage ref at `runner/<runner-id>/<task-key>` using only
   a normal create or fast-forward push.
4. Publish the exact result to
   `refs/heads/agent-studio/results/<run-attempt-id>/<result-sha>` and verify that ref.
5. Send the immutable result envelope. It binds repository ID, source
   RunAttempt ID, base SHA, result SHA, immutable ref, artifact-manifest digest,
   and applicable submodule or LFS identities.
6. Persist the matching Task Server acknowledgement locally.
7. Remove the linked worktree only after that acknowledgement. A local commit
   or the moving salvage branch alone is not sufficient.

If upload, push, the connection, the runner process, or the Task Server fails,
the daemon replays the original monotonic outbox only after authority has been
reconciled and before claiming new work. Idempotency keys make a lost response
safe. A transfer failure is retried without starting the coding CLI and without
consuming coding or completion budget. `transfer-recovery` means the host still
owns recoverable transfer work.

Operators can inspect durable server projections without reading host files:

```bash
curl -sS https://tasks.example.com/api/v1/management/status
curl -sS https://tasks.example.com/api/v1/management/outboxes
curl -sS https://tasks.example.com/api/v1/runs/<run-id>/result-handoff \
  -H 'X-Task-Protocol-Version: 2'
```

The status projection includes total backlog, oldest unacknowledged sequence,
and counts by final handoff state. Each outbox row includes its RunAttempt.
Result envelopes are retained through task completion and for at least
`TaskServer:ResultRetentionDays` afterward, default 30 days. The Task Server
runs the result-ref GC sweep immediately after startup and every
`TaskServer:ResultRefGcSweepMinutes` afterward, default six hours. Each pass is
bounded by `TaskServer:ResultRefGcBatchSize`, default 50. The sweep deletes an
immutable ref only when all of these facts hold:

- the retention deadline passed;
- the card is accepted in `6-completed` or `7-archive`;
- the matching review produced a terminal `Pass` or `ProductFailure` report
  and has no queued, leased, or process-unknown retry;
- a newer result-bearing RunAttempt exists for the card, so the source attempt
  is no longer the current review subject; and
- the ref exactly matches
  `refs/heads/agent-studio/results/<run-attempt-id>/<result-sha>`.

The newest result-bearing RunAttempt is retained even for an accepted or
archived card. This keeps current review and integration recovery
materializable. A missing
repository URL, a malformed ref, a Git error, or an unavailable credential
spares the ref. The Task Server service account therefore needs permission to
delete only the `refs/heads/agent-studio/results/**` namespace on each
registered origin. Repository URLs are never written to the sweep log. Every
pass emits one structured `result-ref-gc` line per deleted, spared, or failed
ref plus a summary, and successful deletion is persisted in the GC ledger.
Set `TaskServer:ResultRefGcEnabled=false` to pause remote deletion while
retention and safety facts continue to accumulate.

On a later pickup, the retained local tip and the existing canonical salvage
ref are compared by ancestry. Local-ahead is published by normal fast-forward;
remote-ahead remains authoritative. If the tips diverge, the runner leaves the
canonical ref unchanged and publishes the retained local tip to the deterministic
collision ref
`runner/<runner-id>/<task-key>-collision-<local-sha>-<remote-sha>`. It verifies
both exact tips, then prepares the new checkout from the canonical SHA and starts
the CLI. Repeating the pickup reuses the same collision ref and creates no extra
history. No force push is used.

The result facts retain the salvage branch and commit. A divergent recovery also
records the collision ref, canonical and local SHAs, and the typed recovery
action. Each transfer pass makes three publish attempts. Exhaustion leaves the
worktree and both tips untouched, records `transfer-recovery`, and retries a
transfer pass with backoff. It does not complete, move, requeue, or launch a new
coding attempt. Do not delete that path manually. Restore origin access and let
the outbox converge.

### Local-profile client attribution

This section applies only to the loopback or protected-tunnel `local` profile.
For an internet-facing `networked` Task Server, open registration is disabled;
use the owner-authorized enrollment and `RUNNER_AUTH_TOKEN_FILE` flow in
[networked-task-server.md](./networked-task-server.md#enroll-a-runner). In
Studio, **Coding – read and push** grants repository write access and
**Review only – read** grants repository read access. The connected GitHub App
supplies the repository tokens. In both profiles, `X-Client-Id` is attribution
and never authentication.

The local-profile Task Server guards every mutation behind an `X-Client-Id` registration
boundary (`ClientIdentityMiddleware`): a POST from an id the server has never
seen is rejected `401 client-unknown`. Reads (prompt fetch) stay open, but the
lease, log, artifact, and completion writes do not. Product onboarding
sets `RUNNER_CLIENT_ID` to the existing host identity. Startup authenticates a
`GET /api/clients/{id}` with that header before its first write; an unknown or
retired id is a hard error, and the runner does not create a replacement. This
verification also refreshes `LastSeen` through the normal middleware path.

When `RUNNER_CLIENT_ID` is omitted for a manual/legacy install, the runner
self-registers before its first write: it POSTs `RUNNER_NAME` to
`/api/clients/register` (an open-path route) and adopts the server-assigned id.
Registration is idempotent on the name. A `401 client-unknown` therefore points
to a wrong configured id or a reverse proxy stripping `X-Client-Id`.

## 6. Acceptance walkthrough

The task passes RM-5 acceptance when, after the runner exits `0`:

- a successful sentinel has moved the card on the **local** board to
  `4-auto-review` with an `agent_run_finished` timeline entry sourced from
  `example-runner`, and no `external_completion` provenance;
- `logs/cli-output.log` on the server shows the remote CLI output; and
- the uploaded evidence is present under the task's `results/` folder and in the
  workspace evidence commit.

For the full Execution Hosts acceptance, also record the setup task id, the exact
Task Server URL/topology, `systemctl is-enabled` and `is-active`, provider-auth
badge states and probe details, and the runner client id from `GET /api/clients`. Its
`lastSeenAt` must become fresh after the daemon begins polling. Finally assign a
Ready probe task through the normal project execution setting and verify that
the remote host badge, fenced lease timeline, CLI log upload, result upload,
and runner completion all name the same runner. This is the AGT-1923 probe
mechanic; do not substitute the static frontend readiness fixture for this
proof.

## Troubleshooting

- **`identity-file-corrupt` or a runner identity that used to return `404`** -
  inspect the Execution Hosts diagnostic and the backend log for the exact file
  under `<TaskRepository>/identities/`. Restore that JSON file from a known-good
  backup or Git revision when one exists. For the local security profile, the
  bounded fallback is to re-register the original display name through the open
  registration route:

  ```bash
  curl -fsS -X POST "$RUNNER_SERVER_URL/api/clients/register" \
    -H 'Content-Type: application/json' \
    -d '{"displayName":"example-runner","kind":"service"}'
  ```

  Registration is idempotent on `displayName`; verify that the returned `id`
  matches `RUNNER_CLIENT_ID`. A restored file is picked up by the next targeted
  `GET /api/clients/{id}` or Clients-list reload, so the backend does not need a
  restart. Networked Task Servers keep open registration disabled; restore the
  server-owned identity or repeat the owner-authorized enrollment flow instead.
- **No task is claimed** - confirm the project's `executionRunner` exactly
  matches `RUNNER_NAME` or `RUNNER_ID`, `remoteExecutionEnabled` is true, and
  the card is pickup-eligible in `2-ready`. Also inspect the backend log for
  `remote-runner-project-skipped`: the project needs a network URL in its `repo`
  registry entry or an origin derivable from `RepositoryPath`. The local runner
  intentionally skips the same assigned project.
- **`lease not granted: Held` in one-task mode** - another runner already holds
  the task. The daemon claim path normally avoids this before launch.
- **`POST /api/runner/completion -> 400: Session continuation evidence does not
  match the fenced attempt.`** - the runner's continuation evidence names an
  attempt the server did not fence. Runner 0.9.3 built it from the slot's
  attempt id, which on the legacy plane was the lease id; every completion
  failed and was requeued. Roll the host back with the command the deploy
  helper printed (or to the last release before 0.9.3), then deploy 0.9.4 or
  later. The server-side check is correct; do not relax it.
- **`Stable checkout '<path>' has local changes and cannot be updated.` on the
  first claim of a project** - a runner up to 0.9.4 created the shared clone
  during the delivery preflight with `--no-checkout`, leaving an empty index.
  Remove `$RUNNER_WORKDIR/<project-id>/repo` while the host holds no claim for
  that project, or deploy a later release, whose preflight makes a full clone
  (AGT-2985).
- **`Project delivery preflight failed`** - read the full reason on both the
  Execution Hosts card and the project's Execution card. Run the printed failing
  Git operation on the host against the registered repository URL and confirm
  the named integration branch exists. Repair that repository's credential,
  branch, or registration, then choose **Re-Probe** on the host card or wait for
  the five-minute proof expiry. A fallback-repository warning is diagnostic and
  does not override a successful project delivery preflight.
- **`connection lost: cannot reach the task server ...` at startup** - the
  preflight `/healthz` probe failed, almost always a dropped reverse tunnel.
  Confirm with `agent-host --health-check`; if it also exits `4`, restart the
  tunnel service ([remote-runner-persistent-connection.md](./remote-runner-persistent-connection.md)).
  The runner refuses at preflight by design, so no half-started lease or CLI is
  left behind.
- **Execution Hosts shows `Task Server route unreachable`** - the
  `task-server:connectivity` advertisement is stale or explicitly unavailable.
  This is the board-visible transport alarm even when the host itself is still
  running, because a broken route cannot carry a fresh failure report through
  itself. For the Windows-to-Linux reverse-tunnel topology, inspect
  `GET /api/v1/management/links` and its `lastError`, then run the
  functional host-side curl from
  [Remote runner: persistent connection](./remote-runner-persistent-connection.md).
  Repair the route instead of restarting the review daemon.
- **`lease lost: StaleToken` mid-run** - a TTL takeover happened; the network was
  slow enough that heartbeats missed the window. Raise `RUNNER_TTL_SECONDS` /
  lower `RUNNER_HEARTBEAT_SECONDS`, or check the tunnel.
- **`Task '<key>' has no prompt.md`** - the task key did not resolve on the
  server, or the job folder has no prompt. Confirm the key against the board.
- **No output shipped** - the server rejects logs for an unknown task key; the
  console still shows the CLI output locally. Check `RUNNER_SERVER_URL` and the
  task key.
- **CLI exits immediately / protocol mismatch** - verify the installed CLI
  version and the matching provider-specific binary path. Invocation flags are
  owned by the pinned CodingAgentRunner version, not host configuration.
- **`outcome Unknown` after a substantive final reply** - first confirm the run
  log contains `remote-completion-protocol appended to task prompt`. Its absence
  means the host is running a pre-AGT-2148 runner build. If the line is present,
  inspect the final stdout event and verify that the agent emitted one canonical
  `[[TASK_*]]` token; Codex JSONL is supported directly and stdout is not tail
  truncated by the runner.
- **`401 client-unknown` on a lease/log/upload call** - the runner's
  `X-Client-Id` never reached the server, so it looks unregistered. The runner
  registers itself automatically, so this almost always means a reverse proxy or
  tunnel is dropping the `X-Client-Id` request header; forward it, or point
  `RUNNER_SERVER_URL` straight at the Studio.
- **`capability-advertisement registration=lost` after a backend restart** -
  the backend's compatibility registry was reset. The daemon now repeats its
  idempotent runner registration and retries the same capability generation.
  Repeated transport failures remain bounded by the request timeout and normal
  connectivity backoff.
- **`daemon-idle-watchdog status=fatal`** - a slot-free daemon did not start a
  claim poll within `RUNNER_IDLE_WATCHDOG_MINUTES`. It exits deliberately so
  the service failure-restart policy can replace a process whose main loop is
  no longer making progress.
- Identify the remote process by PID and check its command before sending
  a signal. A broad `pkill -f` or `pgrep -f` pattern can match the SSH shell
  that carries the command. Use an anchored pattern if needed. Copy with
  `scp` and compare the file size on both ends because a piped copy can leave
  an empty file.
- Keep uncommitted changes out of the server project checkout. The server
  can include a stopgap edit in a card's commit and leave its review plan
  with `PlanCommitUnavailable`. If an Owner-approved repair must keep a local
  edit, mark that path with `git update-index --skip-worktree` and restore
  ownership to the configured container service UID (AGT-4690).
- Leave `feature.manyFiles` and `index.skipHash` disabled on the workspace
  repository. Test index changes on a copy and compare
  `git ls-files | wc -l` before and after. Git 2.43 with split index once
  reported an empty index, which could have emptied the committed tree.

## Reading host telemetry

The runner samples the host every 30 seconds and piggybacks the sample on its existing Task Server claim poll. The Execution Hosts view keeps CPU, memory, Linux load averages, swap traffic, CPU steal time, I/O wait, core count, active runner slots, and the last locally observed Task Server connection state together. Use the 1h, 6h, 48h, and 14d controls to compare load with concurrency. For example, `6 active slots · load 6.4 of 12 cores` is direct evidence for whether the current slot limit leaves headroom.

Task Server reachability has two complementary signals. The telemetry snapshot
contains the daemon's local observation, failure start, consecutive failure
count, escalation time, last error, and last recovery. The
`task-server:connectivity` capability carries a three-minute freshness deadline.
Freshness is the load-bearing remote alarm: when the route is down, the Task
Server cannot receive another telemetry sample, so the last sample must not be
misread as proof that the route remains healthy. The host card marks the route
unreachable as soon as the connectivity capability expires.

Linux values come from `/proc/stat`, `/proc/loadavg`, `/proc/meminfo`, and `/proc/vmstat`. Windows runners report CPU and memory where the operating system exposes them without an additional agent; Linux-only fields remain empty. Raw 30-second samples are retained for 48 hours. Older samples are compacted into five-minute averages and retained for 14 days. The series is persisted below the workspace store in `telemetry/<client-id>.jsonl`, so a backend restart does not erase it. Each sample is appended as one JSON line; recording a sample does not read or rewrite the file. Compaction (five-minute averaging and expiry) rewrites the file on the first sample after a backend restart, then at most once per hour or when the file has doubled since the last compaction. Reads apply the same retention, so samples waiting for the next compaction are shown as already compacted. A series in the earlier `telemetry/<client-id>.json` array format stays readable and is converted by the first compaction.

The host card raises these sustained findings after at least three qualifying
samples. Up to two non-qualifying sample intervals are bridged so load that
flaps around a boundary remains one phase. The card shows at most one active
finding per kind. Completed phases are summarized per kind as an occurrence
count for the selected time window instead of appearing as individual badges.

- **VM throttled**: CPU steal time stays above 5 percent. On a virtual machine, this means the hypervisor is withholding scheduled CPU time.
- **Oversubscribed**: the one-minute load average stays above 1.5 times the
  reported core count and either CPU steal exceeds 5 percent or I/O wait exceeds
  10 percent. Review work is cgroup-capped and can remain runnable without
  displacing Coding, so high load alone is deliberately not treated as damage.
- **Memory pressure**: combined swap-in and swap-out traffic stays above 64 KiB/s. A single historical swap allocation without traffic does not trigger this finding.

Short spikes remain visible in the quiet history chart but do not create a badge. Check I/O wait alongside CPU when load is high: high load with low CPU and elevated I/O wait usually points to storage contention rather than missing cores.

Host telemetry also carries `memoryAvailableBytes`, `swapUsedBytes` and the
three pressure values `cpuPressureAvg10`, `memoryPressureAvg10` and
`ioPressureAvg10` (the `some avg10` percentages of `/proc/pressure`), so an
overload is visible before it tips (AGT-4234).

Coding claim admission uses the same one-minute load sample. New Coding claims
stop after load divided by logical CPU cores remains above
`RUNNER_CLAIM_MAX_LOAD_PER_CORE` (default `1.5`) for
`RUNNER_LOAD_GATE_SUSTAINED_SECONDS` (default `120`). Review admission checks a
fresh sample immediately before every claim and admits at most one new slot per
poll only while `Load1 < CpuCores * RUNNER_CLAIM_MAX_LOAD_PER_CORE`. Missing
Linux load evidence closes Review admission. Existing Coding and Review runs
continue. Every immutable ReviewPlan also limits `dotnet test` to two MSBuild
nodes and gives it a ten-minute per-test hang timeout. A fixed two-thread xUnit
cap was removed after Runner and backend A/B samples measured slower wall time;
collection parallelism remains the xUnit default pending per-suite and
host-admission evidence.
Review test commands also write TRX alongside verbose console output; the
runner retains compressed TRX and a compact per-class timing summary with the
review evidence.


### Codex read-only sandbox on review hosts

The Review Executor runs Codex aspects with the CLI's read-only sandbox.
At startup it uses the configured Codex executable to read a temporary
file under that sandbox. The startup probe makes no provider request.
Run the same check as the service user, inside the actual review container
for a container deployment:

```sh
probe_dir=$(mktemp -d)
(
  cd "$probe_dir" || exit 1
  printf '%s' codex-review-checkout-read > probe.txt
  timeout 20s codex -c 'sandbox_mode="read-only"' sandbox -- /bin/cat probe.txt
)
probe_exit=$?
rm -r -- "$probe_dir"
test "$probe_exit" -eq 0
```

If `codex sandbox --help` lists `linux` under Commands (as in Codex 0.100.0),
insert `linux` immediately after `sandbox` in the command above. The runner
checks the configured CLI's help to make the same choice automatically.

A working host prints `codex-review-checkout-read` and advertises
`review:codex-checkout-read` as ready. A permission failure is advertised
with its diagnostic. Codex routes that may inspect the delivery checkout
require the proof. This includes concept-fit, which reads the full Dossier
even when the prompt includes excerpts, visual review, which opens the
delivered screenshot files, and any other aspect that explicitly
declares `requiresCheckoutReads: true`. Ordinary aspects can still use Codex
when the probe fails. Checkout-reading aspects can fall back to an eligible
provider such as Claude within the configured model and review correctness rules.

If a review command reports a bubblewrap permission error, the executor
repeats this probe before reporting the host as unable to read the checkout.
The probe uses a runner-owned file because ordinary command output can
include the same error text.

[OpenAI's sandbox guidance](https://learn.chatgpt.com/docs/agent-approvals-security)
describes nested Linux sandbox requirements. Use the nested sandbox option.
For Docker on AppArmor hosts, derive a pair of profiles for the exact engine
version and review image. Test with a disposable copy of the review service,
using the same service UID, capability drops, mounts and network settings,
with no task-server or provider credentials. Use the harmless probe above
as its command. Record the base profile versions and the final diffs so they
can be reviewed and regenerated on engine or image upgrades.

1. **Copy the current profiles.** Record the engine version with
   `docker version --format '{{.Server.Version}}'` and identify the service's
   settings with `docker inspect --format '{{json .HostConfig.SecurityOpt}}' <container>`.
   Start from those profile sources. For Docker defaults, use the AppArmor
   template and seccomp JSON shipped with that engine release. For versions
   that vendor [Moby profiles](https://github.com/moby/profiles), use the
   revision pinned by the engine source. Render the AppArmor template with
   the engine's host-specific substitutions. For AppArmor ABI 3.0 on
   Ubuntu, the rendered header includes `abi <abi/3.0>,` and
   `#include <tunables/global>`, with `#include <abstractions/base>` inside
   the profile. Use the daemon's AppArmor label for its signal peer. Set
   the profile name and self-peer references to `studio-review-codex`.
   Keep the daemon's profile and defaults in place.
   [Docker AppArmor documentation](https://docs.docker.com/engine/security/apparmor/).
2. **Derive the AppArmor changes from the probe's audit records.** Start the
   disposable service with the copied profiles in enforce mode. After each
   probe, check `sudo journalctl -k --since '5 minutes ago' -g 'apparmor="DENIED"'`
   for records naming the test profile and the probe process. Where the ABI
   supports user namespace mediation and the denial is for namespace
   creation, add `userns,` to the copied profile. The Docker default has
   an explicit `deny mount,` rule. If it blocks bubblewrap, replace that
   blanket deny in the copy with allow rules limited to the mount operations,
   filesystem types, flags and paths in the probe's denials. Unlisted mounts
   remain denied. For example, for an audited proc mount at `/newroot/proc/`,
   use `mount fstype=proc -> /newroot/proc/,`. Use the actual path and
   options from your audit records. Reload the copy after each edit with
   `sudo apparmor_parser -r /etc/apparmor.d/studio-review-codex`.
3. **Derive the seccomp changes from the failed syscalls.** In the disposable
   service, trace the probe with
   `strace -f -e trace=clone,clone3,unshare,setns,mount,umount2,pivot_root`
   prefixed to the Codex command. Correlate failures with kernel audit
   records and the baseline seccomp rules. An `EPERM` alone can also come
   from AppArmor or a kernel capability check. For a confirmed seccomp
   denial, add a `SCMP_ACT_ALLOW` entry for that syscall and the observed
   scalar flags. For example, if `unshare(CLONE_NEWUSER)` is denied by the
   baseline, append the entry below to its `syscalls` array. Preserve its
   default action, other entries, architecture checks and the `clone3`
   fallback to `clone` where present. Limit mount operations by path in
   AppArmor, since seccomp cannot match pathname arguments.
   [Docker seccomp documentation](https://docs.docker.com/engine/security/seccomp/).

```json
{
  "names": ["unshare"],
  "action": "SCMP_ACT_ALLOW",
  "args": [{"index": 0, "value": 268435456, "op": "SCMP_CMP_EQ"}]
}
```

For `Failed RTM_NEWADDR`, check whether the audit log shows a denial of
`net_admin` during bubblewrap's loopback setup. Where the review profile
itself denies that capability, check whether it has an explicit
`deny capability net_admin,` rule. To allow the operation in the review
profile, remove that deny and add `capability net_admin,` only if the
profile has no existing capability allowance. AppArmor permits the use of
the capability, while the kernel grants it in the child user namespace,
which must own the new network namespace. Keep `NET_ADMIN` and `SYS_ADMIN`
out of the outer container's capabilities. If an inherited
filter or host policy still prohibits the nested sandbox, keep checkout-reading
reviews routed to an eligible host or provider. For native Linux review
services, apply the same audit-driven approach to the service's executable
profile and keep the service's other isolation settings in place.

Load the tested profile on the review host and have the operator merge the
[review Compose override](../../../deploy/compose/review/codex-read-only.yaml)
into the review service after draining claims. Use the actual service name
as the key under `services` in the override. Replace any earlier AppArmor
and seccomp entries for this service and retain its other security options. Set
`REVIEW_CODEX_APPARMOR_PROFILE=studio-review-codex` and
`REVIEW_CODEX_SECCOMP_PROFILE` to the absolute path of the derived JSON file
on the machine running Compose. Render the effective config with
`docker compose config` using both Compose files. Recreate the review service,
verify the named profile is in enforce mode with `sudo aa-status`, and rerun
the probe under the service UID before returning the host to review duty.
The daemon registers, runs the startup probe, and advertises the repaired
capability with its authority-issued probe token. A retry excluded from this
host can return at the next claim when the authority issued the token after
the checkout-read failure. Codex continues to
enforce read-only filesystem access and restricted command networking inside
the container, which retains its outer AppArmor and seccomp profiles,
non-root user, mounts, network restrictions and capability drops.

### Review image rollout retention

The repository-owned `deploy/networked/remote_host.py` rollout records
`REVIEW_PREVIOUS_IMAGE_REF` before switching `REVIEW_IMAGE_REF`. After every
review container passes revision, image, plan, and health verification, it
removes older references from that review image repository. It keeps the
current image, the actual previous deployment image, and every image used by
any container, including stopped containers. A repeated rollout of the same
image preserves the previous reference. No force removal, volume pruning, or
host-wide image pruning is used.

For a manual rollout, record the current digest before recreation and retain
it as the rollback image. After health verification, list images for the review
repository and remove only older unused references. Remove obsolete stopped
review containers when appropriate, since they protect their images. Inspect
`docker system df`; prune build cache separately during maintenance. See
[Host disk pressure and owned retention](../temp-and-cache-hygiene.md#host-disk-pressure-and-owned-retention)
for the 15% / 20 GiB warning and 5% / 8 GiB admission floor and recovery steps.
