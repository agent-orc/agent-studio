# PROD promotion and rollback

AGT-5036 implements AGT-4893 slice S8, decisions E1 and E2. PROD remains the
networked Studio installation on runner-01. The first operational promotion is
AGT-5037. The release manager decides against the project team file, the Owner
can override or hold, and a standard compatible release can be approved by
policy after 28 clean days. Use the existing
[server-first deploy](../setup/networked-deploy.md) and
[quiet-point procedure](../deploy-drain-procedure.md).

## 1. Prepare and qualify

Provision the [separate identities](../setup/dev-prod-identities.md). An
operator installs the gate-capable API before enabling the promotion path.
In PROD issue a dedicated deploy reporter token in Settings, record its token
ID in the server configuration `ProdPromotion:ReporterTokenId`, and store
its plaintext only on the trusted PROD deploy host in an owner-only file.
Existing reporter tokens cannot request promotion. Set
`InstanceDeploy:SourceProject` to the Studio source project. Keep the PROD
environment target named `agt-prod`; that target requires a promotion gate.
The DEV controller and all team members have no access to this credential.

Give the project's active Release manager the project-team right
`deploy.promote-prod` with `right: "alone"` and its actual handle as holder.
The team-file coordinator applies the published rights and escalations. A
missing or invalid grant escalates to the Owner. The decision right confers
no deployment credential. Schema advances escalate to the Owner, even with
a Release manager grant.

Use the [DEV controller](../agt-dev/continuous-delivery.md) and
[rehearsal receipts](../agt-dev/receipts.md). The gate requires a switched
immutable candidate and its retained qualification journal, successful W1
through W4, convergence, canary and retirement, isolation and all four
checked injections. It reads the live deployment's `promotionSamples`; a
new deployment starts an empty history. Install a read-only
`promotionTelemetryCommand` argv in DEV's private controller configuration.
Set `promotionReaderPrefixes` to the Studio reader (`studio`) and the
registered coding and review runner IDs, and any separate gate or task-server
readers that must be present. The command must report observed metrics from
the exact installation, with written budgets agreed before the soak.
Its single JSON response has these fields:

- `environment: "dev"`, `releaseId`, `commit`, `digests`, and `at` (UTC).
- `blockers` with boolean fields `fatalStartupOrReplay`, `catalogMiss`,
  `publishRefusal`, `repeatedServiceError`, `droppedWork`,
  `unexpectedLeaseLoss`, `failedSettlement`, `stuckQueue`.
- `baseline` and `measured`, each with the same workload identifier
  `workload` and positive request count `requests`. Each has measured
  `errorRate`, `p95Milliseconds`, `queueSeconds`, `throttledSeconds`,
  and `workerCapacityDeficit`. The baseline includes `budgets` with the
  maximum permitted increase for each of those metrics.

The controller samples on each delivery timer tick. It checks external health,
exact pod images, Flux convergence, the reader inventory and runtime telemetry.
The clock starts only after candidate canary admission and convergence.
A missing sample interval over 90 seconds, invalid reader/convergence/runtime
evidence, a changed baseline, or consecutive failed health samples restart
qualification. A current healthy sample and 24 hours of continuous qualifying
observations are required. The controller retains 26 hours of samples per
deployment. A held or missing telemetry command cannot qualify.

Book the soak with the DEV controller before the staffed window. The
qualification journal must already be attached, and the 24-hour soak begins
after canary admission. Use `hold` to extend the DEV release reservation until
the staffed PROD window ends. Collection and candidate builds continue while
DEV delivery is held. Copy the private journal to the trusted PROD controller
through the operator's approved evidence transfer. Refresh it during the
window so the last observation is at most 90 seconds old. DEV does not reach
PROD with a deployment token.

Prepare the PROD manifest independently of DEV, using the existing
networked manifest contract. Set `targetEnvironment` to `agt-prod`, pin the
registry repositories for API, web, Operations Server and Operations Agent in
`images`, and add `prodPromotion`:

| Field | Private installation value |
|---|---|
| `project` | Exact configured instance source project. |
| `origin` | Exact PROD HTTPS origin. DEV origin and redirects are refused. |
| `tokenFile` | Dedicated owner-only PROD reporter token. |
| `devJournal` | Directory containing the current DEV controller journal, candidate and qualifications. |
| `readinessFile` | Owner-controlled exact plan readiness receipt, described below. |
| `verifyCommand` | Operator-owned bounded PROD verification argv, described in part 2. |

Use the retained exact DEV image record. Mirror its API, web and Operations
images by digest into the PROD registry without retagging or rebuilding
content. Native networked engine, runner and gate archives and review images
are platform-specific deliverables. Prepare and retain them once from the same
green source commit before the window, using the networked adapter's existing
build commands. Retain the proven mapping from the DEV runner image digest to
the native worker release and its checksums. The promotion consumes retained
artifacts and does no build. The native worker mapping and exact networked
artifact availability must be established before cutover.

Make the fresh private startup preflight on current PROD data with the exact
mirrored API image, as described in the networked deployment runbook. Capture
the live snapshot. Use the snapshot's SHA-256 manifest binding, environment,
and full live identities in the operator request. The server snapshot includes
`environmentSettingsSha256`, the digest of the installed environment file.
The plan requires exact startup and verification receipts no older than two
hours. The deploy checks the captured identities again before any switch.

In the private readiness JSON, record observed facts and recovery scope:

- `environment: "agt-prod"`, `releaseId`, full `commit`, all five DEV
  `digests`, `manifestSha256`, `planSha256` (hash of the actual plan file),
  `checkedAt` (UTC), and `settingsSha256` matching the captured PROD settings.
- `targetApproved`, `settingsPinned`, `retainedImages`, `retainedArchives`,
  `backupVerified`, `restoreVerified`, `quietPoint` and `admissionChecked`
  are true only after the respective operator check passes.
- `backupId` identifies the verified recovery archive. `schemaCompatible`
  and `rollbackApproved` are explicit booleans. A schema advance cannot
  approve in-place rollback. Record and approve its maintenance recovery scope.
- `operationsImages` maps `operations-server` and `operations-agent` to
  their PROD repository references pinned by the exact DEV digests.
- `runnerImageDigest` is the DEV runner digest. `networkedArtifacts` maps
  `engine`, `agent_host`, `gate_worker` to the existing adapter artifact
  shape (`commit`, immutable `ref`, lowercase `sha256` without prefix).
  `networkedReviewImages` maps each review host id to its retained adapter
  receipt (`commit`, `agentHostSha256`, `planDigest`, `imageRef`,
  `releaseId`). Preserve the archives and review manifests with the plan.

Keep the exact plan, readiness file, and manifest mode 0600. A changed
readiness receipt, environment settings, target or digest requires a new plan
and decision. Use the actual observed facts; a rehearsal fixture does not
grant a production switch.

## 2. Approve, verify and hold (G5)

From the PROD operator seat during the staffed window, set `commit`,
`manifest`, `request`, `plan` and `journal` to the actual SHA and private
absolute paths. Use the PROD studio-op profile. The existing preflight
and snapshot commands are documented in the networked runbook.

```sh
studio-op deploy plan --target-version "$commit" --operator-request "$request" --json > "$plan"
sha256sum "$plan"
bash deploy/networked/deploy.sh propose "$commit" --manifest "$manifest" --plan-file "$plan"
bash deploy/networked/deploy.sh deploy "$commit" --manifest "$manifest" --plan-file "$plan" --journal "$journal"
```

The proposal has no deploy effects. An approved plan can be consumed in the
same window, with a fresh check immediately before the switch and subsequent
mutations. The promotion decision in Delivery links to the decision record
with the release, digests, plan, decider and decision mode. The Owner can
select the hold decision, override to Hold promotions, and later override to
Lift hold. The control persists across candidates. The Owner can also
override the exact promotion decision using the existing decision-record
override form and a reason. Any hold stops forward promotion. A red evidence
check still holds after an owner decision.

The 28-day policy requires a verified successful gated PROD rollout at least
28 days ago, after the last known failed, partial or rolled-back PROD rollout.
An open deployment record holds automatic approval. A rollback resets the
period and requires a new successful promotion to begin the next period.
Schema advances and releases without approved compatible rollback stay under
explicit approval. The policy records itself as decider.

After the server-first switch, check edge availability and the exact API,
web and Operations image digests before touching the rest of the fleet.
The configured `verifyCommand` receives three extra arguments: phase
(`edge` or `fleet`), candidate commit, and plan SHA-256. It must return a
JSON receipt with `phase`, `commit`, `planSha256`, UTC `checkedAt`,
`edgeAvailable: true`, and `serverDigests` with keys `api`, `web`,
`operations-server`, `operations-agent`. For `fleet` require
`digests` equal to all DEV digests (including the verified source mapping
for native runner artifacts), `workerReceipts: true` and
`authorizedCanary: true`. The command runs a small authorized PROD canary
with the agreed account cap and verifies current worker receipts. It returns
a nonzero exit on red or missing observations. Report observations made
within the last minute. No routine admission opens until the fleet evidence
passes. Red edge, identity, worker or canary evidence stops the rollout,
leaves the remaining admission held, and records the recovery requirement.

The Release manager reports every outcome; the Owner confirms and maintains
the hold while recovery is outstanding. The deploy runner writes the
deployment record before its first mutation, and publishes the terminal
record from the durable journal. If reporting is interrupted, replay it:

```sh
bash deploy/networked/deploy.sh report-promotion "$commit" --manifest "$manifest" --journal "$journal"
```

## 3. Fenced compatible rollback and partial worker recovery

Leave the release hold in place. Record the red G5 receipt, current host
identities, server switch owner and the captured prior image and archive
references. Confirm the prior API can read the current store. The existing
server rollback starts the older pinned image in read-only verification mode
and obtains a higher serving generation. If the candidate still owns the
switch and the original plan approved compatible rollback, run within the
original plan window after the fixed health deadline:

```sh
bash deploy/networked/deploy.sh rollback "$commit" --manifest "$manifest" --plan-file "$plan" --journal "$journal"
```

The fence also restores the captured Operations image digests. If ownership
changed or the rollback window expired, preserve the hold and prepare a fresh
owner-reviewed recovery using the networked runbook. Never replace another
serving generation. For partial worker recovery, keep all still-drained hosts
drained, inspect the journal's `hostVersions`, step results and original
snapshot, and restore the retained gate, engine, native runner and review
artifacts on any already-switched host via the approved host recovery
procedure. Verify old reader catalog coverage and lease reattachment before
reopening admission. Recovered host health, exact release identity,
settlement and a bounded canary must be green. The Owner lifts the promotion
hold and confirms routine admission on the intended release; record all
recovery receipts, including the rollback outcome.

## 4. Incompatible downgrade, restore or forward fix and rehearsal

When the current store advanced beyond the previous release's schema, the
schema guard refuses downgrade before transferring writer custody. Keep
admission closed. Decide between a compatible forward fix and an
Owner-approved maintenance restore. Use the
[backup and restore procedure](../setup/studio-backup-restore.md) to verify and
restore the escrowed archive on an isolated scratch instance first. Account
for writes accepted since the backup, including unsettled leases, gate
journals and remote pushes. Confirm replay and old-format reads on the
intended restored release. Resume admission only when exact release,
authority generation, reader inventory, workload and restore receipts pass.

### Rehearsal log

Live rehearsal status: pending under AGT-5037 (Cut over to the DEV-to-PROD
release path). At 02:20 UTC on 21 December 2026, KORI had k3s with only the
default namespaces. The Owner accepted the fixture rehearsal for AGT-5036
and moved the live rehearsal to AGT-5037. Once DEV is installed on KORI,
the operator runs the following drills as the first step of the first
staffed window, using the compatible predecessor and lower-schema release
specified by the DEV receipt runbook. Retain the live DEV journal and
observed receipts for:

- A compatible retained-image rollback using DEV delivery's `rollback`
  action, including a partial worker recovery and return to the exact
  candidate.
- A refused incompatible downgrade using the `capture-schema` and
  `reset-and-run` paths in the rehearsal runbook.
- A verified maintenance restore or forward fix, old-format reads and
  journal replay, using W3 and the backup procedure.

Local fixture rehearsal, 21 December 2026, disposable DEV environment
repository and synthetic observations:

| Command below | Observed result |
|---|---|
| `test_prod_promotion.py` | 6 tests passed. Matching immutable release selected retained networked artifacts without rebuild. Stale/gapped observations, red health, a missing reader, an unavailable backup, an unapproved target, owner hold and red PROD verification refused forward promotion. |
| `test_dev_delivery.py` | 10 tests passed. The fixture rejected a failed push, recovered a lost reply and reverted the exact environment commit to the prior digest set. |
| `test_dev_rehearsal.py` | 8 tests passed. The real receipt validator checked W3's same-schema rollback and verified restore observations and refused the injected incompatible downgrade with the expected schema diagnostic. |
| `deploy/networked/tests/deploy.test.sh` | Passed. Failed server health triggered fenced restore; a switch owned by another operation refused rollback. |

Live rollback, downgrade refusal, restore and partial worker recovery
receipts are pending AGT-5037. Keep the operational promotion gate held
until those receipts pass.

```sh
python3 -I deploy/k8s/tests/test_prod_promotion.py
python3 -I deploy/k8s/tests/test_dev_delivery.py
python3 -I deploy/k8s/tests/test_dev_rehearsal.py
```

```sh
bash deploy/networked/tests/deploy.test.sh
```
