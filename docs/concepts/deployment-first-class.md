---
lifecycleSchema: wiki-page-lifecycle/v1
pageKind: concept
lifecycleState: in-progress
editedBy: "Codex / AGT-2137"
editedAt: 2026-07-21T05:46:33Z
lifecycleHistory:
  - state: in-progress
    editedBy: "Codex / AGT-2137"
    editedAt: 2026-07-21T05:46:33Z
    note: "Initial classification: the initial workflow exists; broader progress and compiler refinements remain open."
---

# Deployment as a first-class citizen

## Stage and production host deployments

Projects define deployment environments, lifecycle, variables, and executable
steps in `.agent-studio/project.yml` schema 2. The existing
`docs/deployments/environments/<id>.json` declarations remain for legacy
compatibility; schema 2 supplies hosts when they are absent, and release
creation refuses divergence where they exist.
See the [schema 2 contract](../system/domains/pipeline.md#project-deployment-definition-p1)
and [deploy host API contract](../system/contracts/deploy-host-api.md).
For a container, `destination` is the local port behind the existing reverse
proxy. For a static site, it is the served release directory; the proxy serves
its `current` symlink. Static artifacts are tar or tar.gz files in the deploy
host's artifact cache after download from the built-in registry, named by their
SHA-256 digest. An environment can declare `tenantTargets` keyed by tenant name. Each entry
requires a `destination` and `healthUrl`; container destinations are distinct
local proxy ports, and static destinations are disjoint absolute directories.
Tenant targets cannot share the project target. A tenant deploy with no target
in the release's committed environment declaration is refused before a job is
queued. The host uses the tenant's destination, a tenant-specific container
name, and that tenant's health URL. For schema 2 SSH steps, the host uses a
tenant directory under the step's static directory or compose file parent,
and a distinct Compose project name.

After the full gate passes and the release is pushed, the promotion script can
submit the measured package digest or the gate-built image's registry digest
to `POST /api/deploy/gate-releases`. This route requires a service credential
with only `runner.release` in both local and networked profiles. The script checks that a container image carries
the exact gated commit as its OCI revision label. Studio records the immutable
commit/digest pair before queueing stage. The operator release route accepts
only an artifact already recorded for that exact commit. For a static package,
the release endpoint copies the verified archive into the built-in registry
under its digest. The deploy host downloads it with its live job lease. Set
`DEPLOY_RELEASE_TOKEN_FILE` and pass `--project` so successful gates queue
stage automatically. A deploy-role credential claims work through
`/api/deploy/jobs/claim`.
`agent-host deploy-loop` executes the release snapshot's ordered SSH steps,
resolves schema 2 secret variables through the secret provider under its job
lease, checks health, and reports ordered step results with a bounded evidence
code. Legacy template jobs still use the host-local secret store. Studio shows
step logs, history, and pending promotion.
Production release admission follows the project's Studio deploy class (AGT-5141).
The legacy declaration value `approval: stage-healthy-10m` is still accepted.
A class-based approval of a pending Stage promotion expires after 24 hours.
Failed production health queues the previously healthy artifact for rollback
and leaves a failure card with the bounded health evidence in Studio.
An environment with guided failure enabled pauses that rollback until an
approver decides or the intervention window expires.
After the deploy, the control plane keeps probing each environment from outside
its host; see [environment health checks](../operations/environment-health-checks.md).

### Release artifact registry (IP-D3 A)

The release job's exclusive `runner.release` credential can register an artifact
only after the promotion train has written independent evidence of a passed full
gate, the exact commit, and the package digest. The promotion tag identifies the
gate run. Registration records project, commit, gate run, template, builder
identity and digest in a signed, write-once provenance file under
`<TaskRepository>/release-registry/`. The built-in backend copies static package
bytes into `blobs/sha256/<digest>` and verifies them on reads. A container image
may use an external registry by digest; its signed provenance stays in the
installation, and Docker verifies the digest when the host pulls it.

Each release deploy job stores the exact release ID when it is queued. The
deploy host asks `/api/deploy/jobs/{project}/{jobId}/artifact` with its
`runner.deploy` credential and current job lease before any transfer. The server
checks the release, provenance signature, project, commit, digest and template;
static bytes are then served from the built-in registry through the same leased
route. A missing or altered record, changed static bytes, wrong lease or unknown
digest refuses the transfer. The host verifies downloaded bytes again before
extracting them. Registry provenance is not exposed through a public browser
route. The installation must retain `release-registry/provenance.key` together
with the registry in backups; losing the key makes stored provenance unverifiable.

On restart, a queued job saved before release IDs were added can recover its
release from a persisted deployment run linked by job ID. An automatic rollback
persists the failed job ID when it is queued and uses that link to find the
last healthy source job and its release after restart. A digest match or equal
timestamps never select a release. The claim and
artifact routes refuse jobs whose release or registry provenance cannot be
verified. A claim verifies only the selected host's next eligible job; an
unverified job fails without changing jobs for other hosts. A temporary
registry read failure leaves the job queued or claimed for retry and never
allows artifact transfer. A later queued job for the same environment waits
behind that retry; jobs for other environments remain eligible. If provenance
disappears during a lease, artifact access is denied; an unverified report
fails the job.

The host contract is `GET /api/deploy/jobs/{project}/{jobId}/artifact` with
`Authorization: Bearer <runner.deploy token>` and
`X-Deploy-Lease: <leaseToken from the claimed job>`. In networked profiles,
the credential's runner identity must equal the job's `hostId`. The lease must
still be current and the job claimed. The response is a JSON provenance record
with `project`, `commit`, `artifact`, `digest`, `gateRunId`, `template`,
`builderIdentity`, `location`, `sourceDigest`, and its server signature. The
server selects the job's release ID, then checks its artifact and environment
template and verifies the record before replying. A reused digest cannot make
the job select a different release or commit. The host
compares the record to the claimed job before it transfers or deploys anything.

For `static`, the host repeats the same leased request with `?content=1` to
download `application/octet-stream` from the built-in blob store. Both server
and host hash the bytes against the artifact digest. For `container`, the
record's `location` is `external`; the host pulls the immutable image reference
by digest from the external registry. A bad or expired lease returns `403`; a
job with no matching release or unverified provenance returns `409`. The
content request returns `409` when no built-in blob is available. The host
reports a failed deploy for these permanent refusals. A temporary registry
read failure returns `503`; the host transfers nothing and leaves the claim
unreported so its lease can be retried. The gate's required files and
`runner.release` push request are specified in the
[promotion handoff](../operations/develop-main-promotion.md#release-evidence-and-registry-handoff).

### Releases, standard lifecycle and deploy runs (BD-1)

Guided failure (P2) is opt-in through `guidedFailure: true` in an environment
declaration. `interventionTimeoutMinutes` defaults to 60 and accepts 1 to
10080. A deployment or environment action may override the boolean per run.
Automatically requested production approvals carry the release's environment
snapshot, including guided failure and its timeout; approving without an
override keeps those values.
When the host reports a failed deploy or health step, the run enters
`waiting-for-intervention` and records the failed step, deadline, log line,
and audit entry. An Owner or Maintainer sends `retry`, `skip` with a nonempty
reason, or `abort` to
`POST /api/projects/{project}/deploy/deployments/{id}/intervention`.
Retry queues the failed deploy step again under the same run. A failed health
step retries only the health check, without redeploying the artifact. Abort and timeout
use the existing automatic rollback rule, including its host-lost exception.
An aborted run with a failed step leaves the same linked Production failure
card as a run that fails without intervention.
Manual rollback runs can pause and retry as rollbacks; automatic rollbacks never
pause. Retry jobs retain their parent job id so reconciliation restores the
same run if the control plane restarts after queuing but before saving the run.
The control plane checks deadlines each minute, including when the dashboard
is closed.
Skipping closes this host job and records the step as skipped. The run does not
count as a deployed release or satisfy a promotion prerequisite because the
host job did not complete successfully. Its decision and actor remain on the
run, environment status card, log, and audit trail.
An older pending intervention remains on the environment card when a newer run
starts, with an action that opens the interrupted run.

Stage P1 of the [deployment Dossier](../operations/bereitstellung/index.html)
adds a release layer in `backend/Features/Deploy/`. The host deploy queue above
stays the only executor; releases and runs describe and steer it.

- **Integration release (AGT-3891).** A project without the promotion train
  needs no shell and no `runner.release` credential. After a card is integrated
  and the project's own gate is green on the integration branch tip (a
  `integrated-verified` integration record naming the tip, or a green
  post-merge run on it), Studio packs the tip's committed tree (or the
  declared static artifact `path`) into a `release-package@sha256:` package,
  registers it in the artifact registry with builder `studio-integration`,
  and creates the release, which queues Stage for K2 or applies the K1/K3
  Production admission rule. A
  reconciler checks every project each 15 seconds; a refused attempt for the
  same commit repeats after 5 minutes. The Releases tab reads
  `GET /api/projects/{project}/deploy/integration-release` (state, reason and
  next step) and offers `POST` on the same route as "Create release" when
  the tip is ready or a refusal can be retried. The POST needs the
  environment deploy permission for Staging. Studio packs committed files
  only: a container environment, an artifact path that is build output, a
  symbolic link in the package, or an explicit `delivery.fullSuite: required`
  without a green full-suite verdict blocks the release with its reason. A
  repository that contains `scripts/release/promote-develop-to-main.sh` keeps
  releasing through the train; Studio creates no integration release for it.
  A green merge-window run counts as the gate only when project.yml sets
  `delivery.deployAfterGreenWindow: true` (AGT-3966); a window runs only the
  base suite and the affected routine suites, while a nightly run counts
  without the opt-in.
- **Release.** A green gate release (`POST /api/deploy/gate-releases`, or the
  operator route `POST /api/projects/{project}/environments/releases`) records an
  immutable release: version `yyyy.MM.dd.N`, commit, artifact digests, a process
  version (hash of the project.yml schema 2 artifacts, lifecycles, channels,
  deploy steps and tenants at the release commit plus the environment
  declarations, including tenant targets), a variables version (hash of the
  project.yml schema 2 `variables` and tenant declarations, where a secret
  counts only by name, and the environment protection and secret reference
  names), the cards it adds, and exactly one channel. Schema 2 `channels` select a named
  lifecycle using `versionRules.prereleaseTag` and/or
  `versionRules.branchPattern`; exactly one
  channel has `default: true` as the fallback. The release request may supply
  `versionTag`, `branch`, and `channel`; Owner or Maintainer can override rule
  matching. Rule refusals name the rule. Variables may add `channels`,
  `environments`, `tenants`, and `tenantTags`; scopes of different kinds must
  all match and the most specific scope wins.
  A named lifecycle's approval list is checked against the caller's resolved
  Owner or Maintainer role.
  Each release is one write-once file under
  `<TaskRepository>/deployments/projects/<project>/releases/`, written as a
  flushed temporary file and moved into place without overwrite. The same
  project, commit and artifacts always resolve to the same release. Card
  attribution reads verified integration records. A matching commit or card
  key in the release delta is used when present. When a rebase or squash
  rewrites both the SHA and commit message, the verified integration-branch
  commit still maps the card: the release adds the cards behind the newest
  integration-branch commit whose tree a release delta commit carries
  unchanged, down to the commit the previous release carried. A release
  without that tree, such as a hotfix branch, claims no card by time alone.
  Cards already included by an ancestor release are excluded from the new
  release's added cards. A failed Production run is checked for its failure
  card once per process.
- **Release order.** Releases never move back in history. A commit that is a
  strict ancestor of the newest release's commit is refused with 409 and
  `"reason":"superseded"`, so a gate
  run that finishes after the run of a later commit cannot create an older
  release after a newer one. Re-posting an existing K2 release starts Staging
  again only while it is the newest release. An older one answers the same
  superseded 409 and moves back
  only through rollback. A rebuild of the newest commit and a commit unrelated in
  history stay allowed. Creation order is therefore commit order for every
  release the lifecycle compares. The ancestry check fails closed: when git
  cannot answer it (an error, a timeout or an exhausted process budget), the
  release answers 409 without a reason. The promotion script matches
  `"reason":"superseded"`, logs that 409 and continues; any other refusal,
  including every other 409, stops it with exit code 9. A
  declaration snapshot that git cannot read completely also answers 409;
  invalid input, including a malformed committed declaration or an invalid
  committed project.yml, answers 400 before a release or Staging job is stored.
- **Declaration snapshot.** The release file stores the effective schema 2
  definition and environment declarations as committed at the release commit.
  Every deploy job of the release, redeploy and rollback included, uses that
  snapshot, so a later change in the working tree or a later commit cannot
  change what an existing release deploys. The snapshot decides what is
  deployed (SSH steps, variables, template, destination, health URL, container
  port and secret references); the current declaration decides where
  (`targetHostId`). After an environment moves to another host, a rollback or a
  late approval of an older release is queued for the new host and the run log
  names the host change. Each schema 2 SSH step of the job takes the new host
  as its `target`; its artifact, directory or compose file, service, health
  check and variables stay as the release snapshot recorded them, so the new
  host runs the older release. The environment must still be declared; a release
  without a snapshot for an environment cannot be deployed there. Automatic
  and history rollbacks of the host queue repeat the declaration the artifact
  last deployed healthy with, on the currently declared host. A job queued
  before the host moved stays with the
  old host; cancel it and deploy again.
- **Standard lifecycle.** K2 Staging deploys automatically after integration.
  Production admission follows the deploy class described below. Owner is the
  Studio owner role. Other protected lifecycle phases retain the existing
  Owner or Maintainer roles. Approval needs a signed-in
  Studio session in every profile; on the local profile a mutation counts the
  session only with its CSRF token. Missing session or CSRF proof asks the
  person to sign in again to approve; a signed-in person without approval
  permission receives the appropriate role refusal. A caller without
  a session, such as a coding agent on the local API, is `local-operator` and
  never approves.
- **Tenant lifecycle.** A project.yml schema 2 tenant has a unique name, optional
  tags and a nonempty list of participating environments. Production
  participation requires Staging. An explicit tenant deploy uses the tenant
  declarations and variables captured in that release. Staging success,
  current release, approval, redeploy and rollback are evaluated for that
  tenant. Runs without a tenant keep the project-level lifecycle, including the
  automatic K2 Staging run after integration. The host deploy queue remains shared
  by tenants of an environment, so another queued or running run can block a
  tenant's request or approval.
  The dashboard health for a tenant comes from that tenant's latest succeeded
  or failed run in each environment, including the host's target-specific health
  result; another tenant's run cannot change that health cell.
- **One environment, one direction.** A request or an approval is refused while
  another run is queued or running in the environment. The automatic K2 Staging
  run after integration does not ask the lifecycle: it queues behind the runs
  already queued, and the host runs them one at a time in queue order. Because
  releases never move back in history, that queue only moves forward. A deploy
  moves only to a release newer than the current one;
  the current release runs again only as a redeploy, and an older release only as
  the rollback target. An approval decides these rules again, because another
  run may have finished meanwhile. Queuing a run closes the waiting runs it makes
  invalid, with their pending promotions: an approved release supersedes waiting
  deploys of older releases and waiting redeploys and rollbacks. The AGT-3176
  promotion and rollback routes answer through the same rules.
- **Staging started by a person.** A Staging deploy or redeploy that a person
  starts opens the same Production promotion as the automatic Staging run,
  unless one is already open for the artifact or Production already runs this
  release or a newer one. For K2 its success supplies the Stage evidence
  for Production admission, with the same 24-hour promotion window.
- **Deploy run.** Each run of a release in an environment has the state
  `queued`, `running`, `succeeded`, `failed`, `cancelled` or `awaiting-approval`,
  and the steps `approval` (when protected), the ordered schema 2
  `deploy[index]:kind` steps (or the legacy `publish-static` or
  `start-container` step), and `health`. The host streams bounded step messages
  into the run log and reports ordered per-step results plus a bounded evidence
  code. The health step has one observed instant, at the report. Runs follow
  the queue: jobs started by the gate, the older promotion and rollback routes,
  and automatic rollback are adopted into runs. Eligible pending promotions
  become runs that await approval. A
  failed deploy gets no automatic rollback when a newer job already waits for
  the environment, so the rollback cannot replace that newer release.
- **Redeploy and rollback.** Redeploy runs the environment's current release
  again. Rollback runs the latest successful release older than the current one
  that had no incident while it ran in that environment; the releases it skips
  are named. The runtime health ledger (`release-runtime-health.json`, written
  by `ReleaseRuntimeHealthPolicy`) records a release as `incident` when a
  health-check incident started while it was current, or when the host
  reported a crash loop or crash rollback of its artifact, and as `healthy`
  after a passing probe. The deploy-time health step alone never marks a
  release healthy. When every older release had an incident, the target is
  the release before the current one, marked as such, and the rollback runs
  only with `acceptIncidentTarget`; the UI asks the owner to type its version.
  `GET /deploy/status` names the target per environment (`rollbackTarget`).
  The UI offers the rollback on the environment card, in the run drawer, on an
  open health incident and in deployment tools, always through the lifecycle
  route after a confirmation that names current and target release. For
  Production the confirmation requests a class-based deployment. K2 and K3
  require the Owner to approve the resulting waiting run. While
  `releaseUncertain` is set, the confirmation does not name the lifecycle
  baseline as the current release, and the run drawer offers no rollback. A
  refused rollback shows the server reason and the choice to redeploy a known
  release or fix forward. When the environment's first release has
  no older release to return to, the AGT-3176 rollback route falls back to the
  artifact history (the artifact deployed before releases existed) outside
  Production, and only while
  the environment is idle and only when the history target belongs to no
  release. Any other route rollback without an older release (for example
  after a lifecycle rollback to the oldest release) answers 409 "no previous
  release to roll back to" and queues nothing. The pre-release artifact has no
  release, so EnvironmentStatus keeps naming the last release run as current;
  health follows the host history.
- **Cancel, abort and lost hosts.** Cancel stops a queued or waiting run. Cancel
  on a running run aborts it: the host's lease is revoked, so its late report is
  refused, and the environment records the interrupted deploy as failed. Abort
  only revokes the lease: the Studio cannot stop the host process, which may
  still finish its step. Treat the environment as unknown or unhealthy until the
  next deploy, redeploy or rollback.
  Closing a pending production promotion and aborting a running production run
  need Owner or Maintainer. The host's report is accepted while its lease token
  is valid. After five minutes without a report, the same host may claim its job
  again (it restarted); each reclaim is logged in the run and the audit. A claim
  without report or reclaim for 15 minutes fails as `host-lost`, without an
  automatic rollback to the same host.
- **Audit.** Every release, request, approval, rejection, cancellation and host
  transition appends an entry to `audit.jsonl` next to the runs. Deploy settings
  changes are committed with their audit entries in `deploy-settings.json` and
  appear in the same project audit response.

### Project deploy classes (AGT-5141)

The Owner manages the class and automatic hold in Project settings. Studio stores
them under the project deploy directory in `deploy-settings.json`. A missing
settings file resolves to K2 with automatic hold off, quick changes `off`, the
Beta release by the `owner`, and the goal 95 and the hold line 90 for quick changes.

| Class | Production admission after a green check |
|---|---|
| K1 | Automatically queues a production deploy. The Owner's automatic hold blocks queuing; releasing the hold allows the newest eligible release to start. |
| K2 | Requires a successful Stage deployment of the same commit and a passed production backup after Stage. Then the Release manager's waiting run carries the Owner approval request. |
| K3 | Requires Owner approval. Studio's own PROD soak and automatic approval rules belong to AGT-5036. |

A red or missing green check refuses production in every class. Green evidence
comes from signed release artifact provenance or the exact commit's green suite
verdict. K2 requires a retained production backup receipt for every declared
hosted volume and a retained verified dump for every declared managed database.
Studio refuses the request if backup evidence is missing, including external
databases or tenant backups for which the current storage adapters do not
provide scoped receipts. Stage itself remains available for preparing evidence.
K1 and K3 release creation addresses Production directly. K2 release creation
queues Stage; a successful Stage and backup enable the production request.
K1 and K3 projects can therefore declare Production alone. A separately
requested Stage run remains available when the project declares it.
Automatic rollback remains the existing host recovery path.

#### Quick changes (AGT-5563)

The same settings hold `quickChanges`: how far a small change may go live after a
short check, while its normal review, integration and all tests follow
afterwards. Beta is the declared environment of kind Staging, Master the
environment of kind Production. Only the Owner changes the value.

| Value | In Project settings | Meaning |
|---|---|---|
| `off` | Off | Every change waits for the full way. |
| `beta` | Beta only | A quick change may reach Beta. |
| `beta-and-master` | Beta and Master | A quick change may reach Beta and Master. |

Studio stores `beta` for every project it creates. A project without a settings
file, or with a file written before this value existed, reads as `off` until the
Owner changes it. This includes a project that Studio registers from an existing
task folder at startup. How a card is marked, checked, put live in Beta and taken
back is described in [Quick changes](../operations/quick-changes.md). The direct way
to Master is described in [Live in Master](../operations/quick-changes.md#live-in-master),
and the way of Agent Studio itself, which has no Beta, in
[Live in Master of Agent Studio](../operations/quick-changes.md#live-in-master-of-agent-studio).

`quickChangeGoal` and `quickChangeHoldLine` say how sure the live version should be
while quick changes are open
([the figure and both settings](../operations/quick-changes.md#how-sure-the-live-version-is)).

`quickScope` defaults to `interface` for both new projects and older files.
When `isStudio` is true the Owner can also choose `interface-and-server` for
[small server changes](../operations/quick-changes.md#quick-server-changes).
The target still depends on `quickChanges`. Studio audits a scope change with
the other deploy settings.

`quickChangesNote` says why no quick change can go live. For `beta` it speaks about
the declared Beta, for `beta-and-master` about the declared Master:

| Declared environment | `quickChangesNote` |
|---|---|
| Static files | null |
| None | This application has no Beta. Declare one in the deploy settings. For `beta-and-master` with a declared Beta it names the Master instead. |
| A container | Quick changes work only for applications with static files. |

In the project the running Studio is built from, the note is about its own Master
instead. It is null while the program `studio-quick` has asked for work in the last two
minutes, and otherwise "Quick changes need the program studio-quick on the Studio host."
It does not depend on the setting, so it also appears for `off`.

A quick change creates a release with `kind` `quick`, except in the Master of Studio
itself, where no release exists; its field `quick` holds `cardKey`,
`baseCommit`, `previousReleaseId`, `orderAtUtc` and `target` (`beta` or `master`). Both
fields are null for every other release. Every environment except the target
refuses a quick release (409), and the release goes live only through the quick
change of its card. In Production the short check and the setting
`beta-and-master` take the place of the full check and the approval; class K3
refuses it. In the order of
releases it stands directly after the normal release below it, so the next normal
release is accepted.

A release that lacks a live quick change does not replace it (AGT-5568). The
integration release then waits in the state `waiting-for-quick-changes` and is
created by itself once the cards are integrated. Every other deploy to Staging or
Production answers 409 with the reason `quick-changes-missing` and the card keys.
A rollback is never refused for this. `GET /quick-changes/missing` answers the
same question for one commit. See
[Large deploys contain the live changes](../operations/quick-changes.md#large-deploys-contain-the-live-changes).

#### Release from Beta to Master (AGT-5572)

The Owner can let the release manager release the Beta to Master. One step
releases exactly the version that is live in the Beta, and only while every full
check of its commit is green. The setting is `betaReleaseBy`, shown in Project
settings as "Beta release by". It is data of the platform; Studio writes no file
of the project repository.

| Value | Meaning |
|---|---|
| `owner` | The Owner releases with the button "Release to Master". |
| `release-manager` | Studio asks the release manager about each ready version. The button stays available to the Owner. |

Only the Owner changes the value. Each change writes the audit entry
`deploy-settings-changed` with the old and the new value. Studio stores
`release-manager` for every project it creates. A project without a stored value
reads as `owner`. This includes a project that Studio registers from an existing
task folder at startup. Class K3 stays with the Owner: the value reads as `owner`,
`release-manager` is refused (400), and a later change of the class does not bring
an earlier choice back. Class K1 goes to Master by itself after a green check, so
nobody is asked. The Studio installation uses its own release path and has no
Beta release.

A Beta version is ready when all of these are true:

- It is the healthy live version of the environment of kind Staging, with no open
  health-check incident.
- Its commit is on the integration branch.
- At least one full check of this commit is green, and none is red, unfinished or
  unreadable.
- It is not a release of the kind `quick`.
- The deploy itself would be accepted: the class evidence exists, no other deploy
  runs, Master does not run a newer version and has its secrets, and the version
  contains every quick change that is live in Master.

The release manager is asked only through a grant of the Owner for
[`deploy.release-beta`](../system/contracts/team-definition.md) in the team
definition. A worker looks once a minute and asks once per version. The question
and the answer are one [decision record](../system/contracts/decision-record-versions.md),
so a restart of Studio asks nothing twice.

| Answer | Effect |
|---|---|
| `release` | Studio reads all conditions, the setting, the grant and the hold again. It then approves the Production deploy of the same artifact. While something is missing, nothing is deployed, and the next round looks again. |
| `wait` | Nothing is deployed. The reason is in the record and in the deploy area. |
| None | The decision goes to the Owner, who decides it in the record. |

The Owner can release a version after `wait` with the button, or override the
record. One answer starts one deploy: after a failed deploy, or after the Owner
rejected the request, only the Owner releases that version again.

`holdAutomatic`, shown as "Hold releases", stops the question and an answered
release that no deploy host has claimed yet. A deploy that a host already claimed
goes on; cancel it in its run. While the hold is set, the deploy area shows
"Releases are on hold" and the step from Beta to Master is refused for everyone.
The approval of a waiting Production run is not part of this step and stays
available to the Owner. Without the hold, a `release` answer counts again.

Each decision writes the audit entry `beta-release-decided`. It names the version,
the decision, the reason, the evidence (the commit and its full checks) and who
decided.

#### Settings and admission API

The following operations use `/api/projects/{projectName}/deploy` as their base.

- `GET /settings` returns `{deployClass, holdAutomatic, quickChanges, quickScope, isStudio,
  quickChangesNote, betaReleaseBy, quickChangeGoal, quickChangeHoldLine, holdReason, canEdit}`. `holdReason` is null
  unless Studio holds the project itself because its [stored deploy settings could not be read](../system/contracts/filesystem.md#project-settings-agt-5713). `quickChangesNote` is null for `off` and when the
  declared Beta, or for `beta-and-master` the declared Master, has static files. In the project of Studio itself it is null only while `studio-quick` asks for work, also for `off`. Unknown projects return 404. `canEdit` reflects the authenticated Owner role.
- `PUT /settings` accepts `{deployClass?, holdAutomatic?, quickChanges?, quickScope?,
  betaReleaseBy?, quickChangeGoal?, quickChangeHoldLine?}` and returns
  `{deployClass, holdAutomatic, quickChanges, quickScope, isStudio, quickChangesNote, betaReleaseBy,
  quickChangeGoal, quickChangeHoldLine, holdReason}`. Only K1, K2 and K3, only `off`, `beta` and
  `beta-and-master`, and only `owner` and `release-manager`, are accepted (400
  otherwise). An unknown scope or `interface-and-server` for a project other than
  the running installation returns 400. The goal and the hold line are whole
  numbers from 50 to 99, and the
  hold line is lower than the goal (400 otherwise). An omitted value keeps the current one. Only a signed-in Owner may change
  settings (403 otherwise). A changed value and its actor, timestamp and old
  and new values are saved atomically.
- `GET /beta-release` needs project read. It returns `{betaName, masterName,
  releaseId, version, commit, state, missing: [{code, text}], held, releaseBy,
  note, decision, canRelease, canHold}`. `state` is `ready`, `not-ready`,
  `releasing` or `in-master`. `note` says why the release manager is not asked.
  `decision` is null or `{id, status, reason, decidedBy, atUtc}` with the status
  `asked`, `release`, `wait` or `owner`. The checks come from the last round of the
  worker, so the route starts no scan. A project without a Beta and a Master
  returns 204, an unknown project 404.
- `POST /beta-release` accepts `{releaseId}` and queues the Production deploy of
  that version. It needs the right that approves a Production deploy, and the
  signed-in Owner as every class approval (403, or 401 without a session). It reads
  all conditions again and returns 409 with the missing ones, during a hold, or
  when the Beta runs another version. A missing `releaseId` returns 400.
- Production `POST /releases/{id}/deployments` and environment redeploy/rollback
  return 409 with the hold or refusal reason when admission fails. K2 and K3
  create a waiting run even if an older client supplies `approve: true`.
  `POST /deployments/{id}/approve` rechecks the prerequisites and queues the
  recorded request only for a signed-in Owner. A missing prerequisite returns
  409. The legacy promotion approval route resolves the same waiting run.
  A legacy Production rollback or approval without a release record is refused
  because it cannot supply commit evidence.
- Deployment responses add nullable `deployClass`, `approvedAtUtc` and
  `approvalRequest`, plus boolean `automaticApproval`. The request contains
  `{commitSha, cardKeys, evidence: {greenCheck, stageRunId, backupIds}}`. The
  responsible member fields name the Release manager resolved at run creation.
  Old runs without a recorded class or approval time remain readable. The
  run drawer displays the available historical facts.

### Tenant deployment API contract (AGT-3261)

Routes below use `/api/projects/{projectName}/deploy` as their base. JSON uses
camel-case names. A tenant name is the exact, case-sensitive name declared in
project.yml schema 2. Omitting `tenant` on a mutation selects the project-level
run; omitting it on a read retains the project-level response or unfiltered
history shown below.

| Route | Tenant contract |
|---|---|
| `GET /tenants` | Returns the project's current valid tenant definitions as `{name, tags, environments}[]`; if the current project.yml is unavailable or invalid, uses the newest release snapshot. Unknown project returns 404. |
| `GET /status?tenant={name}` | Returns one `EnvironmentStatus` per environment in which that tenant participates. Each status has `tenant`, `environment`, `currentRelease`, `currentDeployment`, `newerRelease`, `cardsSinceLastDeploy` and `health`. With no tenant query, returns project-level statuses with `tenant: null`. An unknown tenant returns 404. |
| `GET /deployments?environmentId={id}&tenant={name}` | Returns runs matching both optional filters, newest first. An unknown tenant yields an empty list. `GET /deployments/page` adds optional `state`, `sinceUtc`, `offset` and `limit` filters and returns `{items, offset, limit, total}` for the filtered set. Limit is clamped to 1 through 50. |
| `GET /deployments/{id}` and `GET /deployments/{id}/log?step={name}` | The deployment has a nullable `tenant` field. The log response has `{deploymentId, tenant, lines}`; `step` filters lines only. A missing deployment returns 404. |
| `POST /releases/{id}/deployments` | Body `{environmentId, approve, tenant?, guidedFailure?}` selects a tenant for that release. The tenant must participate in the target environment in the release snapshot; invalid participation returns 400. Production follows the project deploy class and uses tenant-specific Stage and backup evidence for K2. A queued or waiting response is a `Deployment` with its `tenant`. |
| `POST /deployments/{id}/approve`, `/reject`, `/cancel` and `/intervention` | Address the run by id and use its stored tenant. Approval reevaluates that tenant's lifecycle facts and may set `guidedFailure`; intervention resolves a failed guided step. The response carries the run's `tenant`. |
| `POST /environments/{id}/redeploy` and `POST /environments/{id}/rollback` | Optional body `{approve, tenant?, guidedFailure?}` selects that tenant's current or previous successful release. The resulting run carries the tenant. Approval and shared host occupancy rules still apply. |

### Responsible team member and deploy knowledge (AGT-5140)

Every `Deployment` response carries nullable `responsibleMemberId` and
`responsibleMemberName`: the instance id and display name of the team member
responsible for the run, stored on the run when it is created. A run started by
a Release manager principal names that Release manager. Any other new run,
including automatic class-based release creation, names the Release
manager placed in the project, else a Release manager placed at the workspace
whose scope covers the project. Inactive and retired members are never named.
Without a Release manager, or when the lookup fails, both fields are `null` and
the deploy proceeds. Runs written before AGT-5140 load with both fields `null`.

| Route | Contract |
|---|---|
| `GET /release-knowledge` | Project read. Returns `{projectId, path, exists, content, digest, missingSections, hint, error, commitSha}` for `.agents/deploy/RELEASE.md` in the project repository. A missing file returns `exists: false`, `content: null` and `hint: "No deploy knowledge yet"`. A file that cannot be read, is a link or exceeds 64 KB sets `error`. `missingSections` lists the required `##` sections the file lacks. Unknown project returns 404. |
| `PUT /release-knowledge` | Needs `project.docs.write`. Body `{content, expectedDigest?}`. Empty content or content over 64 KB returns 400. The write and its path-scoped commit go through `ManagedRepositoryMutationService`; a failed commit restores the file and returns 400 with `error`. A pre-existing uncommitted change to the file, or an `expectedDigest` that no longer matches, returns 409. Success returns the stored knowledge with `commitSha`. |

The file format and the Release manager role are in the
[team definition contract](../system/contracts/team-definition.md#release-manager-and-deploy-knowledge).

`GET /releases`, `/releases/page`, `/releases/{id}`, `/environments` and
`/audit` retain their existing project-level responses. A release detail's
deployment list can include runs from several tenants. `GET /api/deploy/matrix`
returns `{environmentKinds, projects}`. Each project row retains `statuses`
for project-level cells and adds `tenantStatuses`, with an `EnvironmentStatus`
per participating tenant and environment. Optional `?tenant={name}` keeps only
matching `tenantStatuses` and drops rows without one; project access filtering
still applies. The workspace dashboard uses these statuses to show each
tenant's current release, deployment age, state and health.

The matrix has one row per project this instance watches (AGT-3949). A project
whose repository declares no environment has `environmentsDeclared: false` and
no statuses; the dashboard lists it as "No environments declared" with the way
to declare them. A project the workspace registers but this instance does not
watch has no row, and the dashboard requests delivery lanes only for the rows
it received. The source project of the running Studio carries the instance as
a Production status even without declarations (see
[instance deploy records](../operations/instance-deploy-records.md)). That
status has `instance: {liveSinceUtc, lastRun}`; `lastRun` is `{id, state,
version, commitSha, startedAtUtc, atUtc, step}` with `state` `running`,
`succeeded`, `failed` or `stalled`. The generic `currentDeployment.state` of
the same run reads a stalled run as `failed`. `instance` is null for every
declared environment. `GET /api/projects/{project}/deploy/delivery-lanes` of
the source project places cards by the live commit: the instance lane holds the
cards that commit contains, "Waiting for release" the cards integrated after
it. The dashboard renders the first twelve cards of a lane and a "Show all"
control for the rest.

Routes, under `/api/projects/{project}/deploy`: `GET environments`, `status`
(one EnvironmentStatus per environment), `releases`, `releases/{id}`,
`releases/{id}/notes`, `cards`, `deployments[?environmentId=]`,
`deployments/{id}`, `deployments/{id}/log[?step=]`, `audit`, `actions` and
`releases/{id}/actions`;
`POST releases/{id}/deployments` (`{environmentId, approve, tenant?, guidedFailure?}`),
`deployments/{id}/approve`, `deployments/{id}/reject`, `deployments/{id}/cancel`,
`environments/{id}/redeploy` and `environments/{id}/rollback` (`{approve, tenant?, guidedFailure?}`);
`PUT releases/{id}/notes/{cardKey}` (`{text}`) rewrites one card's note of a
release (AGT-3908).
`actions` returns, per environment, the deploy of the next release and the
redeploy of the current one; `releases/{id}/actions` returns, per environment,
the deploy of that release or its redeploy where it is current. Each
`DeployActionOption` has `environmentId`, `action` (`deploy` or `redeploy`),
`releaseId`, `releaseVersion`, `allowed`, `needsApproval` and `reason`, as the
lifecycle decides them for the caller: `needsApproval` means the request waits
for the approval role required by the lifecycle. A refused action carries
the lifecycle's reason. The Deploy overview cards and the release detail render these options
as Deploy to, Request approval and Redeploy buttons.
`GET /api/deploy/matrix` returns the workspace dashboard rows, filtered to the
caller's projects. `GET /api/deploy/cards` returns card environment badges across
the caller's projects. The project-scoped `cards` route returns the same badges
for one project. Each card has `projectId`, `cardKey` and `environments`; each
badge has `environmentId`, `environmentName`, `kind`, `state`, `releaseId`,
`releaseVersion` and `atUtc`. Badge `state` is `not-deployed`, `queued`,
`running`, `succeeded`, `failed`, `cancelled`, `awaiting-approval` or
`rolled-back`. Card presence follows the ancestry of the deployed release,
including divergent release histories. `rolled-back` marks a card withdrawn by
a successful rollback and stays visible through later queued or failed attempts;
`not-deployed` means the card has no deployment in that environment. The
release notes response has `releaseId`, `version`, `preview` and `notes` entries
with `cardKey`, product-facing `text`, `maintenance` and `edited`. `text` is the
edited note, else the card title; `edited` says which. `maintenance` marks a
chore card, which sorts last and is left out of the notes the release view
shows.

`PUT releases/{id}/notes/{cardKey}` requires `project.docs.write` on the project
(`RoutePermissionCatalog`): release notes are product copy, written like project
documentation, so Developer, Admin and Owner may edit them and a deploy
permission is not needed. The body is `{text}` with at most 500 characters after
trimming; longer text returns 400. Empty or missing text removes the edit, and
the note shows the card title again. An unknown release, or a card key the
release does not contain, returns 404; the card key matches case-insensitively.
The response is the release's notes response after the edit. Each edit appends
a `release-note-edited` entry with the actor to `audit.jsonl`.

### Release pages and the generated changelog (AGT-4788)

Owner decision E18: the release page is built from the release record, and a
release's CHANGELOG.md section is generated from the same data. The Studio
shows them under `#/projects/<ID>/releases` (the list),
`?version=<version>` (what shipped), `&view=notes` (notes and the generated
section) and `?view=changelog` (CHANGELOG.md); `#/projects/<ID>/releases/<version>`
is accepted and rewritten to the query form. The Deploy release detail and the
Operations area link there. Read-only routes, under
`/api/projects/{project}/deploy`, all requiring `project.read`:

- `GET release-pages`: newest first, one `{release, cardCount, liveIn}` per
  release. `release` is `{releaseId, version, commitSha, channel, createdAtUtc}`.
- `GET release-pages/{version}`: the page of the newest release with that
  version, or of the release with that id; 404 `{error}` otherwise. Fields:
  `release`; `previous`, the newest earlier release of the same channel and
  record kind (instance releases compare only with instance releases) at
  another commit, or null; `preview`, as for release notes; `liveIn`, the
  environments whose current release it is, with `sinceUtc` from the
  instance's live time or the current run's finish; `plans`, the cards grouped
  by plan; and `changes`.
  A card's plan is its primary Dossier (`task.json` `dossier.path`). Its
  `dossierId` and `title` come from the Dossier's `workbench.json`, else the
  folder name. Plans sort by title, and the cards without a plan come last as
  "Without a plan". Each card is `{key, title, note, maintenance, edited}`,
  where `note` is the release note above.
  `changes` is `{state, reason, documents, instructions, team members}`. `state` is
  `ready`, `pending` (read again shortly), `unavailable` (with `reason`) or
  `first-release`. Documents and instructions are
  `{group, kind, path, status, oldPath, link, linkTarget}`:
  - Document kinds: `current-state` (`docs/concepts/designated-topics/`),
    `guide` (`docs/start`, `docs/operations`, `docs/quality`), `reference`
    (`docs/system`), `dossier` (any other `docs/<folder>/`) and `document`.
    Only `.md` and `.html` pages are listed.
  - Instruction kinds: `agent-doc` (AGENTS.md, CLAUDE.md, GEMINI.md, Copilot
    instructions), `prompt` (`prompts/`, prompt rules), `skill`
    (`.agents/skills/`), `rule` (`agent-rules/`) and `charter`
    (`*.role.v1.json`).
  - `status` is `added`, `changed`, `removed` or `renamed`.
  - `link` is `wiki` (`linkTarget` is the docs-relative path), `steering`,
    `prompts`, `teamMember` or `none`. Skills, rules and charters have no Studio
    page yet.
  - `teamMembers` lists each changed `backend/Policies/team-members/*.team-member.json`
    as `{id, title, fromRevision, toRevision, status}`.
- `GET release-pages/{version}/changelog`: `{releaseId, version, changesState,
  reason, markdown}`. `markdown` is null while `changesState` is `pending`.
  `?format=markdown` answers the section as `text/markdown`, or 202 with the
  JSON body while pending.
- `GET changelog`: `{path, content}` of the project's working-tree
  CHANGELOG.md, at most 2 MB; 404 when there is none.

A read request never starts git. The tree diff of the two release commits
(`git diff --name-status -M`) runs once in the background on the first read
of a release pair. It is stored write-once in
`<TaskRepository>/deployments/projects/<project>/release-changes/<from>-<to>.json`,
and every later read uses the stored set. A failed comparison reads as
`unavailable` for five minutes and is then tried again. The product state badge
of a changed path (AGT-4785) has a slot (`productStates`) on the page and is
not computed here.

The section starts `## [<version>] - <yyyy-MM-dd>` and a
`<!-- generated-release-section: <version> -->` marker. It has one `###`
group per plan with `- <note> (<key>)` lines (maintenance notes prefixed
`Maintenance:`), then `Documents and guides`, `Instructions` and `Team members`.
`scripts/release/changelog-section.sh --project <name> --version <version>`
prints it, `--out <file>` writes it, and `--changelog CHANGELOG.md` inserts it
above the newest released section, replacing a section it wrote before for the
same version. Hand-written sections up to 0.9.5 stay as history.

Edits live in
`<TaskRepository>/deployments/projects/<project>/release-notes.json`, next to
the releases, so release files stay write-once. The file maps release id to an
object of card key to edited text, and holds only edited notes. It is written
as a flushed temporary file and moved into place.
Deployment `state` uses `queued`, `running`, `succeeded`, `failed`, `cancelled`
and `awaiting-approval`. Step `state` also permits `pending` and `skipped`.
EnvironmentStatus `health` is `healthy`, `unhealthy` or `unknown`.

Environments follow an explicit lifecycle order (AGT-3276 D6 A). A JSON
declaration may set `order`, a whole number from 0 to 1000; without it Stage
sorts as 100, Production as 200 and every other kind as 300, ties by id.
Stage, Production and every declaration with an explicit `order` except
previews enter the lifecycle in that order. A kind other than `stage` and
`production`, such as a Dev environment of kind `other`, has the environment
kind `other`, and lifecycle phases name it by its environment id. Without
`order` such a declaration stays a direct-deploy target outside releases. A release on the standard lifecycle gains a phase for each such
environment at its position: automatic without approval, Owner or Maintainer
when `protected`, and requiring the phase before it. K2 Staging starts at
integration. An automatic Dev phase before it starts on its own. Named
lifecycles, such as a hotfix that skips Staging, keep exactly their phases.

`GET lanes[?releases=N]` is the read model of the board's Delivery section
(AGT-3276 D5 L-B). It returns `projectId`, `releaseDepth` (N, default 5,
clamped to 1 to 50) and `columns`: first `integrated`, the archive-inclusive
cards with a verified integration that no release names yet (in `landed`),
then one column per environment in lifecycle order with `currentRelease`,
`lastRun` (state, trigger, time), `health`, `pendingApproval`, `landed` (cards
of the current release and the releases before it, newest first, bounded to N
releases), `waiting` (the environment's `CardsSinceLastDeploy`, without
releases whose lifecycle skips the environment) and `rolledBack`. A card
entry has `key`, `releaseId`, `releaseVersion` and `rolledBack`; a rollback
moves the withdrawn release's cards back to `waiting` and marks them rolled
back. Membership follows release creation order, as the status projection
does, so the read runs no git. Card lane states never change.
The integrated column uses a project-local verification map. Writes and
deletions through `IntegrationVerificationStore` update the next response;
changes made directly to verification files are reconciled no later than the
first Delivery read after the five-minute interval elapses. Warm reads do not probe
every verification file. The process retains at most 4,096 recent store
publications. A project that falls behind that window scans its current cards
once on its next read, so pruning cannot hide a verification change.

AGT-3538 measured the route on this runner host with the same generated
3,000-card fixture and `TestServer` request to
`/api/projects/demo/deploy/lanes`: one warmup, then 20 sequential warm reads.
Each row is the median in milliseconds. A callback timed the code inside
`DeployService._gate`; HTTP timing includes the handler and response body.
On 9 November 2026, the required before commit was the result of
`git merge-base HEAD origin/develop`, `ea372702d`. The benchmark ran with
`HEAD` checked out at that commit. The after run used delivery `65d6e6109`.
Both commits have identical tracked trees, so this pair measures host variation
and does not quantify an implementation change.

| Version | Request | Deploy lock hold |
| --- | ---: | ---: |
| Before, merge base `ea372702d`, 9 November | 184.79 ms | 1.49 ms |
| After, delivery `65d6e6109`, 9 November | 199.73 ms | 1.52 ms |

The earlier 8 November comparison used `433f34c6b`, the parent of the
original delivery, as its baseline. It measured 211.83 ms per request and
208.83 ms inside the lock, versus 178.40 ms and 1.36 ms after the change.
That commit is not the required merge base for this delivery. Other jobs were
active on the shared host during the 9 November runs, so these are host
measurements, not an isolated latency guarantee. The repository benchmark
test wrote the merge-base sample to
`JOB_RESULTS_DIR/delivery-columns-merge-base.md` and the current-delivery
sample is preserved in `JOB_RESULTS_DIR/delivery-columns-current.md`.

The board renders it as the Delivery group after "Done & Decide" (AGT-3316,
`<app-delivery-section>`): one column per read-model column, landed cards, a
Waiting divider, then waiting cards, each as the standard task card. Columns of
several projects on the workspace board merge by column id. Only cards in the
filtered board feed render, so every count is the sum of visible tiles. The
display option "Furthest environment only" shows each card once. The section
refreshes on task events and on the 30-second deploy poll.

The deploy host uses a credential with only `runner.deploy`; its service
identity must match `targetHostId`. In the managed host record, the deploy
principal and host id are the same enrolled `runner_<id>` value. Schema 2
secret variables resolve through the secret provider under the claimed job's
lease. Legacy template `secretRefs` use a local directory of host-held files.
Secret values do not enter job state or audit history. The claim response
carries resolved plain values and `secretVariableRefs`
(variable name to provider entry name), never secret values. The secret
resolution response returns a value to the authorized host for execution.
The host applies the mapping to the workload variable name; a provider entry
may have a different name. Legacy container jobs can read host-held secret
files and write a private temporary Docker environment file. Static jobs
reject workload variables because they have no runtime environment.
The managed `remote-runner-onboard.sh --role deploy` path installs the separate
`agent-runner-deploy.service` and generated `deploy.env` for the host.

A container environment with `"destination": "edge"` is hosted by the
run-target role instead (IP-1, `RUNNER_ROLE=run-target`). It declares
`domains`, `edge` (`acme` or `cloudflare`), `healthPath`, plain `variables`, and
`resources`. The run host polls its desired state, starts each new revision
next to the running one behind an edge Caddy, and switches traffic only after
the health check passes. It keeps the previous revision for rollback,
restarts crashed apps with backoff, and rolls a crash-looping revision back.
It removes an app only on Studio's explicit removal signal. For production
and stage, Studio sends that signal only after an operator confirms the
pending removal or the repository holds a tombstone (`"removed": true`).
Domains must fall under the project's operator-owned suffixes. Secrets reach the
app as files on tmpfs, named by `<NAME>_FILE`. The same deploy jobs,
promotions, and automatic rollback apply. See the
[runner domain map](../system/domains/runner.md#run-target-host-app-hosting-ip-1).

Status: concept and initial workflow implemented, 2026-07-11. The shared
Deployment contract now includes DEP-1 history and DEP-2 repository-derived
targets. Runnable deploy-stable and descriptor targets launch normal visible
CLI tasks (DEP-3), and the first bounded PDU compiler turns repository-script
commands with declared typed slots into a human-reviewed run form. Its operator
surface uses labelled command and parameter controls, progressively discloses
the generated source, and shows empty, loading, field-error, and valid preview
states. Package release targets remain delegated to Publishing. The richer
shared live-progress presentation and broader natural-language compiler remain
future refinements.

Promotion of the complete integration stream and the separate stable freeze use
the decided [release-semantics contract](release-semantics.md). Deployment owns
the project-specific executable steps; it does not redefine acceptance or hide
unreviewed work from a release manifest.

Mockup:
[mockups/deployment-first-class.html](mockups/deployment-first-class.html).

## Decision in one paragraph

**Deployment becomes a first-class per-project surface, the way Project URLs
already are.** Every project gets a **Deployment page** that shows its deploy
targets, their current state, and their run history. The known cases are modeled
as **scenario templates** (the Studio `deploy-stable` cycle, a Caddy site deploy
on the `agent-orchestrator-web` VM, and a NuGet/npm release via tag push). Where
no template fits, the operator describes the deployment as a **prompt**, and the
prompt is compiled into a small **dynamic UI** (fields, parameters, one run
button) for launching concrete deploys. Every actual run - template or
prompt-defined - executes through the existing **visible CLI-task substrate**
(AGT-2093), so progress, chat, operator input, and durable history come for
free. The read-only start (DEP-1: a Deployment page that renders the existing
`deploy-stable` history from git and logs) is small; the template runner and the
prompt-to-UI compiler are separate later slices.

## 1. Why deployment is a product object

Deployment is real, recurring work that today lives entirely outside the
product. It happens in a terminal, from memory, per project:

- the Studio itself ships through the `deploy-stable` cycle - the devspace-level
  `update-stable.sh` stops stable, pulls, and restarts, driven by
  [`restart-stable-after-batch.sh`](../../scripts/supervisor/restart-stable-after-batch.sh),
  which already appends a structured record to
  `<workspace>/logs/stable-restarts.jsonl` per restart;
- a public site is served by a reverse proxy (Caddy) on the
  `agent-orchestrator-web` VM
  ([linux-runner-host](../operations/setup/linux-runner-host.md) documents the
  same-origin `/api` + `/hubs` reverse-proxy shape);
- packages ship through a tag-push release picked up by an existing GitHub
  Actions workflow, already modeled read-only by
  [publishing workflows](publishing-workflows.md) (PUB-1 / PUB-2).

Deployment is **super fuzzy**: it differs per project and resists one universal
model. What changed is the substrate. AGT-2093 gives us **lightweight,
first-class CLI tasks with full visibility** - the same object the Remote Hosts
onboarding already reuses (AGT-2094): "the action creates a normal visible CLI
task, so the existing task conversation owns live output, operator input,
completion, and durable history"
([linux-runner-host](../operations/setup/linux-runner-host.md)). Once a deploy
run *is* a visible CLI task, deployment stops needing its own execution engine.
It needs a **page to see it**, **templates for the known shapes**, and a **way to
describe the unknown ones** - which is exactly this concept.

The user-facing name is **Deployment** (a project surface). A single configured
deploy path is a **target**; one execution is a **run**. This mirrors the
publishing vocabulary (target / run) so the two surfaces read as siblings, not
rivals.

## 2. The three shapes of deployment

Deployment splits cleanly into three shapes. The product models all three with
one page and one execution substrate; only the *definition* of a run differs.

| Shape | Where the run definition comes from | First examples |
|---|---|---|
| **Template** | A repository-recognized pattern with a known parameter set. | `deploy-stable` cycle, Caddy site deploy, NuGet/npm tag-push release. |
| **Prompt** | An operator prompt compiled into a dynamic UI. | Any project-specific deploy that no template matches. |
| **Derived (read-only)** | Facts already in git and logs, shown without a run action. | `deploy-stable` history from `stable-restarts.jsonl`; publish deltas from PUB-1. |

The derived shape is deliberately first: it is honest, safe, and immediately
useful, and it is what DEP-1 ships.

## 3. Scenario templates (the known cases)

A **template** is a named deploy shape with a small, typed parameter set and a
single command path, executed as a CLI task. Templates are how we avoid asking
the operator to re-describe a deployment the product already understands.

The three first templates are modeled on processes that exist today. They are
descriptions of reality, not new automation:

### 3.1 `deploy-stable` cycle (Studio self-deploy)

The Studio ships to its own stable seat. Stable never restarts itself
(ADR-0021); an external watcher counts new jobs in the review lane, checks that
stable is idle, then runs `update-stable.sh` and records the outcome.

- **Parameters:** target seat (stable), restart threshold (informational), a
  confirmation that stable is idle.
- **Run:** a CLI task that invokes the existing update script and streams its
  output; on success it verifies the runner resumed
  ([`resume-runner.sh`](../../scripts/supervisor/resume-runner.sh)).
- **History source:** `logs/stable-restarts.jsonl` (`headBefore`, `headAfter`,
  `jobsSinceLastRestart`, `durationSeconds`, `status`) plus the git range between
  the two HEADs. This is the DEP-1 read-only view - it needs no new run action.

### 3.2 Caddy site deploy (`agent-orchestrator-web` VM)

A public site is deployed behind a Caddy reverse proxy on a remote VM. The
deploy is a build plus a file sync plus a proxy reload on the host.

- **Parameters:** target host, source branch, site path, whether to reload the
  proxy.
- **Run:** a CLI task that executes the deploy over SSH on the remote host - the
  same remote-command pattern the Remote Hosts onboarding already uses through
  [`remote-runner-onboard.sh`](../../scripts/remote-runner-onboard.sh).
- **History source:** the CLI-task run history for this target, plus the deployed
  revision recorded per run.
- **Routing vs publishing.** A site published by a **workflow** (GitHub Pages /
  `deploy-pages`) is a *publishing* website target and stays owned by
  [publishing workflows](publishing-workflows.md) (PUB-1). A site deployed to a
  **host over SSH** (Caddy / rsync) is a *deployment* template target. The
  trigger mechanism - workflow versus host command - decides which surface owns
  a given site; the two never derive the same site twice.

### 3.3 NuGet / npm release via tag push

A package ships when a `vX.Y.Z` tag is pushed and an existing GitHub Actions
workflow publishes it. This template does not re-implement publishing; it is the
**launch surface** over the derivation and guarded actions that
[publishing workflows](publishing-workflows.md) already own.

- **Parameters:** ecosystem (derived), suggested next version (editable),
  release notes source.
- **Run:** delegates to the PUB-2 guided action (clean-worktree check, manifest
  bump, one release commit, atomic `HEAD` + tag push). The product never runs
  `npm publish` / `dotnet nuget push`; Trusted Publishing and the workflow stay
  authoritative.
- **History source:** the target's release tags and workflow-dispatch run
  status, already surfaced by PUB-1.

Templates are **derived from repository facts plus a repository-owned
descriptor**, never from an opaque setting stored outside the repo. Fact-only
derivation holds for the derived and release shapes; a host-bound template such
as Caddy additionally needs a small repository-owned descriptor for its host and
site path (§6), because SSH host identity is environment, not a repo fact. A
project that has none of these shapes simply shows no templates rather than an
invented one.

## 4. Prompt to dynamic UI (the individual case)

Most projects will have at least one deploy that no template matches. Instead of
forcing every such case into a bespoke feature, the operator **describes the
deployment in a prompt**, and the prompt is compiled into a **dynamic UI**: a
small set of typed fields, sensible defaults, and one run button. Submitting the
UI launches a CLI task with the resolved values.

The flow:

1. **Describe.** The operator writes a prompt: "Deploy the docs site: build with
   `pnpm build`, rsync `dist/` to `web@vm:/srv/docs`, reload Caddy. Let me pick
   the branch and choose whether to purge the CDN."
2. **Compile.** The product extracts a **UI schema** from the prompt - a bounded
   list of typed parameters (branch: enum of branches; purge-CDN: boolean;
   confirm: required), a human title, and a command intent. The schema is
   reviewable and editable; the operator confirms it before it becomes a
   reusable definition.
3. **Persist.** The confirmed definition is saved as a repository-owned deploy
   descriptor (see §6) - so the dynamic UI is now a stable, versioned target,
   not a one-off.
4. **Run.** Filling the fields substitutes the values into the compiled command
   template and launches it as a CLI task. Progress, chat, and history are the
   CLI task's, exactly like a template run.

The safety boundary is worth stating precisely, because "the UI has no execution
authority" is true but not the interesting claim - the interesting question is
what the *executor* is allowed to do. A PDU does **not** compile to a free-form
agent prompt (which would be unbounded shell); it compiles to a **bounded
command template with typed slots** - the same shape as a §3 template, only
authored from a prompt instead of recognized from repo facts. The dynamic UI
fills the slots; it never rewrites the command. Classifying an ask as
"dangerous" is a **compile-time, human-reviewed** step, not a runtime model
judgement: the compiler reduces the prompt to a bounded command and **flags
anything it cannot bound** (raw shell, an unpinned secret, a destructive verb),
and the operator sees and edits the template before it is saved or run. An ask
the compiler cannot bound stays flagged until the operator resolves it; it never
silently degrades into a free agent prompt. This is deliberately **weaker** than
a code-pinned template, and the card owns that cost: a PDU trades the correctness
guarantee of a pinned command path for flexibility, and its safety rests on human
review of a bounded template, not on the substrate.

## 5. Meta-pattern: dynamic UI from a prompt

"Compile a prompt into a small dynamic UI, then execute through the CLI-task
substrate" is a **reusable product pattern**, not a deployment-only trick. It
will recur wherever a task is *shaped* (has a small, stable parameter set) but
not *templated* (common enough to hard-code). Deployment is its first home; the
same pattern fits ad-hoc maintenance jobs, data backfills, and one-off
operational runs.

Name it explicitly so later work reuses it rather than reinventing it:
**Prompt-defined dynamic UI (PDU)**. Its contract:

- **Input:** a natural-language prompt plus the project context.
- **Output:** a bounded, typed UI schema (fields, types, defaults, required
  flags, a title, a command intent) that a human reviews and edits.
- **Persistence:** the confirmed schema is repository content, versioned and
  diffable - not a hidden model artifact.
- **Execution:** always the CLI-task substrate. The compiled artifact is a
  bounded command template with typed slots, not a free-form agent prompt; the
  UI fills slots and never holds execution authority.

### When template, when prompt

| Use a **template** when | Use a **prompt UI** when |
|---|---|
| The shape is recognized from repo facts (workflow, script, manifest). | No template matches and the deploy is project-specific. |
| The parameter set is known and shared across projects. | The parameters are idiosyncratic to this one project. |
| Correctness matters enough to pin the command path in code. | Flexibility matters more than a fixed command path. |
| Examples: `deploy-stable`, Caddy site, tag-push release. | Examples: bespoke rsync deploy, a custom migration run. |

A prompt UI that proves common across projects is a candidate to **graduate into
a template**. That promotion is a normal feature decision, not an automatic
step. This meta-pattern also belongs in the public working-model chapter of the
website/docs, described as one of the ways Agent Studio turns intent into
governed, visible work.

## 6. Object and storage contract

A project's deploy configuration is repository content, consistent with how
[workbenches](experimentier-workbench.md) and the
[wiki tree](../system/contracts/wiki-tree.md) store their objects as physical folders
rather than a virtual registry:

```text
docs/deployments/
  docs-site/
    deployment.json                  # target descriptor (schema + lifecycle)
    prompt.md                        # optional, the source prompt for a PDU target
```

`deployment.json` is the small query and lifecycle contract:

```json
{
  "schemaVersion": 1,
  "id": "docs-site",
  "title": "Docs site (Caddy on agent-orchestrator-web)",
  "kind": "template",
  "template": "caddy-site",
  "summary": "Build and sync the docs site, reload the proxy.",
  "parameters": [
    { "name": "branch", "type": "branch", "required": true },
    { "name": "purgeCdn", "type": "boolean", "default": false }
  ],
  "targetHostId": "agent-orchestrator-web",
  "updatedAt": "2026-07-11T10:30:00Z"
}
```

| Field | Values | Meaning |
|---|---|---|
| `kind` | `template`, `prompt`, `derived` | Which of the three shapes defines runs. |
| `template` | template id | Present when `kind` is `template`. |
| `parameters[].type` | `string`, `boolean`, `branch`, `enum`, `secret-ref` | Typed capture; `secret-ref` names a host secret, never stores it. |

Derived targets (like `deploy-stable` history) need no descriptor at all - they
are computed from git and logs. Descriptors exist only for targets that have a
run action. There is no `registry.json`; the folders are the model. Runs
themselves are **not** stored here: a run is a CLI task, and its record lives in
the task store, referenced by task key.

## 7. Execution is always a CLI task

Every deploy run is a normal visible CLI task (AGT-2093). This is the load-
bearing decision that makes deployment cheap to add:

- **Progress, chat, and history are free.** The task conversation already owns
  live output, operator input, completion, and durable history. Deployment does
  not build a second progress model.
- **The Deployment page launches and links, it does not execute.** Pressing run
  from a template or a prompt UI creates a CLI task through the existing task
  mutation boundary and then shows that task's live surface. The page is a
  launcher and a history view over deploy-tagged tasks.
- **The deployed revision is justified by a test run.** The normal launcher
  choice is the latest completed successful project test run. The visible task
  records its run id, exact commit, and distance to Head. Selecting Head is a
  reasoned exception and does not let an older green run bless newer commits.
- **Secrets stay on the host.** A `secret-ref` parameter names a
  host-managed secret; the product injects nothing. GitHub authorization for the
  release template comes from the operator's `gh` session, exactly as
  publishing-workflows requires.
- **The running deploy uses the CLI-progress pattern.** A live deploy renders in
  the same progress/step/chat layout as any CLI task, so operators already know
  how to read it. The mockup demonstrates this third view.

What the substrate gives for free is the **plumbing** - progress, chat, live
output, and durable history. It does **not** give deploy *correctness*: the
command path, host secrets, a health check, and rollback on failure are still
per-target work that each template (or PDU command) must get right. This concept
makes deployment cheap to *see and launch*; the hard parts of a specific deploy
stay as hard as they are.

## 8. Deployment page (read-only first)

Under each expanded project, **Deployment** is a first-class Explorer row (a
sibling of Wiki, Dossiers, and Project Hub), and a full-bleed page when
opened. The page has three regions:

Project Overview may render a compact last-deploy and pending-delta summary as
an entry point to this page. That block consumes the same DEP-1 summary contract
as Deployment itself. It does not parse `stable-restarts.jsonl` or git again,
persist a second last-deploy truth, or gain a separate run action.

```text
+-- Deployment (project) ---------------------------------------------+
| Targets            | History                                        |
|  deploy-stable  ●  |  vX @ab12  ->  @cd34   3 tasks   42s   ok       |
|  docs-site (Caddy) |  ...                                           |
|  NuGet 0.3.1       |                                                |
|  + Describe a deploy (prompt)                                       |
+---------------------------------------------------------------------+
```

- **Targets** lists derived + templated + prompt targets, each with a quiet
  status (dot or tint, never a colored left bar -
  [style-guide R1](../quality/design/style-guide-hard-rules.md)).
- **History** shows recent runs for the selected target. For `deploy-stable`
  this is read straight from `stable-restarts.jsonl` and the git range; no run
  action is required.
- **Describe a deploy** opens the prompt-to-UI flow (§4).

Counts reconcile to visible children (R3). Settled runs render quietly; only a
currently-running deploy carries an acute signal (R4). Both themes, keyboard
access, reduced motion (R5). The page never centers itself in a narrow column
(R2).

## 9. Invariants and non-goals

- Deploy targets are derived from repository facts and repository-owned
  descriptors, never from opaque stored settings.
- Every run executes as a visible CLI task; deployment owns no second execution
  engine, progress model, or scheduler.
- Every normal deployment names the successful test run and exact commit that
  justify it. A Head exception records its reason durably in the deployment
  task.
- The Deployment page and any prompt-compiled UI capture parameters and launch
  tasks; they never hold credentials, secrets, or direct execution authority. A
  PDU compiles to a bounded command template with typed slots, never a free-form
  agent prompt.
- Secrets are named by reference and stay host-managed; the product injects
  none.
- The release template delegates to publishing-workflows; the product never runs
  `npm publish` or `dotnet nuget push`.
- Derived/read-only history is shown without inventing numbers; when there is no
  reliable record the page stays quiet (matching PUB-1's discipline).
- Aggregate counts equal visible children; settled runs are calm; both themes,
  keyboard, narrow layouts, reduced motion, and no colored left accent bars are
  part of every slice.
- The first version is not a CD platform, a pipeline engine, an environment
  promotion graph, a secret store, or an approval-workflow system.

## 10. Boundary with adjacent systems

| Object | Primary question | Owns | Relationship to deployment |
|---|---|---|---|
| Publishing workflows | Is something publishable, and ship it? | Package + workflow-published site target derivation + guarded release actions (PUB-1/2). | The release template is a launcher over it; host/SSH sites are deployment's, workflow/Pages sites stay publishing's. |
| [Project URLs / iframe](distributed-agent-studio-target-architecture.md) | Where does the running result live? | Configured per-project URLs and previews (AGT-2095). | A deploy target may point at a Project URL to preview the deployed result. |
| Dossiers | What should we see and decide? | Repository HTML experiments + decision-to-task (AGT-2084). | A deploy prompt is a decision that spawns a run, not an experiment. |
| Remote Hosts onboarding | Provision a runner host. | Visible-CLI-task provisioning over SSH (AGT-2094). | Same CLI-task substrate and same remote-command pattern as a Caddy deploy. |
| CLI-task substrate | Run and see one command. | Lightweight visible CLI tasks (AGT-2093). | The execution layer for every deploy run. |

Deployment is the **launch-and-history surface**; publishing owns package/site
release actions; the CLI-task substrate owns execution; Project URLs own the
live result. Deployment does not absorb any of them.

## 11. Implementation slices and honest size

The complete feature is **large**: it crosses repository discovery, a new
Explorer surface and page, template runners, a prompt-to-UI compiler, task
mutation, and read-only history over two data sources. It should be an Epic or
coordinated card family, not one coding card. The first read-only cut is small.

| Slice | Honest size | Scope | Acceptance boundary |
|---|---|---|---|
| **DEP-1: Deployment page, `deploy-stable` history (read-only)** | M | Add the Explorer row and page; render `deploy-stable` runs from `stable-restarts.jsonl` + the git HEAD range. No run action. | History reconciles to the log; empty/missing log stays quiet; the per-row git range is batched/cached (no per-row git spawn - see the AGT-2007 git-info work); both themes; no left accent bars; no execution path. |
| **DEP-2: Template targets, read-only** | M | Implemented: derive tag-push-release targets via Publishing, deploy-stable from repository facts, and host/SSH targets from repository-owned descriptors. | The shared summary returns no invented target when facts or descriptors are absent; workflow-published websites stay Publishing's. |
| **DEP-3: Template run over the CLI-task substrate** | M/L | Implemented: parameter capture and confirmation launch deploy-stable and runnable descriptor targets through `VisibleCliTaskService`. | The action creates a normal Ready task through the existing mutation boundary; secrets remain references; release targets delegate to Publishing. |
| **DEP-4: Prompt-to-dynamic-UI compiler (PDU)** | L | Initial bounded compiler implemented: a prompt declaring a repository script command and typed slots renders a review form and launches through the same CLI-task substrate. Descriptor persistence and richer natural-language extraction remain follow-up scope. | Shell chaining, redirection, undeclared slots, and commands outside `scripts/*.sh` are surfaced as non-runnable warnings. |
| **DEP-5: Running-deploy view in the CLI-progress pattern** | S/M | Present a live deploy in the shared CLI-task progress/step/chat layout from the Deployment page. | Reuses the existing CLI-task live surface; acute only while running; settles quietly into history. |

DEP-4 is the risk-bearing slice (prompt-to-schema extraction, safety review,
persistence). DEP-1 and DEP-2 are safe read-only starts that deliver value
before any run action exists. Dependency order: DEP-1 -> DEP-2 -> DEP-3, with
DEP-4 after DEP-3 and DEP-5 alongside DEP-3.

## 12. Feature handoff status

The concept began as a production-code-free handoff, but the first workflow is
now implemented. DEP-1 and DEP-2 share one backend projection for history and
repository-derived targets. DEP-3 launches runnable targets as normal Ready CLI
tasks, and the bounded first DEP-4 compiler turns a repository-script command
with declared typed slots into the same reviewed run form. The remaining
follow-ups are descriptor persistence, broader natural-language extraction, and
the richer shared live-progress presentation described in DEP-5.

## 13. Second-opinion pass

An independent product and architecture review was applied on 2026-07-11. It
challenged the first draft on scope creep, execution ownership, prompt safety,
site-derivation ownership, and honest read-only limits. The resulting changes
are part of this concept:

- deployment explicitly owns **no execution engine**; every run is a CLI task,
  and the page is a launcher plus history view, not a runtime;
- the release template **delegates** to publishing-workflows, and §3.2 adds an
  explicit **site-ownership routing rule** (workflow/Pages sites are
  publishing's; host/SSH Caddy sites are deployment's) so no site derives twice;
- the prompt-to-UI safety story was sharpened: a PDU compiles to a **bounded
  command template with typed slots, not a free-form agent prompt**, danger
  classification is a **compile-time human-reviewed** step, and the card now
  **owns that a PDU is weaker than a code-pinned template** rather than implying
  parity;
- "derived from repo facts, never a stored setting" was corrected to **facts
  plus a repository-owned descriptor**, because a Caddy host/SSH identity is
  environment, not a repo fact; DEP-2's acceptance is scoped accordingly;
- §7 now states plainly that the substrate gives **plumbing, not deploy
  correctness** (command paths, secrets, health check, rollback stay per-target
  work), so "cheap to add" is not oversold;
- secrets are **named by reference and stay host-managed**; the product injects
  none; the read-only history is **quiet when there is no reliable record**,
  matching PUB-1's no-invented-numbers discipline;
- DEP-1 was re-rated **M** with a git-batching acceptance clause (the AGT-2007
  hazard), DEP-1/DEP-2 stay **read-only** so the first cut ships value without
  any run path, and DEP-4 is the single large risk slice.

The interactive mockup demonstrates the three views (Deployment page with
templates, prompt-to-dynamic-UI, and a running deploy in the CLI-progress
pattern). Its simulated run output and compiled schema are illustrative, not
product behavior.
