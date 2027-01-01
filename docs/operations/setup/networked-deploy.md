# Networked installation deploy

After the first green promotion, the normal procedure for AGT-PROD is the
[DEV-to-PROD promotion path](../agt-prod/cutover.md). Promote the exact
qualified release through the Release manager gate. A direct develop deploy
is the exception path, requiring an explicit Owner recovery or maintenance
decision and the applicable target, evidence and serving-authority checks.
The cutover runbook records the first staffed window and its readiness.

`deploy/networked/deploy.sh` drives one server-first release window. It uses
the approved API and web image digests and builds engine, agent-host, and gate-worker
artifacts from the same full Git commit in parallel. It prepares the image digests
on their targets before draining work. The repository-owned [`host_adapter.py`](../../../deploy/networked/host_adapter.py)
performs the artifact build, SSH transfer, host switch, health checks, and
rollback. It sends [`remote_host.py`](../../../deploy/networked/remote_host.py)
over SSH for each host action. The deploy snapshots the adapter, its local
dependencies, and its remote helper and records their SHA-256 digests in the
journal. Manual rollback records its own binding. This implements the OP-6 Dossier's
server-first order and the fleet operator Dossier's typed deploy proof (FO-D7 B).

## Serving generation

The networked monolith can transfer writer custody between API releases on the
same Docker host. Install the current Compose file and first stage releases
that both support serving generations. To enroll an existing installation,
set `STUDIO_SERVING_GENERATION=1` in its Compose environment before the next
networked deploy. The switch verifies the candidate and prepares its replacement container
while the previous API serves. The first managed owner starts after the
previous API exits. Enrollment is permanent
for that workspace. Keep `workspace/.serving-authority/` and its lock file on
the same local filesystem and bind them into every serving container through
the existing workspace mount. Preserve them across restarts and replacement.

The switch and rollback both boot the pinned API image in verification mode.
That container has no network, mounts workspace and local state read-only, and
runs only the authority readers. The probe checks the serving format, attempt
snapshot, journal replay and archive schemas, and repository fence history.
The current owner can continue serving during the probe. After it exits, the
new API obtains the exclusive process lock, rechecks the formats and publishes
the next generation before startup repairs, HTTP admissions or schedulers can
run. Health checks confirm the reported generation. Restarts use the installed
release and generation. Rollback verifies the earlier image against current
state and activates it at a higher generation. Images without this contract
cannot take custody of an enrolled workspace.

The lock has no expiry. When the former API is unreachable, restore access to
the Docker host and confirm the container has exited before transferring
custody. A stopped or partitioned owner that still holds the lock blocks the
transfer. The per-attempt and repository fences remain in place. New owners
replay pending work from the existing attempt journal, integration phase and
push markers.

## Outgoing connections for push messages

The API container needs outgoing HTTPS (port 443) to the push services only when
a person has registered a phone for
[push messages](../security/overview.md#push-messages-to-registered-phones-agt-5446):
`fcm.googleapis.com`, `updates.push.services.mozilla.com`, `web.push.apple.com`
and the subdomains of `push.apple.com` and `notify.windows.com`. Without a
registered phone the server opens none of these connections. If a firewall
blocks them, the phone shows `timeout` or `unreachable` as its last error and
everything else works. `Push__Enabled=false` in the API environment switches the
messages off.

## Traffic switch behind the stable edge

The stable edge routes API, hub, federation and health requests directly to
the API. It routes the shell and static assets to the frontend. The Compose
replacement creates the new API container before stopping the old writer.
The adapter gives shutdown 10 seconds, waits up to 60 seconds for container
health, and caps the entire API command at 75 seconds. The frontend stays up
until the API passes that check. The edge retries failed dials for up to 85
seconds on each route, independently, inside the 100 second Cloudflare origin
deadline. Caddy retries a write only when it could not connect to the API.
SignalR clients reconnect after the old API closes its streams.

A replacement that misses the health window fails the deploy. Requests can
still fail if the API remains unavailable beyond the edge retry window.
Install the current `compose.yaml`, `runtime-compatibility.yaml` and Caddyfiles of
[`deploy/compose/monolith-networked/`](../../../deploy/compose/monolith-networked/).
Pin Caddy 2.11.2 or newer in `STUDIO_EDGE_DIGEST` and recreate `edge` once
before using this switch. The adapter checks the running edge version and
reads the active routing configuration over Caddy's loopback admin endpoint.
Later switches leave the edge running.

After the Compose configuration passes validation, the adapter prepares an
isolated snapshot under `<STUDIO_DATA_DIR>/web-assets/snapshots/`. It seeds
the snapshot from the current frontend's mounted manifests, then checks the
running and candidate bundles. Shared asset URLs must have identical bytes
across both bundles and the retained releases. A conflict rejects the switch
before either container is replaced. Give changed static assets new names.
If the running bundle already conflicts with a legacy retained manifest, the
adapter reports the conflicting path for the operator to resolve.

Only the replacement frontend mounts the new snapshot at `/srv/retained`.
It can serve the static files for the newest three retained releases,
including lazy chunks needed by open tabs. `index.html` comes from the
serving image. When the adapter publishes the candidate mount, it also records
the prior mount in the server environment. A retry or rollback after a failed
replacement seeds from that prior mount, even if the failed container already
uses the candidate mount. The adapter clears the recorded path and removes
obsolete snapshots after the replacement frontend passes its health check.
Legacy `web-assets/files` and `web-assets/releases` remain readable for the
first switch.

To measure what clients saw, add an `availability_probe` command to the
manifest `commands`: one argv that exits 0 when the public read path answers,
for example a `curl -fsS` call with the operator's access credential. Set
`availabilityIntervalSeconds` (0.2 to 30, default 1). The deploy runs it
continuously across `server_switch` and `server_health`, and across the server
rollback, and writes `externalAvailability` (samples, failures, longest
failure) beside `hostConvergence` (switch start to confirmed health) into the
journal. Report both on the [deploy record](../deploy-records.md).

## Private manifest

Copy [`manifest.example.json`](../../../deploy/networked/manifest.example.json)
to a private, owner-only path outside the checkout. Fill in the installation's
`targetEnvironment`, operator checkout, artifact directory, image repositories, host SSH targets, paths,
Compose project names and service names, and the site-specific command arrays. Use
the names from the running containers' `com.docker.compose.project` labels for
`composeProject` and `engineComposeProject`. Do not copy a guessed project name
from a Compose directory name. The snapshot queries Docker by those labels, so
it can capture a stack started with the previous Compose configuration before
the new gate variables are written. No host names,
addresses, accounts, credentials, or private paths belong in the repository.
The engine has its own manifest role and SSH target; it may share a physical
host with a coding runner while remaining a separate release step.
SSH uses batch mode and strict host-key checking with agent forwarding disabled.
The deployment SSH identity stays in the operator's SSH configuration. The
manifest names the central builder endpoint and its workload certificate paths.
The deploy journal records a SHA-256 of the manifest and
refuses a changed manifest during deploy or rollback.

The manifest contains command arrays already wired to the repository adapter.
Keep that wiring. `repository` must contain the requested commit; the adapter
builds from `git archive <commit>`. The controller submits image builds to an
identity-authenticated BuildKit service with `buildctl`. BuildKit publishes in the
internal registry and returns the content digest. API and web builds are available
before the plan is prepared. The deploy builds the engine as part of the window.
The agent-host and gate-worker releases are immutable tar archives under
`artifactDirectory/<commit>` with checked SHA-256 values. The gate archive
contains `OrchestratorApi.dll`; the coding archive is staged into the existing
`agent-runner-deploy` incoming directory, then the installed helper performs
its guarded promotion and service restart. `buildctl`,
`dotnet`, `git`, `ssh`, `scp`, and `studio-op` must be available where the
command runs. Remote hosts need a Python 3 with the tarfile data extraction
filter (standard in 3.12 and available in earlier patched versions), plus
their existing Docker, Compose, service, and release tools. The SSH bootstrap
checks the filter and helper digest before executing the helper. The journal
records the interpreter and effective helper digest returned by each
successful SSH helper invocation.
The coding SSH account must own the helper's incoming directory and have its
documented sudo grant for `agent-runner-deploy`; other SSH accounts need write
access to the configured environment and release paths and permission to run
their Docker or Compose commands.
Existing systemd hosts need the current privileged helper and exact sudoers
rule before runner promotion or CLI activation. The agent-host archive includes
`deploy/agent-host/` and `scripts/upgrade-agent-runner-deploy.sh`. From a reviewed,
root-protected copy, the operator runs
`bash scripts/upgrade-agent-runner-deploy.sh --apply` once per host. Onboarding
also refreshes these assets. This bootstrap uses operator privileges rather than
extending the service account's sudo authority. See the German
[CLI rollout and rollback runbook](../cli-rollout.md).

### Internal artifact delivery

Set `artifactRegistry` to the internal OCI registry host and optional port.
Each `images.api`, `images.web`, `images.engine`, `reviewImageRepository`
and pinned `reviewBaseImage` names a repository on that registry. Set
`artifactBuilder.address` to the central BuildKit TLS listener and supply
absolute `ca`, `certificate` and `key` paths for the controller's existing
workload identity. Restrict the listener to deployment controllers. On
BuildKit, configure server TLS for the listener, and the registry trust and
client identity in its `[registry."<host>"]` and
`[[registry."<host>".keypair]]` configuration. The registry authorizes that
central builder to write only the declared destination repositories and to
read their dependencies. Deploy and review target identities have read access
only. Bind those grants to client certificate identities at the registry.
Serve OCI requests over TLS and complete the pull on the internal endpoint
without requiring a GitHub token or redirecting the client to GHCR.

On each Docker target use the registry-specific Docker Engine TLS identity
under `/etc/docker/certs.d/<host[:port]>/` (`ca.crt`, `client.cert` and
`client.key`). Stage pulls use the local Docker socket and an isolated CLI
configuration. Compose activates staged images with pulling disabled.
The BuildKit session similarly starts with an isolated Docker configuration
and lets the central BuildKit service present its own registry identity.
Any supported GHCR credential used to copy release images or the review base
belongs to central replication. GitHub Actions publication uses the job's
short-lived permission separately. Keep the current and previous image
manifests, platform manifests and blobs in the internal registry. Replicate
without rewriting OCI manifests so the source and internal digests agree.

For a fresh website stack, set `STUDIO_IMAGE_PREFIX` to the internal
repository namespace, for example `registry.example.test/studio`, and supply
the five published digests before running `setup.sh`. It stages all four
Studio images and the public edge image before it creates installation state.
`--preloaded` skips the fetch for an offline installation or a local test
stack. In that case stage the exact images yourself before Compose startup.
On an existing stack, set `STUDIO_IMAGE_PREFIX` for Operations images and
stage both Operations digests before recreating those services. The networked
switch writes the API and frontend repository overrides together with their
digests. The first rollout can snapshot the legacy GHCR API, web and engine
images. If review used another registry repository, set
`legacyReviewImageRepository` on that review host. Keep these captured
digests available under their internal repository names. A legacy tag must
resolve to the running image's recorded repository digest.

Migrate the manifest as a unit using the example's `prepare_images`,
`engine_switch`, `review_build` and `review_recreate` command arrays.
Capture a fresh snapshot and approve a new plan after changing the manifest.
Existing approval and journal bindings continue to require their original
manifest. Overlapping worker generations still use their declared slot
commands. Make those commands start the staged engine reference and provision
any site-managed review images by internal digest before enabling overlap.

An interrupted release extraction leaves no completed gate or review release;
the next attempt rebuilds it. An incomplete coding incoming directory is
cleared on retry after the transferred archive digest is checked.
An interrupted agent-host or gate-worker archive build leaves no completed
checksum. The next build replaces that incomplete archive from the same commit.

Site-specific commands are **inline argument arrays**, not paths to operator
scripts:

- Server `admissionDrainCommand` and `admissionResumeCommand` must close and
  reopen work admission through the installation's approved control. They
  return success only after the state is observed.
- Coding `modelProbes` lists each configured CLI/model acceptance command and
  an output marker. Every command must succeed and emit its marker before
  admission resumes. Execute the probes under the account that owns that
  model's credential.
- Coding `services` lists the native systemd units the host runs. It defaults
  to `["agent-runner.service", "agent-runner-review.service"]`, so manifests
  without the field keep today's behaviour. A coding-only host whose review
  work runs in separate containers declares `["agent-runner.service"]`:
  install then runs the helper's plain promotion instead of
  `--restart-review-drain`, and health and rollback check and restart only the
  declared units. `agent-runner.service` is always required. Multiple coding
  hosts are installed, checked, and rolled back one by one.
- Coding and review hosts list `drainClients`: every runner identity the host
  runs, as shown on the Execution Hosts page (for example the coding runner and
  each review container). The deploy drains them first and resumes each one
  after its host is updated
  ([deploy drain procedure](../deploy-drain-procedure.md)).
- `quietPoint` sets the wait for a quiet point: `deadlineSeconds` (default
  2700), `pollSeconds` (20), `batchFirstMinutes` (5), `batchLastMinutes` (5) and
  an optional `batchExpectedMinutes`.
- Review `reviewDrainCommand` closes new review admission before recreation.
  `reviewIdleCommand` returns `{"idle":true}` only when every listed review
  service has no active work. The adapter runs it once before recreation and
  again after draining, immediately before changing the image. A busy result
  fails the deploy and leaves the review image unchanged.

The server Compose file reads `STUDIO_API_DIGEST`, `STUDIO_WEB_DIGEST`,
`STUDIO_GATE_SSH_HOST`, and `STUDIO_GATE_WORKER_PATH` from its private
environment file. The gate values become `RemoteGate__SshHost` and
`RemoteGate__WorkerPath`. A running API from the previous Compose configuration
can have neither value. The snapshot records each missing value as null, and
rollback removes its environment-file entry. Compose then supplies an empty
value, matching the previous effective configuration. The automated switch
requires a gate SSH host and absolute worker path. The engine Compose file reads the digest
pinned `ORCHESTRATOR_ENGINE_IMAGE_REF`. The review Compose file must read
`REVIEW_IMAGE_REF` for every service named in `reviewServices`. Its pinned
`reviewBaseImage` must be Linux x64 and contain the runner runtime, Node/npm,
curl with CA certificates, tar, core utilities including `sha512sum`, the
review tools, and an `agent` runtime user. The repository-owned
`review_dockerfile()` in `deploy/networked/remote_host.py` installs Codex
0.177.4, Claude 2.1.354 and the [pinned agy release](../../../deploy/agy/agy-release.json)
as root, verifies their versions, then returns to `agent`. The adapter reads
the agy pin and installer from the candidate commit. The generated recipe
includes both in the build-plan digest. The installer verifies the archive's
SHA-512 before extraction, and the image disables agy self-updates. The adapter
extracts the checked agent-host archive on the controller, sends the review
build context to central BuildKit, records a
plan digest from the base image, release SHA, commit, and release identity, and
verifies that digest on the running containers. The image sets
`RUNNER_RELEASE_ID` (`<build instant>-review-<commit>`), `RUNNER_RELEASE_COMMIT`,
and `RUNNER_RELEASE_BUILT_AT` from the deploy: the commit is the deployed commit
and the build instant is the end of the deploy's build step, passed to
`review_build` as `{built_at}`. Without them the copied agent host reported only
`0.9.5+sha.unknown` and Execution Hosts could not tell an old review build from
the Stable one (AGT-3689). Pass the pinned image into
each review service as well, for example
`environment: { RUNNER_REVIEW_IMAGE_REF: "${REVIEW_IMAGE_REF}" }`, so the review
role reports the image it runs; set `Release__ReviewImages__<hostId>` on the
server to the expected `imageRef` from the deploy journal to show it next to the
running one.

## Release startup preflight

Before preparing the plan, stage the exact internal candidate API reference on
the target server. Use the same repository and digest for the startup preflight
from the installed stack directory.

```sh
(
  registry_config=$(mktemp -d)
  trap 'rm -rf -- "$registry_config"' EXIT
  printf '%s\n' '{"auths":{"https://index.docker.io/v1/":{}}}' > "$registry_config/config.json"
  docker --config "$registry_config" --host unix:///var/run/docker.sock pull "$api_image"
) && sudo env STUDIO_API_IMAGE_REPOSITORY="${api_image%@*}" ./preflight-start.sh "${api_image##*@}" 240
```

Install `preflight-start.sh` and `studio-copy.py` from the release's
`deploy/compose/monolith-networked/` directory. The tool starts the pinned API on
a copy-on-write view of the production workspace, projects and home data, with
disposable writes and no network beyond loopback. It prints the image reference,
then the final health result and elapsed seconds after cleanup. The line before
it, `reverse-start`, says whether the live version can read the data the
candidate wrote to the copy. Do not prepare the plan without the Owner if it is
not `healthy`. Keep the exit
status and digest of the private tool log. See the [preflight configuration and
exit statuses](../studio-host-tools.md#release-preflight).

## Prepare and approve one plan

The operator team member can prepare the request and observe the outcome. The
installation operator supplies the human confirmation from the private account
that holds the deployment SSH access. Keep the manifest, plan, approval, and
journal outside the team member's write scope.

Capture the exact live release identities with the read-only snapshot command.

```sh
umask 077
bash deploy/networked/deploy.sh snapshot "$commit" --manifest "$manifest" > "$snapshot"
```

Use the snapshot's `manifestSha256`, `environment` and `liveIdentities` in the
operator request JSON. Set `requestId` to the operator request reference,
`rollbackCommit` to the captured server commit, and `candidate` to an object
with `commit`, `apiImage` and `webImage`. Both must name the configured internal
repositories and immutable digests from the exact candidate build. Set `healthDeadlineSeconds`
between 1 and 600 and record the expected `runnerMode`.

The `verification` receipt carries `commit`, `checkedAtUtc`, `planDigest`,
`logDigest`, `source` and `outcome`. The `preflight` receipt carries
`environment`, `hostId`, the full `candidate` object, `checkedAtUtc`,
`logDigest`, `source`, `result`, `seconds` and `exitCode`. Use lowercase
SHA-256 digests, UTC timestamps, and `source: "observed"` for actual receipts.
The coordinator requires a passed clean verification and an exit-zero healthy
startup preflight from the target server, each no older than two hours. An
unavailable upstream tool can supply a typed fixture with `source: "fixture"`
for review. Fixture evidence keeps the live switch closed.

```sh
studio-op deploy plan --target-version "$commit" --operator-request "$request" --json > "$plan"
sha256sum "$plan"
```

Review the plan ID, request ID, expiry, server-first steps, and evidence gaps.
From the private operator account, write the approval JSON with the reviewed
digest as `planSha256`, `switch: true`, and an explicit `rollback` boolean.
Set `rollback: true` only if you approve restoring that captured server release
after a failed switch. Keep the plan and approval files mode 0600. A normal
`studio-op deploy plan` without evidence remains available for planning.

### Checks before switching

- Require a passing [release startup preflight](#release-startup-preflight)
  for the exact candidate API image before each switch. A green verification
  suite does not prove that the image starts against production data. Allow
  the isolated copy-on-write rehearsal about four minutes to become healthy
  (AGT-4239).
- Block a release on a red verify step unless each failing test class passes
  five targeted reruns on the exact candidate commit in a separate gate-host
  worktree. Keep the results before starting release builds. A repeatable
  failure needs a repair card (AGT-4467).
- Deploy support for a new `project.yml` field to every reading host before
  adding the field. Older runners can reject the configuration with
  `unknown-field` or `runner-environment-broken` (AGT-4031, AGT-4141).
- Wait for batch isolation to finish before switching the server. Check
  `studio-op triage` for isolating flights as well as
  `studio-op preflight deploy`, because restarting during isolation can
  leave the batch red.

## Switch and observe

```sh
bash deploy/networked/deploy.sh deploy "$commit" --manifest "$manifest" --journal "$journal" --dry-run
bash deploy/networked/deploy.sh deploy "$commit" --manifest "$manifest" --journal "$journal" \
  --plan-file "$plan" --approval "$approval"
```

The live run starts with a fresh journal, or continues a journal whose artifact
retry completed. Before draining, it rechecks the approved live identities and
stages current and candidate digests on the applicable targets. A missing
digest or inaccessible registry fails the corresponding `prepare_images:<host>`
step with the exact reference to check, and the deploy record reads
`stopped-before-switch`. Restore registry access or complete replication, then
prepare a fresh run. The default quiet-point procedure then drains the listed
runner identities, waits for a quiet point, then checks pending pushes,
publishing, active commits, integration gates, drain and review
occupancy after server drain and immediately before the switch. Before staging
the gate worker, the script runs
`studio-op deploy integration-switch-window --until <planExpiresAtUtc> --json`.
It calls `POST /api/operator/deploy/integration-switch-window` with
`{"untilUtc":"<UTC timestamp>"}` and requires installation scope and
`workspace.operate`. The endpoint accepts a future expiry up to two hours
away, returns 400 for an invalid expiry, and closes speculative admission in
the outgoing coordinator until that expiry or process replacement. Repeats
can extend the hold and return the current `gateBusy` boolean. While either
integration gate is outstanding, the deploy polls within the plan's existing
deadline, reserving the approved server health budget. An older coordinator
that returns 404 uses the existing preflight. Existing manifests use this
command by default. An explicit `commands.integration_switch_window` receives
`{switch_until}` and supplies `supported` and, when supported, `gateBusy`
booleans. A current coordinator's deploy and restart preflight add the
`integration-gate-busy` blocker when its integration lane is active.

The server lock
fences activation against the captured release. Within the fixed deadline, the
health reply must confirm the same switch owner, both pinned images and the
candidate commit. A healthy reply for a different identity ends promotion.
Engine and runner changes begin only after candidate readiness. An idle review
host is counted as rolled after recreation and verification.

If the switch fails, an approved rollback can restore the captured server after
the fixed deadline and within the original plan window. The adapter checks
ownership again under the same lock before replacing the environment. If another
switch owns the server, it stops. To retry an unconfirmed restore or give
separate approval to that exact rollback, use the same plan and journal.

```sh
bash deploy/networked/deploy.sh rollback "$commit" --manifest "$manifest" --journal "$journal" \
  --plan-file "$plan" --approval "$approval"
```

The failed-switch recovery leaves admission drained and records any staged gate
worker. Inspect the journal before reopening admission through the installation
controls. A confirmed server switch followed by a host failure produces a
partial rollout. Its recovery remains with the authorized operator.

The journal includes a `deployRecord` object for the existing
[deploy record consumer](../deploy-records.md), including duration, observed host
versions, rollback state and fleet recovery. A manifest can supply an optional
read-only `recovery_observation` command returning `source`, `commit`,
`checkedAtUtc`, `runnerMode`, `strategy`, `dispatchRejections`, `reattachments`,
`firstClaims`, current `hostVersions` keyed by manifest host ID, and a nullable
`firstPostMergeReceipt` with `id`, `commit` and
`checkedAtUtc`. Claims and reattachments are lists of receipt IDs. The observer
checks the candidate identity and freshness and reports missing observations as
pending or unverified. Run `observe` later against a completed rollout to refresh
this record.

```sh
bash deploy/networked/deploy.sh observe "$commit" --manifest "$manifest" --journal "$journal"
```

### Rolling worker generations

AGT-4549 implements the AGT-4527 D5 recommendation. Enable it for a known
compatible release pair with `workerRollout` in the operator-owned manifest.
The exact approval includes the manifest digest. Confirm the previous workers
can claim, renew and settle against the candidate Task Server and decision
plane. This includes any worker binary retained because its host has no
capacity. The old and candidate hosts must already support role barriers.
The API must use a serving authority initialized before this deployment.

The regular preflight and fenced server switch still apply. The coordinator
verifies the live previous worker slots before the switch. It then starts spare
slots with admission closed, checks their exact revision and role acknowledgements,
opens them, and closes admission on the corresponding previous slots. A claim
already in flight at closure belongs to the previous slot. Its existing
identity, fence and attempt resources stay with that slot through completion.
The coordinator retires a previous slot after every role in it acknowledges
zero outstanding work. Other slots can advance while a role drains.

Use the same SSH target and rollout state directory for entries sharing a
physical host. Use distinct slots with independent service units or Compose
projects, runner and client identities, provider CLI homes and writable state
directories. Keep both versions installed for the duration of the procedure.
Point each control at the role's own `RUNNER_STATE_DIR`. For the engine, mount
its control directory read-write and set `ENGINE_CONTROL_DIRECTORY` to that
mount inside the container. A slot may host multiple roles when its start and
stop commands operate on exactly those roles.

Add this policy to the manifest. Each configured gate, engine, coding and
review host needs a `workerGenerations` object. Include the `post` role on the
host that provides it. This example shows a coding host with a post adapter.
Use the full old and new release SHAs and the actual local command paths.

```json
{
  "workerRollout": {
    "previousServerCommit": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
    "candidateCommit": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
    "canarySeconds": 120,
    "deadlineSeconds": 3600,
    "pollSeconds": 10
  },
  "workerGenerations": {
    "stateDirectory": "/var/lib/agent-host/rollout",
    "capacity": ["/usr/local/libexec/studio-slot-capacity", "green"],
    "previous": {
      "id": "blue",
      "commit": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
      "controls": {
        "coding": "/var/lib/agent-host/blue/coding",
        "post": "/var/lib/agent-host/blue/post"
      },
      "health": ["/usr/local/libexec/studio-slot-health", "blue"],
      "stop": ["/usr/local/libexec/studio-slot-stop", "blue"]
    },
    "candidate": {
      "id": "green",
      "commit": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
      "controls": {
        "coding": "/var/lib/agent-host/green/coding",
        "post": "/var/lib/agent-host/green/post"
      },
      "start": ["/usr/local/libexec/studio-slot-start", "green"],
      "health": ["/usr/local/libexec/studio-slot-health", "green"],
      "stop": ["/usr/local/libexec/studio-slot-stop", "green"]
    }
  }
}
```

Put `workerGenerations` inside the host record. Keep the existing manifest
commands and add:

```json
"worker_roll": ["python3", "{adapter}", "--config", "{manifest}",
                "worker-roll", "{host_id}", "{worker_rollout}", "{agent_host_ref}"]
```

The host commands are installation-owned argv arrays. Setup must provide these
behaviors before enabling the policy.

- **Capacity** reports `{"available":true}` only when the combined generations
  fit the host's runtime and work-container allocations. It runs under the
  shared host lock. Account for other slot reservations on the same host.
- **Start** idempotently reserves the capacity and starts the exact installed
  `STUDIO_WORKER_RELEASE` or pinned `STUDIO_ENGINE_IMAGE`. For supervised
  adapters, call the candidate binary's `host-agent prepare-role` for each
  role before starting its supervisor. This command requires the standby
  marker that the deploy adapter has already installed. Leave that marker in
  place. Use a generation-specific supervisor configuration and state directory.
- **Health** observes the revision, process or container health and authority
  compatibility for the requested slot. It returns an object with boolean
  `healthy` and `compatible`, the observed full `commit`, the observed slot ID
  as `generation`, and the sorted `roles` array. The commands receive
  `STUDIO_WORKER_GENERATION` and `STUDIO_WORKER_COMMIT` as expected inputs.
  The deploy helper also requires live standby acknowledgements from each
  candidate role before opening admission.
- **Stop** idempotently stops only the named slot and releases its capacity
  reservation. The deploy adapter invokes it after a closed canary fails, or
  after the previous roles acknowledge their work. Keep role state directories
  and immutable attempt resources available to their owners.

A host lacking capacity records `deferred` with its previous admission open.
A canary that fails before admission opens records `rejected` and leaves the
previous slot serving. If candidate health drops after opening and before
retirement, the helper restores previous admission before it drains the
candidate. The journal and deploy record contain per-role progress. When the
convergence deadline passes, the journal retains the last observation and any
unretired slot retains ownership of its attempts.

Continue a partial rollout after freeing capacity or restoring reachability.
Use the original manifest and journal. If the approval expired, use a fresh
plan and approval for the same manifest, candidate and original fleet
identities. The live server must still prove ownership of the same switch.

```bash
bash deploy/networked/deploy.sh resume-workers "$commit" --manifest "$manifest" \
  --journal "$journal" --plan-file "$plan" --approval "$approval"
```

## Runtime compatibility catalog

Deliveries that change runtime assets publish only with a receipt from the
[runtime compatibility check](../../system/contracts/runtime-assets.md#integration-publication).
It resolves every deployed reader in an artifact catalog. The networked deploy
provisions and fills that catalog (AGT-4758).

- **Directory.** `<STUDIO_DATA_DIR>/runtime-compatibility` on the Studio host.
  `setup.sh` creates it with mode 0755. The server switch creates it on an
  existing installation before Compose would create it as root. Its owner is the
  account that runs `setup.sh` and the deploy's server SSH commands; that
  account already owns the stack's `.env` and `web-assets`. The API mounts the
  directory read-only at `/run/runtime-compatibility` and sets
  `RuntimeCompatibility__ArtifactRoot` to that path. The API user, its agents
  and every runner host have no write access.
- **Contents.** `catalog.json`, one `<sha256>.zip` archive per reader release,
  and `deploy-generations.json`, which lists the records each deploy wrote
  together with its `installation` (the manifest `targetEnvironment`), `commit`
  and API image digest (`apiDigest`). Only deploy tooling or the operator writes
  them, under the lock file `.catalog.lock`.
- **Compose files.** Install the current `compose.yaml` together with
  `runtime-compatibility.yaml` from
  [`deploy/compose/monolith-networked/`](../../../deploy/compose/monolith-networked/).
  The switch refuses a rendered Compose configuration without the read-only
  mount and the setting.
- **Manifest.** Add the `runtime_catalog` command from
  [`manifest.example.json`](../../../deploy/networked/manifest.example.json) to
  the private manifest. Validation refuses a manifest without it. Take a new
  snapshot and plan after you install this release: the server snapshot now
  also records `gateRelease` and `gateRevision`. The optional `runtime_readers`
  command reads Studio's reader cohort; without it the deploy runs
  `studio-op get /api/operator/runtime-compatibility/readers --json` with the
  operator's `studio-op` configuration for this installation (AGT-5032).

After the review hosts and before admission resumes, the `runtime_catalog`
step reads the [reader cohort](../../system/contracts/runtime-assets.md#operator-catalog-diagnostics)
Studio observes, then writes one record and archive for each reader release the
deploy installed:

| Role | Release | Revision | Integrity | Archive and entry point |
| --- | --- | --- | --- | --- |
| `studio` | The tag of the API image's build manifest, or `untagged` for an image without one | `RELEASE-SHA`, else the build commit | The build manifest integrity, if any | `/app` of the pinned API image, `OrchestratorApi.dll` |
| `gate` | The installed gate release directory, which is the gate archive SHA-256 | The deployed commit | none | The gate-worker archive, `OrchestratorApi.dll` |
| `runner` (each coding host) | The installed release ID, `<commit:12>-<archive sha256:12>` | The deployed commit | none | The agent-host archive, `agent-host.dll` |
| `runner` (each review host) | The image's `RUNNER_RELEASE_ID` | The deployed commit | The pinned review image | The agent-host archive, `agent-host.dll` |

The entry points are managed assemblies, so the Studio runs the isolated
assembly probe with its own runtime. The archives are deterministic zip files
of the release's regular files. The networked monolith has no standalone Task
Server, so the deploy writes no `task-server` record. An installation that
proxies to one must add that record by hand.

The SSH gate host is recorded as `RuntimeCompatibility:SshReleases:<host>`.
The switch writes `STUDIO_GATE_RELEASE` and `STUDIO_GATE_REVISION` into the
server environment together with `STUDIO_GATE_WORKER_PATH`, and
`runtime-compatibility.yaml` renders them under the name of
`STUDIO_GATE_SSH_HOST`. A rollback restores the recorded values of the captured
release.

Each deploy adds its records to its own generation in
`deploy-generations.json`, so a retry adds nothing twice. Retention follows live
readers and rollback evidence, not a fixed number of generations (AGT-5032; on
7 December Deploy 77 evicted a generation that older review workers still read).
A generation stays while it is:

- the candidate, the generation of this deploy;
- the intended rollback, the generation whose `commit` and `apiDigest` equal
  the server snapshot of this deploy (for generations written before AGT-5032,
  which carry no identity, the newest earlier generation);
- live, because a reader in the cohort resolves to one of its records. The
  cohort covers the running API, registered runners, unresolved review leases
  on older releases, pull-gate workers, the SSH gate release and, when one is
  configured, the Task Server and its unresolved workers.

Every other generation is retired, and only after a checked retirement are its
records pruned and archives no remaining record names removed. Retention holds,
pruning nothing, when a reader reports no release identity, a reader resolves
to no record or to several, the rollback release has no generation, or a needed
archive is missing or has other bytes. The journal names the reasons under
`runtimeCatalog.retention.held`; publication holds for the same readers until
their records exist. Records that no generation lists, such as records added by
hand, stay until the operator removes them. A catalog that belongs to another
installation, by the generations' `installation`, refuses the write.

The step fails and names the role when it cannot write a record, for example
when an install returned no release identity or an archive lacks its entry
point. It also fails when the existing `catalog.json` is unreadable. It
writes archives first, then the catalog, then the retention list, and removes
archives last, so the catalog never names a missing archive and a retry finds
every referenced archive. The step also fails, after adding the candidate
records and pruning nothing, when the cohort stays unavailable after three
reads, when the cohort's Studio is not the candidate, or when a candidate
reader (the running Studio, or a runner or gate of the deployed commit) does
not resolve, before or after the write. A failure leaves admission drained, like
any other failure after a confirmed switch. Fix the cause, add the records by
hand if needed, then reopen admission through the installation controls.

A deploy with `workerRollout` has no server drain, so the
`runtime_catalog_stage` step writes the candidate Studio and gate records before
the server switch. Worker slots start site-defined runner releases. When a
slot receipt reports a started candidate (`staging`, `draining` or `completed`),
the deploy reads the cohort and records each unresolved runner or gate reader
of the candidate commit with the pinned agent-host or gate-worker archive the
slot installed. It lists them under `runtimeCatalogReconciled` and never retires
anything there. After every host completes, the `runtime_catalog` step applies
retention as above; `resume-workers` repeats it. A slot that registers after a
reconcile can claim before its record exists; publication holds for that reader
until the next reconcile or the final step records it.

### Check retention in the journal

`runtimeCatalog` in the deploy journal records `observedReaders` (the cohort
Studio resolved after the write), `unresolvedReaders`, and `retention` with
`status` (`applied` or `held`), `held` reasons, the `rollback` generation and
its `artifacts`, the `retained` generations with their reason and the `retired`
ones. `pruned` and `removedArchives` list what the step removed.

```sh
python3 -c 'import json,sys; c=json.load(open(sys.argv[1]))["runtimeCatalog"]; print(json.dumps({k: c.get(k) for k in ("status","unresolvedReaders","pruned","removedArchives")}, indent=2)); print(json.dumps(c["retention"], indent=2))' "$journal"
```

At startup the API logs one warning and raises one `runtime_compatibility_unavailable`
advisory in the operator feed when `RuntimeCompatibility:ArtifactRoot` is
missing, not absolute, or has no readable `catalog.json`.

### Rebuild the catalog by hand

Use this after an unreadable catalog, a worker rollout, or a reader outside the
manifest. A held delivery names the reader it could not resolve, for example
`Expected one artifact for runner <release> (<revision>)`. Use those values.
The Execution Hosts page shows each runner's release ID. A review container's
`RUNNER_RELEASE_ID` and `RUNNER_REVIEW_IMAGE_REF` are its release and integrity.

On the Studio host, as the stack owner, copy `agent_host.tar.gz`,
`agent_host.sha256`, `gate_worker.tar.gz` and `gate_worker.sha256` from the
deploy's `artifactDirectory/<commit>/` into one directory. From a checkout of
the deployed commit, run the repository writer with the deployed values. It
reads the Studio record from the pinned API image and replaces records with the
same identity. If `catalog.json` is unreadable, move it aside first.

```sh
stack=/absolute/path/to/stack
artifacts=/absolute/path/to/copied/releases
commit=<full deployed commit>
api_image=<deployed internal API image reference>
gate_release=<gate release directory name>
coding_release=<coding runner release ID>
review_release=<review RUNNER_RELEASE_ID>
review_image=<review RUNNER_REVIEW_IMAGE_REF>
python3 - "$stack/.env" "$commit" "$api_image" "$artifacts" "$gate_release" \
    "$coding_release" "$review_release" "$review_image" <<'PY' | python3 -I deploy/networked/remote_host.py
import json, secrets, sys
env, commit, image, artifacts, gate, coding, review, review_image = sys.argv[1:]
def archive(name):
    with open(f"{artifacts}/{name}.sha256") as digest:
        return [f"{artifacts}/{name}.tar.gz", digest.read().strip()]
spec = {"owner": secrets.token_hex(16), "commit": commit, "apiImage": image, "readers": [
    {"role": "gate", "release": gate, "archive": "gate_worker"},
    {"role": "runner", "release": coding, "archive": "agent_host"},
    {"role": "runner", "release": review, "integrity": review_image, "archive": "agent_host"}]}
print(json.dumps({"action": "runtime_catalog", "host": {"envFile": env},
                  "settings": {"images": {"api": image.split("@")[0]}},
                  "fields": [json.dumps(spec), *archive("agent_host"), *archive("gate_worker")]}))
PY
```

Add one `readers` entry per runner release. The hand writer only adds records
and retires nothing; the next deploy applies retention. A record for a reader
outside the manifest, such as a Task Server, can also be added directly. Zip the release
directory with its dependency files at the archive root, place it as
`<sha256>.zip`, and append a `catalog.json` row with `role`, `release`, the full
40-character `revision`, `integrity` (or `null`), `archive`, `sha256` and the
managed `entryPoint`. Keep files mode 0644 and replace `catalog.json`
atomically, for example by writing a temporary file in the same directory and
renaming it. Hold the writer's lock while you copy the archive and edit the
catalog, for example `flock <STUDIO_DATA_DIR>/runtime-compatibility/.catalog.lock sh`,
so a concurrent deploy neither overwrites the edit nor removes the new archive.

If the gate record is missing from the API, set `STUDIO_GATE_RELEASE` to the
gate release directory name and `STUDIO_GATE_REVISION` to its full commit in
the stack's `.env`, then recreate the API at a quiet point with
`docker compose up -d --no-deps api`.

## Retry one artifact build

FO-D7 option B allows a single retry of one failed engine, agent-host or
gate-worker build. It is off by default. An installation can opt in with an
`artifactRetry` manifest object containing `directory`, `workspace`, `project`,
`host` (the registered build host), and `inputFiles` (absolute paths to the
external build inputs such as package-source and builder configuration files).
Use the repository-owned build commands and a dedicated mode-0700 directory on
a local Linux filesystem. Point the backend's `OperatorArtifactRetry:Directory`
at the same directory under the same trusted account. Keep this directory out of
team member write access. Name the journal using the lowercase SHA-256 of the UTF-8
request ID, followed by `.json`.

The journal offers a retry only after exactly one build returns affirmative
apt download transport evidence in a bounded log. It records the failure log
digest, build duration, commit, committed VERSION, recipe and input digests.
The other artifacts keep their original receipts. The coordinator compares the
original manifest, verified plan, build tools, environment and declared input
files before using the permission. It builds from the same commit using
request-scoped staging references.

Use a prospective `fleet.deploy` case with the request ID as
`subjectGeneration` and the build host in the frozen facts. Use the journal's
`artifactRetry.arguments` in advice for `operator-artifact.retry`. The Owner
must qualify and enable the `artifact-retry` family for that scope and use the
[OP-06 permit flow](../../system/contracts/orchestration-decisions.md#operator-family-admission-agt-4293)
to issue a short-lived build permission.

```sh
bash deploy/networked/deploy.sh retry-build "$commit" --manifest "$manifest" --journal "$journal"
```

This command spends the permission in the journal before starting the builder
and returns after recording the second result. If the result is unknown after
a crash, the journal closes the retry without launching another build. Use
`--cancel-retry` before the build starts to cancel an unused permission. The
journal and staging references stay available for existing retention. To
proceed with rollout after a successful retry, run the ordinary deploy command
with the same journal, plan and human approval, within the original plan window.

Run fake-host checks without contacting an installation:

```sh
bash deploy/networked/tests/deploy.test.sh
python3 -m unittest discover -s deploy/networked/tests -p 'test_*.py'
```

## Workload identity issuer

Configure the issuer on the Studio backend. The following settings apply to
the W1 issuer in Studio. See [Publish workload identity metadata and configure target trust](#publish-workload-identity-metadata-and-configure-target-trust)
for the edge, static files and provider configuration.

| Backend setting | Value |
|---|---|
| `WorkloadIdentity:IssuerUrl` | Canonical HTTPS issuer URL with an optional path such as `/oidc`. Leaving it unset disables the issuer. Studio serves discovery and the JWKS beneath this path. |
| `WorkloadIdentity:PublicHostName` | The installation's public DNS name, when it has one. This becomes the SPIFFE trust domain. The issuer URL may use a different host. |
| `WorkloadIdentity:InstallationId` | Optional installation ID for backends without a connectivity manifest. Whenever there is no public DNS name, Studio derives the trust domain from the manifest installation ID, this setting, or the generated ID in the key file, in that order. |
| `WorkloadIdentity:KeyFile` | Absolute path to a durable, writable file outside the workspace and project checkouts. Use a canonical path in a private directory writable by the backend service account. |
| `WorkloadIdentity:Targets:<target>:Audiences:<index>` | One exact audience allowed for this target. Indices start at zero. The token caller selects the configured target and one of its audiences. |
| `WorkloadIdentity:RotationDays` | Default 90 days. The minimum is two days. |

For a container, mount the private **directory** with write access so Studio
can replace the key file atomically. Studio creates the file with owner-only
access and encrypts it with a separate key derived from the configured
[secret-store KEK](../security/secret-provider.md#key-encryption-key).
Provision that KEK before enabling the issuer. Preserve the issuer file
and the matching KEK through restarts and restores. Keep the two in separate
protected custody from workspace backups.

From the Studio backend's HTTPS listener, check
`<issuer-path>/.well-known/openid-configuration`. Verify the advertised issuer
and open the path from `jwks_uri` on the same listener to check the public key. An issuer path of `/oidc` serves
`/oidc/.well-known/openid-configuration` and `/oidc/jwks.json`. The signing
key rollover check runs every five minutes and on JWKS and signing requests.
When Studio first reaches an overdue rotation without a staged key, the
24-hour publication window starts at that time. Keep the issuer URL and
trust domain stable when bringing up a replacement backend.

See the [workload identity HTTP contract](../security/overview.md#workload-identity-issuer-wi-2)
for the request fields, refusal codes and audit behavior.

## Enable card previews on a run-target host

Set `Preview:BaseDomain` on Studio to the configured hosting domain (`omgai.dev`
for the benchmark installation) and `Preview:HostId` to the enrolled run-target host's
`RUNNER_ID`. The .NET environment variable names are `Preview__BaseDomain` and
`Preview__HostId`. Set the same `Preview__BaseDomain` in the run-target service
with `RUNNER_ROLE=run-target`. The preview claim loop is enabled only on this
role when the base domain is explicitly configured. Upgrade Studio and the
run-target binary together before enabling it. The host must have deploy
scope and project access. Studio refuses previews on a Production host.

New card preview addresses have one DNS label per project/card pair. Benchmark
deployments use `<run>-v<n>` as their hostname label and `<run>` for the stage
hostname. These names are covered by `*.omgai.dev` in the benchmark installation.
Arrange DNS and edge forwarding for
that wildcard to the run-target Caddy listener. For a host shared with Studio,
follow the [co-located run-target setup](run-target-host.md) instead of installing
the wildcard certificate in the run-target edge. Set `RUN_TARGET_PREVIEW_EDGE`
to `cloudflare` (the default) for Cloudflare-proxied names, or `acme` for
public DNS with Caddy-managed certificates. In Cloudflare Full (strict) mode,
set `RUN_TARGET_CLOUDFLARE_CERT_DIR` to the absolute directory holding
`origin.pem` and `origin.key` with certificate coverage for the wildcard.
Caddy mounts these files read-only. Without this directory the Cloudflare
edge uses its internal CA, suitable for Cloudflare Full mode. The preview
hostname must resolve and be reachable from the host and `rt-edge` container.
See [the run-target host contract](../../system/domains/runner.md#run-target-host-app-hosting-ip-1)
for the edge listener and state directory settings.

Benchmark apps and Studio share the same site when both use `omgai.dev`.
Keep Studio's `__Host-agentstudio-session` and `__Host-agentstudio-csrf` cookies
host-only and Secure, and require the double-submit CSRF token and origin
validation for browser mutations. Never configure a cookie with
`Domain=omgai.dev` or allow `*.omgai.dev` in Studio's CORS or CSP origins.

Install Git and Docker with Compose on the run-target host. Provision read
access to the source repository and its immutable delivery refs for the host
service account. Build commands run in a disposable, bounded container with
only the checked-out source mounted. The default pinned toolchain is Node 22.
Set `RUN_TARGET_PREVIEW_BUILD_IMAGE` to a digest-pinned image with the project's
required SDKs and `sh` if it needs another toolchain. Static artifacts are
served by a Caddy image, and container previews build the declared Dockerfile.
Each preview has an internal app network, one CPU, 512 MiB of memory and a
256-process limit. Preview jobs containing secret references are refused.

For screenshots, install the host's `playwright` CLI and its Chromium browser
under the service account. After the HTTPS address passes the edge health
check, the CLI captures a 1400 by 1000 PNG. If capture is unavailable, the job
reports `screenshot-unavailable` and the healthy preview remains accessible.
Studio's existing integration, rejection and seven-day expiry sweep queues
cleanup. The host removes the route, Compose project, network, image tag and
preview files before it confirms removal. Keep the preview service settings
in place until its pending removals have completed.

## Enable runtime identity for an edge app

Upgrade Studio and the run-target host before enabling this opt-in. Enable the
[workload identity issuer](#workload-identity-issuer) and publish its keys.
The host and app must reach Studio over HTTPS. Public and Cloudflare edge
configurations route the two hosted-app POST operations directly to Studio,
where the host credential or JWT-SVID authenticates the request. Allow these
paths if your installation uses a separate reverse proxy or access gateway.
Restrict host enrollment to the projects it serves.

Set `"runtimeIdentity": true` on the edge container declaration and deploy
that revision through the usual approval flow. Check that the host's
`RUN_TARGET_SECRET_RUNTIME_DIR` is mounted as tmpfs or ramfs. The host writes
the identity there and exposes the read-only directory in the app at
`/run/studio-identity`. `IDENTITY_TOKEN_FILE` points to its `token` file.
Use app health to check the required runtime lookups before serving traffic.
Studio omits the app's deploy-time secret references from desired state.

The default audience is `studio:app-secrets`. To use the same token with a
cloud database federation provider, set the exact required audience for that
app using the canonical project ID and environment ID. With .NET environment
variables, use `WorkloadIdentity__Apps__<project-id>__<environment>__Audience`.
The audience applies to new tokens and to Studio's validation of existing
tokens. Coordinate an audience change with the app deploy or token refresh.
See [hosted application data](../hosted-data/README.md#cloud-database-iam) for
provider trust and database sign-in.

## Publish workload identity metadata and configure target trust

### Public edge

Use the installation's Studio HTTPS URL as `WorkloadIdentity:IssuerUrl` and
set `WorkloadIdentity:PublicHostName` to its DNS name. Set
`STUDIO_WORKLOAD_ISSUER_PATH` in the Compose environment to the same URL
path, for example `/oidc`, with no trailing slash. Leave it empty for a
root issuer. For Compose, pass the backend settings with double underscores
in their environment variable names, such as `WorkloadIdentity__IssuerUrl`,
in an installation-local override for the `api` service. Keep the signing-key
directory writable by the API user and outside all published files.

The public and Cloudflare Caddyfiles allow anonymous GET and HEAD for the
discovery and JWKS paths. If Cloudflare Access or another upstream authorizer
protects the hostname, allow anonymous GET and HEAD for those same two exact
paths there as well. Keep the ordinary Studio application and API under
their existing access policy. From outside the protected network, fetch
discovery and its `jwks_uri` in a fresh browser session. Confirm that both
return JSON over HTTPS without a sign-in redirect.

### Private Studio and static HTTPS hosting

Set `WorkloadIdentity:IssuerUrl` to the final, stable HTTPS location of
the issuer on the static host. Leave `WorkloadIdentity:PublicHostName`
unset so the installation ID supplies the SPIFFE trust domain. Set
`WorkloadIdentity:PublicationDirectory` to an absolute, writable directory
separate from the workspace and signing key directory.
You can bind-mount a shared filesystem directory as the backend's
publication directory and serve it read-only from the HTTPS server. The
directory is the document root. For an issuer whose URL ends in `/oidc`,
Studio writes `oidc/.well-known/openid-configuration` and `oidc/jwks.json`
beneath it. Map both files to their exact extensionless discovery and
`.json` URLs. Serve them as `application/json` and configure the host
or CDN to refresh them promptly. Serve only the publication directory.

For GitHub Pages or a similar static host, point the publisher at a
dedicated export directory and configure your site's existing publishing
workflow to mirror both files on each change. For a Pages branch deployment,
put a `.nojekyll` file at the site root so Pages includes `.well-known`.
For a workflow deployment, include the dot directory in the uploaded site
artifact. A repository site can host the issuer under its repository-path
prefix. Mirror the export with that prefix stripped if Pages already adds
it when serving the site. Studio's publication clock measures the export
to the directory. Keep any mirroring and cache delay comfortably inside the
24-hour lead, and verify both public URLs and the staged key after each change.
If a provider requires a JSON content type and your static host cannot set
it on the extensionless URL, use an HTTPS host or proxy that can.

### Provider settings and probe

For each trust configuration, add `Kind`, `Project`, and `Environment` to
the existing `WorkloadIdentity:Targets:<target>` settings. Use the stable
Studio project ID, the declared environment ID and at least one exact
`Audiences:<index>` entry. Open the project's Settings and find **Workload
identity trust**. Select the target and audience, then copy its provider
blocks. Replace bracketed placeholders where a target ID is assigned by the
provider. The choices in this section are binding metadata for W1. The model
probe also uses a claimed deploy job for the selected project and environment.

| `Kind` | Provider setup and optional probe configuration |
|---|---|
| `aws` | Create the IAM OIDC provider and apply the generated trust policy to the role. Set `RoleArn` to that role. Use the AWS STS audience selected for that provider. |
| `google-cloud` | Create the workload identity pool, then run the generated provider command. Set `ProviderResource` to `//iam.googleapis.com/projects/<project-number>/locations/global/workloadIdentityPools/<pool-id>/providers/<provider-id>`. Grant the required workload permissions separately. |
| `azure` | Add the federated identity credential to the app registration or managed identity. Set `TenantId` and `ClientId`. Use the Entra exchange audience for the Azure partition. `Scope` defaults to the Azure Resource Manager resource scope. |
| `kubernetes` | Merge the generated JWT entry into the API server's AuthenticationConfiguration. Use the config version supported by your cluster. Apply the RoleBinding to an existing namespace Role with the intended permissions. Set `Namespace`, `RoleName` and the trusted HTTPS `ClusterUrl`. The caller needs permission to create a SelfSubjectReview. |
| `anthropic` | Enter the issuer and exact-match rule in the Claude Console. Set `IssuerId` and `ServiceAccountId` to the values used in the rule. For probe exchange set `OrganizationId`, `RuleId` and, when the rule covers multiple workspaces, `WorkspaceId`. |
| `openai` | Set up a custom OIDC Workload Identity Provider and a project service account mapping with the generated subject match. Set `IssuerId` to the identity provider ID and `ServiceAccountId` to the mapped account. |

For Google Cloud, Anthropic, or OpenAI, set `InlineJwks: true` on a target
to show an **Inline JWKS** block. Copy it into the target's uploaded key
set or save it as `jwks.json` for the Google Cloud command. When Anthropic
asks for the key array, supply the contents of `keys`. At each rotation the
Owner feed prompts you to upload the set while it includes both the active
and staged keys. Refresh the uploaded set again after the overlap ends to
remove the retired key.

The **Probe exchange** action requires the job ID and lease token of a
currently claimed deployment and that runner's enrolled credential. Submit
it while the lease is live. Studio clears the two credential fields on
submission. A runner can call the same probe over its authenticated
connection using the [probe HTTP contract](../security/overview.md#workload-identity-publication-and-trust-setup-wi-3).
Studio reports the target's acceptance or safe refusal code. It does not
show the returned credential. Keep existing credentials in service until the replacement has been
verified against the target.

## Federated deploy targets

Use the [issuer and trust setup above](#publish-workload-identity-metadata-and-configure-target-trust).
Install the updated Studio backend and deploy runner before enabling the
mode. Use a standard, non-edge container environment with an enrolled deploy
host and an immutable registry image. A schema 2 environment must declare a
single container step. In federated mode Studio uses that step's release image
and health check with the configured provider target. The adapter updates an existing service
or Deployment. Provision its runtime variables, secret references, registry
access and other settings on the target first. The adapter preserves those
settings during image updates. Existing Studio deploy-time secret delivery
continues on its existing paths. A federated job with host-only app settings,
Studio-managed telemetry, or a stop request reports
`federation-workload-unsupported`.

Set `CredentialMode: federated` under `WorkloadIdentity:Targets:<target>`
alongside `Kind`, `Project`, and `Environment`. Configure one federated
target per project and environment. Set `DeployAudience` to an exact value
from `Audiences` when the list has more than one distinct audience. A single
audience is used by default. Change settings with the deploy queue drained.
A job that already received a federated claim keeps that target when
reclaimed. Existing targets default to `stored-secret` and keep their
long-lived inventory warnings. Use stored credentials when the target
requires them.

| Kind | Deploy settings and target permissions |
|---|---|
| `aws` | Set `RoleArn`, `Region`, `ClusterName`, `ClusterUrl`, `Namespace`, `Deployment`, and `Container`. Use the AWS commercial partition. Add the IAM role to the EKS cluster through an access entry. Grant its identity read and patch permissions on the named Deployment. Install the cluster CA in the runner's trusted certificate store when needed. |
| `google-cloud` | Set `ProviderResource`, `CloudServiceAccount`, `CloudProject`, `Region`, and `CloudService`. Set `Container` when the Cloud Run service has more than one container. Allow the federated principal to impersonate the service account. Grant the account access to read and update the service and read the rollout operation, plus the required authority to act as the service's runtime identity. |
| `azure` | Set `TenantId`, `ClientId`, `Scope`, `ClusterUrl`, `Namespace`, `Deployment`, and `Container`. Use the Entra-enabled AKS API server's resource scope ending in `/.default`. Configure the app's access token lifetime to at most 60 minutes and grant its service principal read and patch permissions on the Deployment. |
| `kubernetes` | Set `ClusterUrl`, `Namespace`, `Deployment`, and `Container`. Configure the API server's Studio issuer, audience and exact SPIFFE subject from the generated trust setup. Grant the subject read and patch permissions on the named Deployment. Install the cluster CA in the runner's trusted certificate store when needed. |

Keep the runner clock synchronized. Configure a health URL for Kubernetes
targets when Studio should verify application health after the Deployment
accepts the image update. Cloud Run waits for its rollout operation before
checking health. A provider refusal is shown as a typed deploy failure. Use
the provider's own audit tools to diagnose its trust rule or permissions.

## Federate model API access for coding attempts

Configure the WI-2 issuer and WI-3 publication first. Upgrade Studio and the
enrolled Linux coding Runner together. The Runner needs a tmpfs mounted at
`/dev/shm` and a CLI version that supports its authentication mechanism in
the table below. This setup uses Studio-managed coding leases. It applies
to API billing in the provider organisation.

For each project and provider, configure one `WorkloadIdentity:Targets:<target>`
entry with `Kind` set to `anthropic` or `openai`, the stable Studio project ID
in `Project`, an `Environment` entry for the trust setup list, and one exact
`Audiences:0` value. Set `AttemptAuthMode` to `federated`. Set
`ProviderTokenLifetimeSeconds` to the lifetime configured at the provider.
Studio uses 600 seconds by default and supports 60 through 3,600 seconds.

In the provider, bind the signing issuer, audience and project subject
prefix from the project's workload identity trust row. Include the
trailing slash in the prefix `spiffe://<trust-domain>/run/<project-id>/`
so a similarly named project cannot match. New cards and attempts add
their own subject segments below this prefix. Grant the mapped account
access only to the API project or workspace and models it needs.
The OpenAI trust block translates the subject prefix into the
`openai.studio_project_run` attribute. Match the string value `true` for
that attribute in the service account mapping.

| CLI | Provider settings and exchange |
|---|---|
| Claude Code | Set `OrganizationId` and `RuleId`. Set `ServiceAccountId` when you want to require that exact account, and `WorkspaceId` when the rule covers more than one workspace. Claude Code uses native federation in regular headless mode and exchanges the JWT-SVID itself. Set the token lifetime on the federation rule. |
| Codex | Set `IssuerId` to the OpenAI API identity provider ID and `ServiceAccountId` to the mapped Platform service account. Set `TokenEndpoint` and `ApiBaseUrl` to the HTTPS token exchange URL and Responses API base URL published for the OpenAI Platform. Codex's command-backed model-provider auth invokes the Runner helper and passes the returned bearer credential to the Responses API. Codex's native federation rule applies to managed ChatGPT workspace access. |

Keep the existing host login during rollout. Run a card for each configured
provider and check the system log for `provider-auth` with
`mode=federated`, any removed variable names and a successful model
response. An invalid federation rule or unavailable issuer fails closed.
To fall back for a future attempt, remove `AttemptAuthMode` from that
target and restart Studio. Stored keys and subscription
logins continue to appear as long-lived in the credential inventory.

## SSH deploy certificates

On Studio, use the existing [host CA and Operations Server setup](./operator-agent.md).
Keep the CA private key in the owner-only file outside the workspace. Its
`.pub` file is the public trust anchor. Install the updated API and deploy
runner, and drain existing jobs before switching a target to certificates.
The runner and SSH target need OpenSSH and synchronized clocks.

Set these backend configuration keys under `DeploySsh:Targets:<host-id>`.
Use the target ID already used by the SSH deploy step and registered to the
enrolled run host. In environment variables, use double underscores in
place of colons.

| Key | Value |
|---|---|
| `CredentialMode` | `certificate`. Omit it or use `stored-key` for the long-lived SSH fallback. |
| `Login` | Dedicated, unprivileged deploy account. Use a distinct login on each target that trusts this CA. Studio enforces uniqueness across configured certificate targets and reserves `root` and `agent-operations`. |
| `Address`, `Port` | SSH address and port. Defaults are the target ID and port 22. |
| `HostTrust` | `certificate` by default. Use `known-hosts` for a server that can only present its pinned raw host key. |
| `HostPublicKey` | The target's verified Ed25519 SSH host public key, obtained out of band from the target administrator. |

Install the Studio CA public key on the server as
`/etc/ssh/studio-host-ca.pub`. Enroll the target's Operations Agent and
configure its `revokedKeysFile` to the path used by `RevokedKeys` below.
If the target already runs SM-6, reuse the CA and KRL paths in its existing
configuration. On a new target, use the SM-6 setup's initial KRL before
reloading SSH and verify that the Operations Agent can replace it.
Create the dedicated deploy login and grant it
access to the release directories, or to the Compose files and Docker socket
for a container deployment.

For host certificate trust, an operator session with the existing grant for
this host sends `{"kind":"deploy-host","publicKey":"<its Ed25519 host public key>"}`
to `POST /api/hosts/<host-id>/certificates`. Install the response's public
`certificate` on the target as `/etc/ssh/ssh_host_ed25519_key-cert.pub`.
Keep the receipt's `id` for revocation. Repeat before its 30-day expiry.
Set the following in `sshd_config`, before any existing `Match` block.
Use the existing host key path if it differs.

```text
HostKey /etc/ssh/ssh_host_ed25519_key
HostCertificate /etc/ssh/ssh_host_ed25519_key-cert.pub
RevokedKeys /var/lib/agent-operations/revoked.krl
```

In the fallback case use `HostTrust: known-hosts` with that same verified
public key and omit `HostCertificate`. With either host trust mode, add
the following block for the target's deploy login. Replace `deploy-site`
with its configured login. Give the login that name only on its own target
and restrict trust of the CA to the accounts that use it.

```text
Match User deploy-site
    TrustedUserCAKeys /etc/ssh/studio-host-ca.pub
    AuthorizedKeysFile none
    AuthorizedKeysCommand none
    AuthenticationMethods publickey
    PasswordAuthentication no
    KbdInteractiveAuthentication no
    DisableForwarding yes
```

Run `sshd -t` and reload the SSH service. Check the first deployment, then
remove the retired deploy key for this target from the runner's storage.
To revoke a deploy or host certificate, use the target ID and the
`certificateId` from the issuance audit with
`POST /api/hosts/<host-id>/certificates/<certificate-id>/revoke`. Confirm the
Operations Agent has installed the new KRL. Revocation blocks new
authentication. Connections already authenticated keep their existing lifetime.

## AGT-PROD exact DEV promotion

For `targetEnvironment: "agt-prod"`, follow the
[PROD promotion and rollback playbook](../agt-prod/promotion-and-rollback.md).
The private manifest binds the target-specific promotion authority and
readiness receipt. The `propose` operation validates the fresh exact
DEV qualification and PROD plan and requests the decision, without deploying.
A gated deploy reuses retained artifacts, checks the decision before the
switch and subsequent mutations, verifies edge and fleet evidence, and
records the outcome. A failed gated rollout can recover the captured
compatible server release even if API readiness had already passed, subject
to the original fenced recovery authority. Keep admission drained while
reconciling partial worker recovery.
