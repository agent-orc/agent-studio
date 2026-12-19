# Remote Task Server with local Agent Studio

Status: Phase A architecture delivered. Phase B slice B2 principal and scope
hardening was implemented by AGT-2730 on 2026-09-07. Phase B slice B4
(Windows fallback and switch tooling) was implemented by AGT-2735 on
2026-09-09; see the [Windows fallback runbook](setup/windows-fallback-runbook.md).
Gate 4 (connector security) was closed by AGT-2984 on 2026-09-29; see
[Current cutover gates](#current-cutover-gates).
The frozen-workspace rehearsal ran on 2026-09-25 and 2026-09-26. Its signed
evidence is in the AGT-2737 task results and the rehearsal Task Server store
at `/home/agent/rehearsal/agt2737-v2/overlay-store/migration-reports/agt2737-2026-09-26/rehearsal-evidence-2026-09-26.md`
(SHA-256 `d7055425a25dd5870c9fc6285f7c2c843e309a7f8281525c9b7106a645bc1952`). Both
Git-only and Git-plus-evidence imports matched their inventories. The
same-run fake CLI and review scenario passed with Studio BFF stopped on Linux
in the 2026-09-26 review round; see the task result `compose-full/scenario-compose-full.md`.
The review-round release matrix and remaining gates are in the signed task
result `review-fix-report.md`.
The production cutover has **not** run; the failed release gates below remain
closed until the scheduled maintenance window. See the
[single-host operator runbook](setup/single-host-task-server.md).

Robert approved a single-host rehearsal on `agent-runner-01` using Docker and
its existing reverse link. This is an explicit exception to the dedicated-VM
and WireGuard target described below, not evidence that those network and
host-isolation gates passed. A host outage takes Runner and Task Server down
together. Revisit the host split when Dossier AGT-W49 is decided.

## Purpose and scope

The Task Server and Orchestrator Engine move to Hetzner and run as independently
supervised services. Robert's Angular Agent Studio remains on Windows at
`[::1]:4011`. `agent-runner-01` reaches the Task Server without the current
reverse tunnel from the Windows machine. Closing, sleeping, or restarting the
Windows machine therefore does not interrupt remote execution.

This plan narrows the earlier "host the control plane" direction. It does not
host Angular, publish a public Studio origin, or make the Task Server an
internet service. It follows the component boundary in
[Distributed Agent Studio target architecture](../concepts/distributed-agent-studio-target-architecture.md)
and the packaged service and recovery contract in
[Task Server deployment and recovery](setup/task-server.md).

The historical Remote-ready kickoff was retired on 2026-07-19. Its binding
outcomes are retained in the current target architecture and ADR-0059 in the
[ADR archive](../system/architecture/decisions/adr-archive.md): one
authoritative Task Server, Git as the code channel, authenticated remote
transport, fenced Runner authority, and no direct remote filesystem writer.

## Proposed decisions

| Topic | Decision |
|---|---|
| Task Server host | Create a dedicated Hetzner VM named `task-server-01`. Do not co-host it with `agent-runner-01`. |
| Runtime | Docker Compose instead of systemd packages (2026-09-06). Run Task Server, Orchestrator Engine, backup, and the private TLS edge as Compose services from `deploy/compose/control-plane/`, installed and updated by `deploy/release/agent-orchestrator/{install,update,rollback}-docker.sh` or `agent-orchestrator-setup --mode control-plane --target docker`. Reason: the same published images and the same guided installer as the local stack, one artifact family instead of a second systemd-only packaging path. Do not deploy the all-in-one legacy `OrchestratorApi` as the target service. See [control-plane-docker.md](setup/control-plane-docker.md). |
| Studio location | Keep Angular and a small loopback-only Studio connector on Robert's Windows machine. Do not serve Angular from Hetzner. |
| Private transport | Use WireGuard between `task-server-01`, `agent-runner-01`, and Robert's Windows device. The Task Server edge listens only on the WireGuard address; Kestrel remains on VM loopback. |
| Application authentication | Use distinct, revocable bearer credentials for the Studio connector and Engine. Each Runner uses its enrolled bearer or mutual TLS on the host identity listener. Enforce authorization on reads, mutations, management routes, and event streams. `X-Client-Id` remains audit attribution only. |
| Task data | Copy the complete `agent-taskboard-workspace`, including `.git`, to a frozen migration source on the VM. Import it into the standalone Task Server only after exact inventory and backup gates pass. |
| Authority | The remote Task Server is the sole writer after cutover. The copied workspace and Windows store remain frozen recovery material, never a second live Task Server. |
| Fallback | Keep an exact-version Windows Task Server and Studio connector profile pre-installed, with a recent verified backup locally available. Rehearse the full switch back in less than 15 minutes before production cutover. |

These decisions are a package. Co-hosting the control plane with the Runner or
using one shared bearer token would invalidate the threat model below.

For D5 deployment, select exactly one authority backend. In the remote profile,
the standalone Task Server SQLite database is authoritative; point the Engine,
Studio connector, and all runner hosts at its authenticated `/api/v1` routes.
Keep the local `OrchestratorApi` task runner disabled against those same task
identities. A local compatibility deployment instead uses the file-backed
Task Server and its shared run lease for local and remote execution. Do not
dual-write SQLite and `task.json` as peer stores. Cutover requires the existing
inventory, backup, freeze, import, and rollback gates; this slice does not
assert that a production cutover has occurred.

## Why a dedicated VM

A compromised Runner is an explicit threat, not only an availability failure.
On a shared VM, a root-level Runner compromise can read Task Server data,
service credentials, backups, and systemd configuration regardless of normal
Unix user separation. It can also starve or kill the control plane.

A dedicated small VM provides:

- a host boundary between execution-plane credentials and control-plane data;
- independent reboot, update, resource, and backup lifecycles;
- a firewall policy with no Runner toolchain, repository deploy key, or coding
  agent credential on the Task Server host;
- a meaningful revocation path for a compromised `agent-runner-01`.

Start with 2 vCPU, 4 GiB RAM, and a separately monitored data volume sized from
the measured workspace plus three backup generations. CPU and storage are
capacity starting points, not a purchasing commitment. The Phase B
infrastructure task records measured disk use and adjusts the volume before
installation.

## Target topology

```text
Robert's Windows device
  Angular Studio [::1]:4011
          |
          | same-origin /api and /hubs
          v
  Studio connector [::1]:5031
  injects Studio credential, enforces Origin and CSRF
          |
          | HTTPS over WireGuard
          v
task-server-01, dedicated Hetzner VM
  wg0:443, private TLS edge only
          |
          | loopback HTTP
          v
  Task Server 127.0.0.1:5071  <->  Orchestrator Engine
  systemd + SQLite state + verified backups
          ^
          |
          | HTTPS over WireGuard, Runner credential
          |
agent-runner-01
  Agent Runner systemd service
  repository clones and worktrees
  no Task Server filesystem access
```

The local connector preserves the existing Angular same-origin shape and lets
the stable frontend keep using its loopback backend target. It is a stateless
credential and transport boundary, not a task authority. In remote mode it
forwards to the WireGuard origin. In fallback mode it forwards to the Windows
Task Server on a different loopback port.

The connector is the OrchestratorApi connector profile
(`OrchestratorApi__Profile=connector`, `backend/Features/Connector/`), decided
by AGT-2731 and hardened for gate 4 by AGT-2984. `studio-bff` only forwards
`/api/v1` and `/hubs` with a token file and has no Origin, CSRF, or protocol
negotiation; it remains the legacy local-fallback forwarder, and
`switch-upstream.ps1` refuses to point it at a remote upstream.

## Network design

### WireGuard instead of a persistent SSH forward

WireGuard is the recommended client path for both Studio and Runner:

- it reconnects after Windows sleep and restart without a long-running SSH
  forwarding process;
- one private address and DNS name serve Studio, Runner, and operations;
- each device has a separately revocable network key;
- `agent-runner-01` reaches the control plane directly and no longer depends on
  a tunnel initiated by Robert's machine;
- the API still has no listener on the VM's public interface.

A persistent local SSH forward remains a viable emergency administration path,
but is not the normal data path. It should not become a second, unmonitored
production route.

WireGuard is network admission, not application authentication. A stolen
WireGuard key must not be enough to read or mutate tasks.

### Listener and firewall contract

- Kestrel listens on `127.0.0.1:5071` only.
- The TLS edge listens on TCP 443 bound to the `wg0` address only.
- The public interface has no TCP listener for the API, Studio, health, or
  management endpoints.
- Hetzner Firewall and `ufw` both default-deny inbound traffic.
- `ufw` permits TCP 443 only on `wg0`.
- Public UDP permits only the WireGuard handshake port. Public SSH remains an
  administration surface restricted to Robert's known source range or an
  existing bastion. No public rule permits 80, 443, 5030, 5031, or 5071.
- IP forwarding is off. WireGuard peers receive only the single Task Server
  route, not general VM or home-network access.
- Private DNS maps a non-public name to the WireGuard address. TLS uses a
  private CA trusted by the two clients, or an explicitly pinned certificate.
  Certificate expiry and rotation are monitored and rehearsed.

Phase B must prove the binding with `ss`, `ufw status`, Hetzner Firewall
inspection, a public-interface connection test, and a WireGuard-interface
connection test. A wildcard bind such as `0.0.0.0` or `[::]` fails the gate.

## Authentication and authorization design

The first deployment selected bearer principals over WireGuard with TLS.
WI-7 adds mutual TLS for enrolled hosts while keeping that bearer path during
migration. With WI-D1 A1 and WI-D2 cloud-first, the W4 host uses a locally
generated key and a Studio-issued or standalone Task Server-issued X.509-SVID
for `spiffe://<td>/host/<host-id>`. The certificate lives for 24 hours and the
host renews from half-life. The issuing listener checks the same SM-9
principal, role and project binding that apply to the bearer's requests.
Studio connector and Engine connections continue to use distinct bearer
principals. See the [host setup](setup/networked-task-server.md#host-identity-with-mutual-tls-wi-7).

Task Server now maps `AUTH=bearer` onto distinct persisted principals with
server-side hash-only credential storage and route scopes. Packaged setup
creates separate Studio and Engine bootstrap files, while host setup exchanges
the protected join credential for one bound Runner credential:

| Principal | Credential location | Allowed authority |
|---|---|---|
| `studio-robert-windows` | Windows Credential Manager, read only by the loopback Studio connector | Read allowed resources and perform normal Studio task and orchestration mutations. No Runner lease, credential administration, restore, or server lifecycle authority. |
| `agent-runner-01` | Root-owned Runner credential file with service-group read access | `runner.claim`, `runner.lease`, `runner.logs`, `runner.events`, `runner.artifacts`, and `runner.completion` for its own Runner identity. |
| `orchestrator-engine` | Root-owned Task Server host credential file | Only orchestration claim, renewal, stage completion, and required resource reads. |
| `break-glass-owner` | Offline operator secret, not loaded by Studio or Runner | Identity rotation, restore, maintenance, and emergency revocation. |

Requirements:

1. Every API read and mutation requires an authenticated principal, except the
   minimal non-secret liveness response and protocol negotiation.
2. `/hubs` negotiation, connection, subscription, and reconnect use the same
   authenticated Studio principal.
3. Unsafe Studio methods require connector-issued CSRF proof. The connector
   accepts only the exact local Studio Origin and rejects unexpected Host and
   WebSocket Origin values.
4. The Studio bearer never reaches Angular, browser storage, task content, or
   logs. The connector injects it after the local browser boundary.
5. Tokens are at least 256 bits, one-time reveal, hash-only at rest on the
   server, scoped, expirable, independently revocable, and rotated with an
   overlap-and-prove procedure.
6. The authenticated principal is the authorization input. `X-Client-Id` is
   stored separately as attribution and never changes the decision.
7. `X-Client-Id` only identifies an unauthenticated caller and returns 401 on
   protected routes. A Runner using either credential mode receives 403 on a
   Studio, management, or other Runner identity's mutation.

The old `TaskServer:RequireAuthentication` plus `StudioBearerToken` and
`RunnerBearerToken` profile maps into the principal model only as a deprecated
migration bridge. It has an explicit post-Phase-B removal note. Production uses
a distinct revocable credential for each Runner, never a Runner-family shared
secret.

## Threat model

| Attacker | Capability assumed | Controls | Residual risk and response |
|---|---|---|---|
| Internet attacker | Can scan and send arbitrary traffic to the public VM address | No public API listener; Hetzner Firewall plus `ufw`; WireGuard handshake only; SSH source restriction; application auth still required after VPN admission | A WireGuard or SSH implementation flaw remains possible. Patch both hosts and alert on handshake and login anomalies. |
| Compromised Runner | Has `agent-runner-01` WireGuard key, scoped Runner token, repository deploy keys, and coding-agent credentials | Dedicated Task Server VM; no shared filesystem; Runner route scopes; fenced leases; per-identity audit; no management or arbitrary task mutation; immediate revocation of Runner token, WireGuard peer, and repository keys | The attacker can act within an already authorized run and may exfiltrate code available to that Runner. Revoke, fence the host, quarantine active attempts, and require positive no-overlap proof before reissue. |
| Stolen Robert device | May obtain the WireGuard key and, if the device is unlocked or decrypted, the Studio credential | Full-disk encryption; Windows Credential Manager; auto-lock; Studio token has no break-glass authority; separate revocation of VPN peer and Studio token; short session and credential audit | An unlocked compromised device can perform Studio-authorized actions. Revoke both credentials, review audit, rotate affected secrets, and restore from verified evidence if unauthorized mutations occurred. |

The design does not claim to protect Task Server plaintext from root compromise
of `task-server-01`. That event requires host isolation, credential rotation,
and restore to a clean VM from an off-host verified backup.

## Data and backup layout

The immutable release stays under `/opt/agent-orchestrator/<version>`.
Configuration and credentials stay under `/etc/agent-orchestrator`. Active
Task Server state, migration evidence, and local backup staging stay under
`/var/lib/agent-orchestrator`. None of these paths is a product source checkout.

The Windows `agent-taskboard-workspace` is copied over SSH with `.git`, task
metadata, prompts, timelines, results, and hidden application metadata intact.
It is staged on the VM as a migration source and becomes read-only after the
final copy. The standalone Task Server imports durable authority into its
SQLite store. The staged Git workspace remains migration and rollback evidence;
it is not mounted by the Runner and is never a second live writer.

Backup policy before cutover:

- one frozen filesystem archive of the Windows workspace, including uncommitted
  files, with a SHA-256 manifest;
- one `git bundle` or equivalent full-ref export plus `git fsck --full`
  evidence;
- one Task Server pre-import backup created by the migration endpoint;
- one restore-verified off-host copy outside `task-server-01`;
- one restore-verified copy staged for the Windows fallback.

After cutover, the Task Server backup timer creates integrity-checked SQLite
backups and sends them to separate off-host storage. Its five-minute setting is
a capture interval, not an achieved recovery point. The recovery point depends
on the age of the newest verified off-host full set at loss time and must be
measured in a restore rehearsal using the
[installation recovery workflow](./setup/installation-recovery.md). The timer's
SQLite snapshot does not include cold payloads or content objects (task file and artifact
content above the inline limit, AGT-3320); full backup sets carry both. The exact interval is accepted only after a
load and restore rehearsal shows it does not disrupt lease renewal or
completion. The Windows standby regularly receives and verifies the newest
backup but never opens it while the remote server is authoritative.

## Current cutover gates

These are the remaining Phase B gates and the delivered milestones whose
production evidence must be attached before cutover:

1. **Studio API coverage, core-attach path closed by AGT-2983.** Every Studio
   route is classified as Task Server, local dev-seat helper, or retired, and
   the 27 P0 core-attach operations (login, board, workspaces and projects,
   the seven task lifecycle verbs and the single-task read, orchestrator
   context, sessions and chat, runner status, and the live-update hub) now
   call their versioned Task Server routes from Angular, so detached-Studio
   acceptance has no unowned request left. The local OrchestratorApi profile
   keeps serving those same versioned paths from its legacy handlers until
   cutover (`backend/Host/StudioV1LegacyRouteAlias.cs`); with
   `TaskServer:BaseUrl` set the legacy `/api` handlers are closed and the plane
   proxy forwards the versioned paths to the standalone Task Server, while
   `/hubs/v1/studio` stays on the local hub. Across the other three bundles,
   296 Task Server-owned operations have a matching standalone v1 handler and
   50 do not; those 50 remain cutover blockers under the route-ownership gate.
   See
   [Route inventory snapshot](#route-inventory-snapshot) below.
2. **Current workspace migration acceptance, implementation delivered by B3.**
   The standalone CLI and management API now inventory and import canonical
   `task.json` data, use `job.json` only as a compatibility fallback, enforce
   exact post-import counts, retain orphaned history as reported degradation,
   and persist signed import reports. The remaining acceptance step is an
   operator-run inventory and import against a frozen copy of the Windows
   workspace, followed by attaching both reports and their per-project and
   per-state counts to the D7 cutover card.
3. **Windows fallback artifact, closed by B4.** The control-plane release now
   also publishes a `win-x64` package (`publish-windows` in
   `.github/workflows/release.yml`) with a version-matched Windows service
   installation for all three components and a cross-platform full-backup
   restore path; see the [Windows fallback runbook](setup/windows-fallback-runbook.md).
4. **Connector security, closed by AGT-2984 on 2026-09-29.** The connector
   profile now meets every gate-4 condition. Evidence is in the AGT-2984 task
   results.
   - **Credential storage.** The Studio credential is read only from Windows
     Credential Manager (`Connector:CredentialTarget`, default
     `AgentStudio/TaskServer/studio-robert-windows`, written by
     `deploy/windows/studio-connector/set-studio-credential.ps1`). On Linux it
     is read from an owner-only file (mode 0600 or 0400, no symbolic link;
     `Connector:CredentialFile`). A credential value in configuration or an
     environment variable (`Connector__BearerToken`, `TaskServer__AuthToken`,
     `STUDIO_AUTH_TOKEN`, and similar) stops the boot. Angular never sees
     the credential. The connector re-reads the store every
     `Connector:CredentialRefreshSeconds` (default 5) and immediately after an
     upstream 401. A changed value is proven by a fresh attach before use, so
     overlap-and-prove rotation needs no restart. Each request snapshot carries
     the credential together with the revision it was read under, and the
     attach cache is keyed by that pair, so a handshake made with the old
     value can never vouch for a value rotated in between.
   - **Origin and CSRF.** Browser requests are accepted only from the loopback
     Studio origins `http://localhost:4011` and `http://[::1]:4011`, or from
     the validated loopback list in `Connector:StudioOrigins`. Mutations and
     WebSocket upgrades from a foreign Origin, or without one, are refused.
     Every mutation needs a live connector session and its CSRF token (cookie
     plus `X-CSRF-Token`). A token is rejected with any other session, after
     logout, after an upstream switch, and after the 12-hour session lifetime.
     A same-origin read (`Sec-Fetch-Site: same-origin`) starts the session, so
     Angular needs no connector-specific bootstrap. SignalR negotiate needs the
     exact Origin and a session but no CSRF header, because it changes no
     state. Every other hub POST needs CSRF.
   - **Protocol negotiation.** The connector attaches through the new
     authenticated `POST /api/v1/protocol/attach`. It offers its `/api/v1` and
     Studio hub ranges. The Task Server answers with the highest common
     version of each, the hub path (`/hubs/v1/studio`), and the principal.
     Otherwise it refuses: a non-Studio credential, a range mismatch, or an
     empty range, each with an operator-readable reason. The connector
     re-checks the answer against its own ranges and route inventory.
     Forwarded requests carry the negotiated version. Refusals are answered
     `503 connector-attach-refused` with the reason and appear in `/readyz`.
     Contract tests: `task-server.Tests/StudioAttachTests.cs` and
     `backend.Tests/Operations/ConnectorSecurityPolicyTests.cs`.
   - **Route coverage.** `ConnectorProfileTests.Every_task_server_owned_inventory_route_is_forwarded_to_its_target`
     walks all 346 Task Server-owned operations in `routes.json` (309 when
     AGT-2984 closed the gate; AGT-2983 added the versioned core-attach routes). It sends
     each through the connector and asserts the upstream received it at its
     approved target route with the Studio credential. The walk found, and
     AGT-2984 fixed, a dropped project value for parameters embedded in a
     literal segment (`workbench:{project}`).
   - **Negative matrix.** `backend.Tests/Operations/ConnectorNegativeMatrixTests.cs`
     runs absent bearer, invalid bearer, cross-origin, missing-Origin, CSRF
     (missing, cross-session replay, replay after logout), and API and hub
     protocol mismatch against a real `task-server.dll` in bearer mode.
     `scripts/scenario.sh --target inproc --level full` writes the result as
     `connector-negative-matrix.md` and `.json` into the deployment regression
     scenario evidence bundle.

5. **Standalone review loop with the engine, scenario added by AGT-3061
   (AGT-W65 I11).** Before cutover the standalone Task Server must run the
   whole loop with the Orchestrator Engine as the only decider:
   coding, rejected review, a fix round on the reviewed delivery with the
   findings as its prompt, passed review, integration, and Human Review,
   without an operator call. The precondition scenario is
   `orchestrator-engine.Tests/StandaloneReviewLoopCutoverTests.cs`. It runs
   the real engine service over authenticated HTTP against the Task Server,
   and asserts that every settlement applied a typed engine decision and that
   no actor other than the hosts and the engine wrote during the loop. Its
   escalation scenarios pass a source-bundle-only delivery and a delivery
   pushed to another remote; each escalates in exactly one settlement without
   queueing an integration (`IntegrationSourcePolicy` classifies the source).
   The permit path refuses what the claim path refuses for a pinned runner or
   a full project (`HostOrchestratorStoreTests.Permit_path_refuses_pinned_runner_and_full_project_like_the_claim_path`).
   Production configuration needed for the loop:
   - Register the project repository with the `reviewed-publication` delivery
     policy.
   - Store the project flow definition.
   - Store the project review plan
     (`PUT /api/v1/orchestration/projects/{projectId}/review-plan`). Coding
     completion seals it into the review subject.
   - Run one runner service with `RUNNER_ROLE=integration`. It claims accepted
     deliveries under the project's publication lease
     (`POST /api/v1/integrations/claims`), renews the lease while it
     publishes (`POST /api/v1/integrations/{id}/lease/renew`), pushes only to
     the registered project repository, and reports the published tip.

   Attach the scenario run of the release candidate to the D7 cutover card.

No API listener may open on `wg0` until Studio route ownership is complete and
the Task Server, Agent Host, Studio BFF, and connector authentication paths pass
their negative tests. The connector's part of that condition is the negative
matrix above; attach it from the release candidate's scenario evidence.

### Route inventory snapshot

[`docs/studio-route-ownership/routes.json`](../studio-route-ownership/routes.json)
is the generated source of truth; regenerate it with
`node docs/studio-route-ownership/build-inventory.mjs --write` after any
frontend `HttpClient`/`sessionFetch`/`EventSource`/SignalR call or backend
`MapGroup("/api/...")` change, and a repository test fails on drift (see
"Guard test" below). This snapshot is current as of 2026-10-13, regenerated
from the current frontend calls, OrchestratorApi endpoint groups, standalone
Task Server v1 routes, and public-demo denial boundaries after AGT-2983
switched the core-attach call sites (earlier reconciliations:
AGT-2731, AGT-2754 connector profile, AGT-2756 task detail and host control,
AGT-2757 operations and insight, AGT-2758 administration and long tail,
AGT-2835):

| Metric | Count |
|---|---:|
| Frontend operations (total) | 456 |
| — `/api` operations | 455 |
| — `/hubs` operations | 1 |
| Classified `task-server` | 346 |
| Classified `dev-seat` | 110 |
| Classified `retired` | 0 |
| Backend `/api` `MapGroup` groups | 31 |
| Frontend operations already calling `/api/v1/*` or `/hubs/v1/*` | 70 |
| `task-server` operations with a matching standalone v1 handler | 296 |
| `task-server` operations still needing a v1 route (`d4bRoutesToAdd`) | 50 |
| of which in the P0 `core-attach` bundle | 0 |

Every frontend operation is classified (0 unclassified, 0 retired), which
satisfies the "classify every Studio route" half of gate 1 above. `v1Status`
is derived by matching each Task Server-owned operation's `targetRoute`
against the routes registered under `task-server/`; route parameter names do
not affect the match. The 50 `must-add` operations are the remaining work,
sized and bundled by `docs/studio-route-ownership/routes.json`
`d4bEstimate.bundles` (`task-detail-and-hosts` 29,
`operations-and-insight` 9, `administration-and-tail` 12). The public-demo
execution inventory and read allowlist remain separate denial boundaries:
appearing there does not change route ownership or prove that the standalone
Task Server implements a route.

Compared with the previously committed 433-operation snapshot, the current
frontend extractor finds 22 additional call shapes, and AGT-3032 adds
`POST /api/v1/studio/orchestrator/sessions/archive`. The classification also
restores `GET /api/search/repository` to the dev seat because it reads the live
checkout. The connector pins this inventory by checksum and by its 110/346
split (`ConnectorRouteInventory.cs`) and forwards exactly the classified
inventory: an operation added later is not forwarded until it is classified
and that checksum is updated with it.

#### Operations still blocking cutover

These are the 50 Task Server-owned frontend operations for which no matching
standalone v1 route is registered. The table groups related operations to keep
the cutover remainder reviewable. "Owner" is the calling frontend area; the
reason is the same unless stated otherwise: the generated `targetRoute` has no
method-and-shape match in the standalone Task Server.

| Feature area | Operations | Owner | Reason |
|---|---|---|---|
| Admin telemetry | `GET /api/admin/git-telemetry` | Shared frontend services | No standalone v1 target. |
| Remote-host cleanup | `POST /api/clients/retired/purge` | Remote hosts | No standalone v1 target. |
| Project knowledge and chat | `GET /api/projects/{project}/areas`<br>`GET /api/projects/{project}/areas/{id}/glossary`<br>`GET /api/projects/{project}/chat-metadata` | Project hub; Orchestrator | No standalone v1 targets. |
| Project execution and policy | `PUT /api/projects/{project}/automatic-failure-continuations`<br>`GET /api/projects/{project}/execution`<br>`DELETE, PUT /api/projects/{project}/execution/override`<br>`POST /api/projects/{project}/execution/proposal`<br>`PUT /api/projects/{project}/integration-gate-review-reuse`<br>`POST /api/projects/{project}/model-migrations/apply`<br>`GET /api/projects/{project}/operator-sweeps`<br>`POST /api/projects/{project}/operator-sweeps/{sweep}/pause`<br>`POST /api/projects/{project}/operator-sweeps/{sweep}/resume`<br>`PUT /api/projects/{project}/review-follow-up`<br>`PUT /api/projects/{project}/review-round-budgets` | Project hub; Shared frontend services | No standalone v1 targets. |
| Tag governance | `GET /api/projects/{project}/tag-proposals`<br>`POST /api/projects/{project}/tag-proposals/{id}/decision`<br>`GET /api/projects/{project}/tags` | Shared frontend services | No standalone v1 targets. |
| Runner and search insight | `GET /api/runner/project-chat/status`<br>`GET /api/search/stream`<br>`GET /api/usage/cockpit` | Shared frontend services; Studio shell | No standalone v1 targets. |
| Task detail and lifecycle | `GET /api/tasks/{taskId}/core`<br>`POST /api/tasks/{taskId}/decision`<br>`POST /api/tasks/{taskId}/decision/reopen`<br>`GET /api/tasks/{taskId}/delivery-claim`<br>`GET /api/tasks/{taskId}/details/{resource}`<br>`POST /api/tasks/{taskId}/failure/continue`<br>`GET /api/tasks/{taskId}/files/{path*}/history`<br>`POST /api/tasks/{taskId}/integration/retry`<br>`GET /api/tasks/{taskId}/result-history`<br>`GET /api/tasks/{taskId}/result-history/{versionId}`<br>`POST /api/tasks/{taskId}/review-priority`<br>`GET /api/tasks/{taskId}/review-projection`<br>`PUT /api/tasks/{taskId}/waits-on`<br>`GET /api/tasks/commit-owner/{sha}` | Shared frontend services | No standalone v1 targets. |
| Host management and provider sign-in | `GET /api/v1/management/host-releases`<br>`GET /api/v1/management/links`<br>`POST /api/v1/management/links/{clientId}/{action}`<br>`POST /api/v1/management/links/{clientId}/reconnect`<br>`POST, GET /api/v1/management/remote-hosts/{hostId}/claude-sign-in[/{handle}]`<br>`POST, GET /api/v1/management/remote-hosts/{hostId}/codex-sign-in[/{handle}]` | Remote hosts | The frontend path is versioned, but only OrchestratorApi currently maps it; the standalone Task Server does not. |
| Watcher | `GET /api/watcher/cases`<br>`GET /api/watcher/proposals`<br>`POST /api/watcher/proposals/{proposalId}/decision`<br>`GET /api/watcher/status` | Shared frontend services | No standalone v1 targets. |
| Workspace migration policy | `PUT /api/workspaces/{workspaceId}/auto-apply-model-migrations` | Shared frontend services | No standalone v1 target. |

All 27 P0 core-attach operations do have matching versioned routes, and
`docs/studio-route-ownership/core-attach-cutover.test.mjs` fails if their
legacy `/api` or `/hubs/jobs` call sites return.

How each former blocker was closed, and what was verified against the Task
Server before switching:

- **Login ×5, board, workspaces and projects ×4, runner status, runner chat
  GET/POST and attachment GET, task lifecycle ×7:** Angular calls the
  `targetRoute` from `routes.json` unchanged. Task calls that know only a task
  id and watch path address `/api/v1/projects/-/tasks/{taskId}` (the Task
  Server's unscoped-project token); the task detail read uses the project name
  when the caller has one. The Task Server now resolves the `{projectId}`
  segment of the task routes by project id or project name.
- **Single-task detail read** (`GET /api/v1/projects/{projectId}/tasks/{taskId}`):
  not absent, contrary to the earlier note here. The general v1 task read in
  `task-server/TaskServerEndpoints.cs` already served it with the board's
  `TaskDto` under the `tasks:read` scope; a second bare GET in
  `StudioEndpoints.cs` would have made the route ambiguous. AGT-2983 pins it
  with `task-server.Tests/StudioTaskDetailContractTests.cs` (Studio principal,
  anonymous and wrong-scope denial, project id, name and `-` addressing).
- **Orchestrator context digest and refresh, session list:** the generator
  guess `orchestrator/context/{contextKey}` was not a Task Server route: the
  Task Server maps one route per context shape
  (`/api/v1/studio/orchestrator/context/{global,project:{p},task:{p}/{t}}[/refresh]`),
  and the connector matched `{contextKey}` as one path segment, so a
  two-segment `task:{p}/{t}` digest never reached the Task Server. Angular now
  calls each shape on its own literal route, `routes.json` lists those six
  routes, and the connector maps and forwards each of them
  (`ConnectorProfileTests`). `core-attach-cutover.test.mjs` fails if a Studio
  orchestrator route no longer matches a pattern mapped in
  `task-server/StudioEndpoints.cs`. A Dossier (`workbench:{p}/{k}`) digest
  composes the local repository's Dossier descriptors, which the Task Server
  does not hold, so it stays the dev-seat read
  `/api/orchestrator/context/workbench:{projectId}/{workbenchKey}[/refresh]`
  that the connector answers locally, like the other workbench routes. The
  session list matches `/api/v1/studio/orchestrator/sessions`.
- **Workbench orchestrator turn:** the generator guess had no Task Server
  owner. The only similar route, `POST /api/v1/orchestrator-contexts/projects/{p}/workbenches/{w}/turns`,
  is the machine transcript-persistence contract with a different body.
  AGT-2983 added `POST /api/v1/studio/orchestrator/sessions/workbench:{project}/{workbenchKey}/turns`,
  which records the operator prompt as a user turn on the workbench context
  and emits the Studio stream event, like a project chat message.
- **Live updates:** `/hubs/v1/studio` is the Task Server's `TaskServerStudioHub`
  (`task-server/Program.cs`). The connector now maps its hub proxy from the
  inventory path instead of a hard-coded `/hubs/jobs`.

Still open after gate 4 closed (AGT-2984 did not add it): neither the
connector nor `studio-bff` relays the nested human Studio session
(`X-Studio-Session-Token` or the `ts-studio-session` cookie), so
change-password and logout reach the Task Server without a session. AGT-2983
fixed `studio-bff` so its shared upstream handler no longer keeps a cookie jar,
which had replayed the last login's Task Server session for every caller.

#### Guard test

`docs/studio-route-ownership/routes-inventory.test.mjs` regenerates the
inventory from the current frontend and backend source and fails if the
result differs from the committed `routes.json`, or if any frontend call
site extract-routes.mjs can see is missing from `frontendEvidence`. Run the
three dossier tests with
`node --test docs/studio-route-ownership/routes-inventory.test.mjs docs/studio-route-ownership/build-inventory.test.mjs docs/studio-route-ownership/core-attach-cutover.test.mjs`.
`docs/studio-route-ownership/core-attach-cutover.test.mjs` pins the 27
core-attach operations on their versioned routes (no legacy call site, every
versioned key present with `v1Status: exists`, an empty `core-attach` bundle,
and no legacy URL literal in a non-HttpClient helper).
`docs/studio-route-ownership/build-inventory.test.mjs` covers the generator's
path/query normalization directly, including three call shapes
(`` `${this.baseUrl}/cases${query}` ``, `` `${this.baseUrl}/proposals${query}` ``,
and `` `/api/search/stream?${params.toString()}` ``) that previously produced
malformed routes such as `/api/watcher/cases{query}` and a literal `{toString}`
query key.

## Post-processing without an attached Studio

### Concept decision

Moving task state to the remote Task Server and moving post-step execution are
two migrations. The former removes the Windows workspace as the task database.
It does not make Git, build, test, lint, or model work executable on the Task
Server. Repository work belongs on a fenced Agent Host. Pure verdict and lane
policy belongs in the remote control plane.

| Owner | Responsibilities |
|---|---|
| Task Server | Own task and RunAttempt state, immutable ReviewSubjects, post-step plans, review-cycle epochs, retry budgets, authoritative lane transitions, idempotency, and integration commands. It never starts a project process or reads a host checkout. |
| Orchestrator Engine | Evaluate persisted, normalized facts through the public Task API and request one bounded action. It owns no task files, checkout, or attempt authority. |
| Agent Host | Materialize the exact fenced subject, execute checkout-bound Git, build, test, lint, and model work, and report typed facts plus content hashes. It cannot move a lane or create a replacement coding run directly. |
| Operator | Keep explicit acceptance, destructive override, unresolved conflict, credential, and break-glass decisions. Studio is one client for these decisions, not an execution dependency. |

The Angular process is already irrelevant to execution. The compatibility
dependency is the legacy `OrchestratorApi` process and its local
`TaskRepository`. `AutoReviewPostProcessingWorker` reads a card from that
filesystem, `ReviewDecisionOrchestrator` runs the chain, and the same process
writes decision and lane state into task folders. Canonical Remote attempts
must use Task Server records instead.

### Placement rule and current dependency map

A step is **host-capable** when every side effect can be scoped to an immutable
repository subject, a disposable checkout, declared credentials, and a typed
result envelope. A step is a **server decision** when it only combines persisted
facts and chooses a transition. A step remains **backend-bound** when it reads
the legacy workspace registry or mutates paths outside a fenced project
checkout without an API contract. A deferred step may have an operator or Task
Server trigger and still use a host executor.

| Concern and affected steps | Current paths, services, and serialization |
|---|---|
| Catalogue and ordering | `backend/Features/Pipeline/PipelineCatalogue.cs` defines standard, UI, concept, drift, and abort steps. `PipelineExecutionLog.cs` writes card-local `pipeline-execution.json`. |
| Coordinator and decision | `backend/Features/Runner/AutoReviewPostProcessingQueue.cs` owns the in-process worker and capacity semaphore. `ReviewDecisionOrchestrator.cs` owns `_tickGate`, `_postProcessingGitGate`, `GuardedMoveJob`, review-cycle files, and reads of `status.md`, `results/`, and `completion-acceptance.json`. `CompletionGate.cs` contains the completeness policy. |
| Aspects and grade | `AspectRunnerService.cs` uses a per-card `SemaphoreSlim`, prompt and CLI services, and task-folder evidence. `backend/Features/Review/CodeReviewStepService.cs` writes the grade report. |
| Build, lint, and radar | `BuildTestGateRunner.cs` owns static `ProcessGate`, machine `flock`, `RemoteGate`, and disposable review roots. `LintScssRunner.cs` starts stylelint below `<repo>/frontend`. `RegressionRadarService.cs` reads the repository SHA range. |
| Worktree, integration, and conflict | `ProjectRunner.cs` owns `_integrateLock`; `WorktreeTaskLifecycle.cs` records containment; `runner/GitWorkspace.cs` owns process-wide `GitMetadataGate`. Inputs include the active checkout, task ref, integration ref, and pipeline log. |
| Accepted integration | `TaskTransitionService.cs` calls `CommitAttributionService.cs` and `MergeIntoDevelopRunner.cs`. The latter owns `_mergeGate` and `_pushGate`; `IntegrationPushQueue.cs` and `IntegrationPushWorker.cs` own deferred retry. Evidence is under the card's `post-steps/`. |
| Wiki producers | `WikiMaintenancePostStepRunner.cs`, `WikiLearningsPostStepRunner.cs`, and `AgentsWikiSyncPostStepRunner.cs` mutate managed repository documentation. `ManagedProjectArtifactCommitService.cs` serializes publication per repository. |
| Task spawn | `TaskSpawnerPostStepRunner.cs` invokes a local one-shot model call and `TaskMutationService`; `SpawnedTaskLedger.cs` writes card metadata. |
| Drift | `backend/Features/Drift/DriftPostStepRunner.cs` reads `TaskRepository/projects/<project>`, repository content, lanes, and prior `logs/drift/*.md`; dimension services and `DriftReportStore` remain workspace-bound. |

File names without an explicit directory above are below
`backend/Features/Pipeline/` or `backend/Features/Runner/` as indicated by the
concern.

### Standard post-step classification

| Step | Current local dependencies and locks | Target and required contract | Order |
|---|---|---|---:|
| `post-orchestrator-review` | Card body, status, CLI tail, results inventory, completion acceptance, review-cycle counter, `CompletionGate`, and `PipelineExecutionLog`. | **Server decision.** For canonical Remote Review, the Task Server now accepts only normalized fenced report facts and keeps the card in Auto Review through cleanup. Legacy card completeness still needs a structured fact migration. | S1, Remote delivered |
| `post-build-test-gate` | Watched repository path, exact SHA, `BuildProfile`, mode, timeouts, `ProcessGate`, machine `flock`, optional SSH bridge, and disposable review root. | **Host-capable.** Create an immutable GateSubject/GateAttempt with RunAttempt ID, repository source, Result-SHA, plan/policy digest, argv, working directory, environment allow-list, deadlines, resource class, and output bounds. Host reports tested HEAD/tree, exit/signal, classification, artifact hashes, and cleanup proof. | G1, first candidate |
| `aspect-requirement-fit` | Prompt, task/status evidence, result inventory, branch diff, template, model routing, token budget, CLI, and exact checkout. | **Host-capable, already represented by Remote Review.** Keep immutable ReviewSubject, resolved model plan, typed verdict, usage, and exact-SHA workspace proof; Task Server owns effects. | R1 |
| `aspect-code-quality` | Same checkout, evidence, prompt, model, CLI, and budget dependencies. | **Host-capable through Remote Review** with the same subject and report contract. | R1 |
| `aspect-documentation-impact` | Same dependencies plus repository documentation inventory. | **Host-capable through Remote Review** with declared documentation inputs in the subject digest. | R1 |
| `aspect-tests-and-evidence` | Same dependencies plus command and durable result evidence. | **Host-capable through Remote Review** with artifact references instead of card-folder reads. | R1 |
| `post-worktree-containment` | Runner `GitWorkspace`, task worktree, result ref, process-wide `GitMetadataGate`, RunAttempt, lease, fence, base/result SHA, and manifest digest. | **Host-capable, delivered.** Host permit, durable journal, immutable handoff, cleanup proof, and `post_step_executions` completion already gate coding completion. | H0 |
| `post-integrate-merge` | Mutable task worktree/branch, integration head, Git metadata, `_integrateLock`, containment result, and pipeline log. | **Host-capable, high authority.** Require fenced result ref, expected integration head, exclusive repository lease, and typed merged/already-merged/conflict/environment result. | I1 |
| `post-conflict-resolution` | Non-idempotent model-guided mutation, conflict set, model/CLI credentials, Git state, and pipeline log. | **Host-capable, high risk.** New fenced checkout generation, conflict digest, bounded model plan, resolved tree hash, tests to rerun, no-push boundary, and stale-head rejection. | I2 |
| `post-git-commit-attribution` | Run base/head and commit range; writes task-folder evidence before Auto Review. | **Host-capable analysis, server-owned record.** RunAttempt and Result-SHA identify the range; host reports ordered commits and Task Server stores them under the fence. | G0 |
| `post-merge-into-develop` | Deferred acceptance calls `MergeIntoDevelopRunner`, `GitService`, settings, `_mergeGate`, and card-local outcome logs. | **Operator or Task Server trigger, host execution.** Durable integration command with accepted ReviewSubject, expected target head, repository lease, and typed result. | I1 |
| `post-merge-into-develop-push` | `_pushGate`, `IntegrationPushQueue`, credentials, local and remote integration heads, environmental retry. | **Task Server trigger, host execution.** Follow one successful merge generation with scoped credentials, expected heads, idempotency key, and remote-head acknowledgement. | I1 |
| `post-lint-scss` | Watched frontend path, `npx stylelint`, project warn/fail mode, timeout, task-folder log, and local lane policy. | **Host-capable GateAttempt.** Exact subject, Angular applicability, argv, toolchain digest, mode, timeout, bounded output; Task Server applies warn/fail policy. | G2 |
| `post-regression-radar` | `GitService` diff over the run commit chain and card-local reporting row. | **Host-capable analysis.** Base/result SHA and repository source in; typed classification artifact and hash out; Task Server stores it. | G0 |
| `post-wiki-maintenance` | Mutates `docs/<theme>/common-problems`, occurrence files, and index using watched-root and task data; later commit/push publication. | **Backend-bound for now.** Needs API task facts, producer-owned path manifest, fenced repository-write subject, per-project Git lease, attribution, and publication policy. | B1 |
| `post-wiki-learnings` | Reads task outcome, status, aspect verdicts, diff, and results; writes `docs/operations/learnings/<task>.md` and index. | **Backend-bound for now.** Replace card reads with API facts, then use the fenced repository-write contract. | B1 |
| `post-agents-wiki-sync` | Reads/writes `AGENTS.md`, designated-topic registry, current-state pages, and index; derives matches from paths and tags. | **Backend-bound for now.** Needs API facts, producer-owned paths, repository lease, link validation, commit, and push acknowledgement. | B1 |
| `post-code-review-grade` | Local diff, task evidence, build result, prompt/model/CLI services, token ledger, and card-folder grade evidence. | **Host-capable through Remote Review.** Immutable subject and model plan in; typed grade, findings, usage, and artifact hashes out. Grade remains advisory to server policy. | R1 |
| `post-task-spawner` | Model relevance decision, target project settings, local dedupe ledger, and local task service. | **Split.** Host returns a typed spawn proposal; Task Server validates scope, owns limit/dedupe, and creates the related task idempotently. | B2 |
| `post-orchestrator-decision` | Combines gates, aspects, grade, lint, evidence, quality, and retry facts; writes journals and uses `GuardedMoveJob` for lane effects. | **Server decision.** Canonical Remote Review now queues a full-envelope Engine run after cleanup. Task Server applies shared reissue budget and one version-fenced lane transaction. Legacy filesystem decisions remain compatibility-only. | S2, Remote delivered |
| `post-drift-adr-code` | Task repository, lanes, repository ADR/code/schema, prior drift reports, and model service. | **Backend-bound until snapshot API exists.** Versioned repository/workspace snapshot, model plan, and server report store. | B3 |
| `post-drift-software-architecture` | Repository module/schema/test trees, architecture models, recent task folders, shared report store, and model. | **Backend-bound until snapshot API exists.** Same snapshot/report contract with explicit architecture inputs. | B3 |
| `post-drift-docs-marketing` | Canonical docs, mockups, recent lanes, completed task folders, report history, and model. | **Backend-bound until snapshot API exists.** Docs/mockup snapshot with no live lane scan. | B3 |
| `post-drift-spec-task-job` | Specifications and task folders across lanes, shared report store, and model. | **Backend-bound until task-history API exists.** Task Server history plus immutable repository snapshot and typed report. | B3 |
| `post-drift-code-pattern` | Exact checkout, `docs/system/contracts/code-patterns.md`, and workspace report store; analysis is deterministic. | **Host-capable analysis.** Exact subject and rules digest in; typed findings out; Task Server stores the report. | G0 |

### Triggered and specialised post-steps

| Step | Current dependency | Target and order |
|---|---|---|
| `post-abort-review` | Local task contract, CLI output, prompt registry, rerun budget, and card report. | Host-capable ReviewAttempt plus server-owned abort policy and budget after typed abort facts exist. R1/S2. |
| `post-ui-iteration-artifact` | Screenshots, Playwright evidence, task metadata, and pipeline log under the card. | Host uploads an evidence manifest; Task Server validates completeness and records the iteration. G0. |
| `post-ui-human-review-gate` | Local marker plus lane move through `GuardedMoveJob` and `_postProcessingGitGate`. | Task Server decision. It remains an operator gate; Studio is optional. S2. |
| `post-concept-workbench-placement` | Repository concept/Dossier paths and publication Git work. | Backend-bound until the repository-write contract exists. B1. |
| `post-concept-review` | Concept artifact, card evidence, prompt/model/CLI services, and local review record. | Host-capable immutable-subject review with server-owned typed verdict. R1. |
| `post-concept-sight-review` | Rendered concept evidence, local result inventory, and vision review. | Host-capable through the Remote Review vision plan; Task Server owns the gate. R1. |
| `post-concept-promotion` | Operator acceptance, repository paths, commit/push, destination policy, and local task creation. | Operator or Task Server trigger with host Git execution after repository-write and integration contracts exist. B1/I1. |

### Delivered decision slice

Canonical Remote Review now keeps a valid non-infrastructure report in
`4-auto-review` until cleanup proves the disposable workspace is gone. That
cleanup atomically creates one idempotent orchestration run. Its immutable
payload contains `RunAttemptId`, `ReviewSubjectId`, `ReviewAttemptId`,
`ResultSha`, review policy hash, review report hash, normalized outcome,
verdicts, and gate facts. This is not the legacy `review-subject.json` sidecar.

Every project receives the code-owned default five-stage flow. The external
Engine evaluates the payload through the public API. Task Server settlement
snapshots the task resource version, rejects stale authority, and applies one
of three unambiguous effects:

- `Pass` continues to the final Human Review handoff;
- `ProductFailure` consumes the task-wide budget and returns to `2-ready`, or
  reaches `5e-escalated` when the budget is exhausted;
- `ReviewInfra` never enters this flow in the normal path; it retries the same
  immutable ReviewSubject. An unexpected payload fails closed.

Lane mutation, audit, and lifecycle evidence are one Task Server transaction.
Engine restart is safe because leases and fences are persisted. Studio and the
legacy backend are absent from the path. Integration remains an explicit Human
Review command and is not inferred from a passing post-processing verdict.

### First execution migration candidate: `post-build-test-gate`

The first high-value checkout-bound move is `post-build-test-gate`. The current
target architecture uses a dedicated bounded GateSubject/GateAttempt contract,
not another host-side orchestrator. `HostReport` remains the source of executor
capability, capacity, and fault facts; the GateAttempt supplies work ownership.

The interface cut is:

1. Engine resolves a versioned plan from the pipeline definition and creates a
   GateSubject bound to task, RunAttempt, repository, Result-SHA, immutable ref
   or source bundle, pipeline definition version, policy hash, and plan digest.
2. Task Server creates a GateAttempt and admits only a host with fresh
   `executor:gate`, repository, Git, disk, and required toolchain capabilities.
3. Host claims with lease, fence, authority epoch, and idempotency key;
   materializes a fence-specific disposable checkout and proves
   `HEAD == ResultSha` before executing ordered argv with declared working
   directories, environment names, deadlines, resource class, and output caps.
4. Host reports per-command exit/signal/duration, tested tree, classified
   product or infrastructure failure, artifact hashes, toolchain digest, and
   cleanup proof. It never chooses a lane.
5. Task Server validates and persists the report. Engine consumes the terminal
   gate result; Task Server applies retry or reissue policy. The existing SSH
   bridge is removed only after parity and restart/loss canaries pass.

### Migration sequence and completion condition

1. **H0, delivered:** HostReport negotiation, permits, durable journal, replay,
   and `post-worktree-containment`.
2. **S1/S2 for canonical Remote Review, delivered here:** full-envelope review
   cleanup handoff, durable Engine decision, task-wide reissue budget, lane
   move, and lifecycle evidence.
3. **G0:** commit attribution, regression radar, UI evidence manifest, and
   code-pattern drift over immutable subjects.
4. **G1/G2:** claimable `post-build-test-gate`, then lint, with a separate gate
   pool and exact-subject evidence.
5. **R1:** converge remaining aspect, grade, abort, concept, and vision calls on
   immutable ReviewSubjects.
6. **I1/I2:** durable integration commands, merge/push execution, and conflict
   resolution under repository leases. Operator acceptance remains explicit.
7. **B1-B3:** replace workspace registry, wiki, task-spawn, and drift filesystem
   dependencies with history, snapshot, repository-write, and mutation APIs.

Detached-Studio acceptance covers a full wave: finish coding, preserve the
RunAttempt envelope, execute Remote Review, clean its workspace, run the Engine
decision, exercise one bounded reissue, and reach Human Review with the Windows
Studio connector and legacy backend stopped. The later integration slice adds
an accepted integration command and host execution. No card may remain in
`post-processing-running` solely because Studio is down.

## Migration runbook

### Entry gates

Before the production maintenance window:

- the exact release passes the topology, protocol, authentication, backup, and
  restore suites;
- the route inventory contains no unclassified Studio request;
- a dry run from a disposable copy preserves all expected task data;
- remote and Windows fallback packages report the same version and schema
  range;
- WireGuard, firewall, certificate rotation, token rotation, and public
  non-reachability have been rehearsed;
- the rollback drill has completed in less than 15 minutes using production
  scripts and representative data;
- there are no active or `process-unknown` attempts at the freeze point.

### Before and after evidence

Save one signed or checksum-protected migration report containing:

- workspace Git HEAD, `git status --porcelain`, `git fsck --full`, and full-ref
  bundle hash;
- total projects and tasks, including archive;
- task counts per project and state;
- event, result artifact, attachment, and evidence-Git counts;
- epic, reference, and project-registry counts where supported;
- source manifest hash, migration ID, import integrity SHA-256, Task Server
  version, and schema version;
- every migration warning, with an explicit accept or stop decision.

Project count, total task count, each per-project and per-state count, events,
and artifacts must match exactly before and after. A warning, missing archived
card, or unexplained count delta stops cutover.

### Production sequence

1. Announce the maintenance window. Drain the local Runner and stop automatic
   pickup. Resolve every active or unknown attempt.
2. Put the local authority in read-only mode. Stop all local Task Server,
   orchestrator, scheduled mutation, and workspace-watcher processes.
3. Capture the final inventory, filesystem archive, Git bundle, and checksums.
   Record the time at which the single-writer freeze began.
4. Copy the frozen workspace to the VM over SSH. Verify the file manifest,
   counts, Git refs, and `git fsck --full` on Linux. Check case-colliding paths
   before import.
5. Start the remote Task Server in `Maintenance` with authentication enabled.
   Run legacy inventory against the staged workspace and compare it to the
   saved Windows inventory.
6. Import with `freezeConfirmed:true` and the exact migration ID. Save the
   automatically created pre-import backup and returned integrity SHA-256.
7. Repeat the full before and after count comparison. Verify the backup without
   changing active data.
8. Start the Orchestrator Engine. Change the local Studio connector from its
   rehearsal target to the remote WireGuard origin. Keep admission closed.
9. Change `agent-runner-01` to the WireGuard Task Server URL and its scoped
   Runner credential. Disable, but do not delete, the old Windows reverse
   tunnel scheduled task.
10. Open normal admission. Prove authenticated Studio read, one reversible
    task mutation, SignalR reconnect, Runner claim and renewal, artifact
    upload, completion, and Studio detach/reconnect.
11. Turn the Windows Studio processes off for an acceptance interval. The
    Runner and Engine must continue and the task history must be present after
    Studio returns.
12. Mark the remote server authoritative only after all evidence is saved. Keep
    the frozen Windows source and the prior tunnel configuration through the
    agreed stabilization period.

At no time may both the legacy Windows writer and the remote Task Server accept
mutations for the same logical workspace.

## Rollback in less than 15 minutes

The rollback target is the version-matched Windows Task Server, not direct
editing of the frozen workspace. The local Studio connector changes upstream;
Angular stays at `[::1]:4011`.

Two data cases exist:

- **Before the first accepted remote mutation:** use the untouched frozen
  Windows authority and source backup.
- **After remote mutations:** restore the newest verified remote Task Server
  backup on Windows. Never restart the stale pre-cutover writer.

The rehearsed timeline is:

| Elapsed | Action |
|---:|---|
| 0 to 2 min | Stop admission, drain if reachable, and fence the remote VM. If the host cannot be contacted, use the Hetzner control plane to power it off or detach its network before starting local authority. Loss of heartbeat alone is not fencing. |
| 2 to 5 min | Select and verify the newest local backup by ID and SHA-256. Record its recovery point. |
| 5 to 8 min | Restore it to the pre-installed Windows Task Server, start in maintenance, verify integrity and counts, then enter normal mode. |
| 8 to 10 min | Atomically switch the loopback Studio connector upstream to the Windows Task Server and verify board read plus one authenticated mutation. |
| 10 to 13 min | Re-enable the preserved reverse SSH tunnel, point `agent-runner-01` at `127.0.0.1:15031`, retain Runner authentication, and restart its service. |
| 13 to 15 min | Verify Runner health, lease renewal, Studio events, and sole-writer status. Publish the actual recovery point and elapsed time. |

The Windows fallback Task Server continues to require token authentication
while the reverse tunnel is enabled. A loopback listener does not make a
tunneled mutation anonymous or safe.

Failback to Hetzner is a new migration window with the same freeze, inventory,
backup, and sole-writer gates. It is never an automatic resynchronization.

## Phase B delivery slices and effort

Every slice is a separate task and starts only after Robert approves this
concept.

| Order | Slice | Acceptance result | Estimate |
|---:|---|---|---:|
| B1 | Studio route ownership and secure local connector | Full `/api` and `/hubs` matrix; remote task workflows pass; local-only dev-seat routes are explicit; connector keeps secrets out of Angular and enforces Origin and CSRF. Connector security (gate 4) closed by AGT-2984 on 2026-09-29; the Angular switch of the 27 core-attach operations to versioned routes closed by AGT-2983. | 5 to 8 engineering days |
| B2 | Task Server principal and scope hardening | Implemented by AGT-2730: separate hash-only Studio, Engine, and per-Runner credentials; route scopes; hub auth boundary; rotation and revoke tests; `X-Client-Id` negative tests | Complete 2026-09-07 |
| B3 | Current-workspace migration and evidence | Implemented by AGT-2732: `task.json` with `job.json` fallback; canonical per-project and per-state inventory; archive, events, pointer-only artifacts, Git and authority evidence; counted orphan ledger; Maintenance-only idempotent import; signed reports; mismatch stops; and backup/restore inventory-hash continuity. The Windows operator still performs the frozen rehearsal and production cutover and attaches both reports to D7. | Complete 2026-09-11; operator cutover evidence pending |
| B4 | Windows fallback and switch tooling | Implemented by AGT-2735 on 2026-09-09: version-matched Windows service for all three components; cross-platform full-backup restore with a case-collision guard; warm standby pull; atomic connector profile switch; scripted reverse-tunnel drill in both directions with a measured sub-15-minute report; Windows CI coverage. The timed real-infrastructure rehearsal remains a B6 operator drill. | Complete 2026-09-09 |
| B5 | Private Hetzner foundation | Dedicated VM, WireGuard peers, private TLS, dual firewall, systemd packages, off-host backup, monitoring, and proof of no public API listener | 2 to 3 engineering days plus operator access |
| B6 | Rehearsal and production cutover | Frozen-copy imports and a signed rehearsal report exist as of 2026-09-26. The isolated rollback was under 15 minutes. A real fake CLI run and same-run review pass with Studio BFF stopped on Linux. Integration, completion, dossier decision, Engine `post-build-test-gate`, physical Windows detach, Windows D6 switch, and production cutover remain open; see AGT-2737 results and the single-host operator runbook. | Rehearsal partial; production window pending |

Expected total: 18 to 30 engineering days plus one to two operator days. The
largest uncertainty is B1 because current Angular functionality still spans
legacy backend routes. B1 produces a route-counted estimate before the
remaining schedule is committed.

## Release gates

Phase B is complete only when all of the following are true:

- public connection attempts to every API and health port fail;
- WireGuard clients can reach the private TLS origin and unregistered peers
  cannot;
- missing or invalid auth returns 401, insufficient scope returns 403, and
  `X-Client-Id` alone never authorizes;
- a compromised-Runner simulation cannot call Studio or management mutations;
- systemd restarts Task Server and Engine independently of Studio;
- a run continues through Windows sleep or shutdown;
- migration counts, Git evidence, and integrity hashes match exactly;
- off-host backup restore succeeds on Linux and Windows;
- the old reverse tunnel is disabled in remote mode but remains documented and
  tested for fallback;
- the sole-writer invariant is visible in both cutover and rollback evidence;
- the measured rollback completes in less than 15 minutes.

## Related documents

- [Distributed Agent Studio target architecture](../concepts/distributed-agent-studio-target-architecture.md)
- [Task Server deployment and recovery](setup/task-server.md)
- [Control plane on Docker (task-server-01)](setup/control-plane-docker.md)
- [Security overview](security/overview.md)
- [Security requirements](security/requirements.md)
- [Release, installation, update, and rollback](releases.md)
- [Remote runner persistent connection](setup/remote-runner-persistent-connection.md)
- [Token refresh without a tunnel](token-refresh-ohne-tunnel.md)
- [Distributed execution connection health](haertung-verteilte-ausfuehrung/target-architecture/connection-health.md)
- [Control plane as a distributable](haertung-verteilte-ausfuehrung/target-architecture/distributable.md)
