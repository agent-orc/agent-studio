# DEV rehearsal and release receipts

AGT-5034 implements AGT-4893 D2 and D4, slices S5 and S6, with a staged, operator-run rehearsal on KORI. The qualification command reads the exact released image record, observes DEV through its HTTPS API and namespace-scoped pod reads, and writes a local deploy journal. It does not publish an environment repository commit or schedule a promotion. Use the same immutable release record for all steps. The operator owns the environment repository switch and recovery, repository creation, authorization and provider accounts.

## Prerequisites

Complete the [KORI installation](install.md), including isolation and the two DEV runner roles. Use the DEV operator profile and DEV-only owner-authorized API token file with mode 0600. The CLI has a fixed origin of `https://studio-dev.kori.internal`, disables HTTP redirects and proxies, and sends credentials only to that origin. Use a Kubernetes context for KORI with read access to `studio-dev` pods. Schema capture also requires permission to execute a read-only command inside the DEV API pod. Cluster operations in this runbook are operator operations.

Select three immutable records in the [release image format](../../../deploy/k8s/release-images.md): the candidate, a predecessor that supports the same store schema for the overlap and rollback drill, and an older release that supports a lower attempt authority schema for the downgrade drill. Have the older release's source commit available locally. Current attempt authority schema and the recovery contract are documented in [filesystem](../../system/contracts/filesystem.md#where-jobs-live). If no suitable released predecessor or lower-schema release is available, the corresponding path holds. Never change a schema number to make a probe pass.

Use a private working directory outside the Studio source checkout and the task store. Retain the journal in the deployment's evidence directory. Keep observations, the journal and inventory together. A fresh run id and directory are required for each qualification attempt. The commands below assume an owner-operated checkout of this tooling, with the variables set to the actual absolute paths.

```sh
rehearsal=./deploy/k8s/scripts/dev-rehearsal
candidate=/absolute/path/to/candidate/release-images.json
prior=/absolute/path/to/prior/release-images.json
older=/absolute/path/to/older/release-images.json
config=/absolute/path/to/dev-rehearsal-config.json
operator_token=/absolute/path/to/dev/operator-token
coding_token=/absolute/path/to/dev/fixture-coding-runner.token
unknown_gate_token=/absolute/path/to/dev/fixture-gate-runner.token
run_id=20261220-01
attempt=/absolute/path/to/deploy-journal/rehearsals/$run_id
umask 077
mkdir -p "$attempt/observations"
journal="$attempt/journal.json"
obs="$attempt/observations"

# Common arguments, for the remaining commands in this runbook.
dev() {
  action=$1
  shift
  "$rehearsal" "$action" --record "$candidate" --config "$config" \
    --journal "$journal" --token-file "$operator_token" "$@"
}
```

The config names the DEV-owned GitHub organization, workspace, assigned coding runner, one additional dedicated DEV gate enrollment used only for the unknown-reader drill, and the actual enabled provider routes. Use the runner ids from **Settings > Access > Runners**, not user-supplied aliases. This is an example, with installation-specific names to replace. The explicit `secretReferences` list is the owner-approved inventory of names used by this rehearsal installation. Add every required DEV name, including actual GitHub App and provider references, after checking ownership. Values never appear here.

```json
{
  "origin": "https://studio-dev.kori.internal",
  "namespace": "studio-dev",
  "kubeContext": "kori",
  "devOrganization": "example-dev",
  "workspaceId": "ws-default",
  "codingRunner": "runner_dev_coding_a",
  "unknownReaderRunner": "runner_dev_rehearsal_gate",
  "remotes": {
    "DFAST": "https://github.com/example-dev/studio-rehearsal-dfast",
    "DLONG": "https://github.com/example-dev/studio-rehearsal-dlong",
    "DDATA": "https://github.com/example-dev/studio-rehearsal-ddata",
    "DASSET": "https://github.com/example-dev/studio-rehearsal-dasset"
  },
  "providerRoutes": {
    "codex": ["api.openai.com:443", "chatgpt.com:443"],
    "claude": ["api.anthropic.com:443"]
  },
  "canaryMaxUsd": 0.1,
  "secretReferences": ["studio-registry-pull", "studio-bootstrap", "studio-secrets-kek", "studio-host-ca", "studio-backup-key"]
}
```

The monolith installation currently lacks the standalone Task Server live-probe admission capability. For the staffed rehearsal run, enforce the capped DEV provider accounts before any billable work. A separate account limit and the existing provider admission evidence are needed for the provider path. If an account or cap cannot be verified, leave its canary unrun and W4 held. See [DEV and PROD identities](../setup/dev-prod-identities.md#4-provider-accounts-and-the-dev-live-probe-cap).

## Reset and seed

1. Generate deterministic repository content with `"$rehearsal" export-repositories --output "$attempt/repos"`. The contents use the supported custom project definition and a non-billable shell check. `DLONG` has a two-minute check to expose active gate work during a switch. The owner creates four repositories with the config's exact URLs in the DEV-owned organization, adds the generated content on `develop`, sets `develop` as integration branch and installs only the DEV GitHub App. Give that App access to these four repositories and assign the DEV runner slots as described in the installation runbook. Use the normal Studio project onboarding checklist if a checkout or repository access needs verification. No source inputs from PROD are needed.
2. Before a subsequent rehearsal, stop admission through DEV Studio, let old attempts and gates settle, and archive old cards through their supported board actions. Restore the generated repository inputs through ordinary DEV repository commits, without force-pushing history. A held publication from an earlier drill must first be recovered or archived with its retained evidence. Verify the four repositories' `develop` refs and checks. Keep the prior journal. A new run id generates fresh card identities and preserves historical and archived cards. A retry of `seed` for the same unfinished run reuses the project and card identities it already finds.
3. While the exact predecessor is serving, run the following command. It uses `GET/POST /api/projects` and `GET/POST /api/tasks/`, with project registry handles. It leaves tasks in Backlog so the operator opens only the intended workload during each drill. It refuses an existing fixture project with a different name, workspace or remote, or earlier active work. It writes the journal intent before creating cards, so an interrupted call can be retried with the same run id. Never seed by editing task files.

```sh
dev seed --run-id "$run_id" --prior-record "$prior"
```

Projects and cards are listed in `journal.json`. In DEV, run the `DDATA` archive card through the real coding and review path on the predecessor and archive it through Studio, keeping its completed attempt. Capture the old-format archive and authority history. Collect the baseline of the same fixture workload on the predecessor, with the same number of requests, task sizes, gate checks and slot limits. Record request errors, fatal errors, p95 request latency in milliseconds, queue duration and throttling duration in seconds. Write the budgets before collecting candidate measurements. Retain the predecessor release manifest and backup.

```sh
dev capture-data --capture-id old-before
```

## Private offline PROD-shaped startup preflight

Run this step on the PROD-controlled Compose host using the existing disposable copy preflight. It needs operator root for OverlayFS, an installed Compose stack directory and the exact candidate API image already staged locally by digest. It launches with `--pull=never`, `--network none`, no Linux capabilities, no published ports and copy-on-write overlays of the installed data. The cleanup removes the container and overlays before a success is returned. The original host's logs and copy inputs remain private to that host. Run after the journal is opened and before rollout. The exported file contains only release identity, timing, outcome and the API image and network mode. No data snapshot, production secret, task payload or active lease leaves the host.

```sh
# On the PROD-controlled host, using its local checkout and exact candidate record.
sudo env STUDIO_STACK_DIR=/absolute/path/to/installed/stack \
  ./deploy/k8s/scripts/dev-rehearsal prod-preflight \
  --record /absolute/path/to/candidate/release-images.json \
  --output /absolute/private/path/to/preflight.json
```

Transfer only `preflight.json` to `$attempt/preflight.json`. The command invokes [preflight-start.sh](../../../deploy/compose/monolith-networked/preflight-start.sh) and checks its successful exact-image startup line and final healthy result. A failure or unavailable preflight holds W3. If cleanup is interrupted, resolve the private scratch session on the PROD-controlled host using the [release startup preflight recovery](../studio-host-tools.md#release-preflight) before retrying with a new receipt path. The copy is not a DEV credential or workload source.

## W1 to W4 and the four injections

The operator drives board actions and release switches while the CLI samples and captures evidence. Use the [KORI worker rollout](install.md#worker-rollout), [runtime compatibility catalog](../setup/networked-deploy.md#runtime-compatibility-catalog) and actual release archives. Provision the trusted catalog on DEV before enabling publication, keeping both predecessor and candidate reader records using the documented manual catalog format and archive checks. The KORI API's `/run/runtime-compatibility` mount is read-only. The namespace operator provisions its backing directory through the installation's storage runbook. Never add a row for the intentionally unknown reader.

Take external health samples at one-minute intervals during each normal path, recording at least two sample ids per path. Each sample records API status, commit and release tag from `/healthz` and `/api/system/version`, observed pod ids, images, actual image ids, and readiness. Supply expected sample ids in the corresponding observation. A missing or wrong-release sample holds the path. CRI image ids must attest the pinned digests. If the node reports only a config hash or a child manifest instead of the release digest, qualification holds until the exact image identity can be established. This tool currently requires the reported digest itself. No health-only promotion is possible.

### W2 overlap (start before the switch)

1. Admit `DLONG` review and gate cards on the predecessor. Arrange that a review and an integration gate are both busy when the switch starts. Record their lease/run ids, fences, holders and before timestamps. Both tasks must be distinct from the lease fixture. If there is no remote gate with retained authority on this placement, the gate proof holds. Use the existing deployment and worker rollout procedure to switch to the exact candidate. Record `switchedAt`. Use the schema guard flags in `write-env` for the rehearsal switch, supplying the observed current and supported target attempt authority schema. Do not start a second rollout before the first settles.
2. While the old worker remains active, capture the candidate and predecessor reader identities and publish `DASSET`'s `overlap-publish` card through normal review and integration. Run `capture-remote` before and after the publication. It uses `git ls-remote` on the specific DEV URL and reads task integration state after the push. Configure Git's credentials for the DEV repository before running these read commands. Record the runtime receipt id and exact pushed SHA from the `merge-into-develop-push` log and its `push-finished` event. Both the review and gate must later settle once under their original authority. Record the after identities and timestamps. Sample the candidate twice while proving this window.

```sh
dev sample --sample-id w2-1
dev capture-readers --capture-id overlap
dev capture-remote --capture-id overlap-before
# Admit overlap-publish, wait for the real integration push, then:
dev capture-remote --capture-id overlap-after --task-purpose overlap-publish
dev sample --sample-id w2-2
```

For the unknown-reader injection, let the ordinary catalog resolve, capture the cohort and remote head, and admit the distinct `unknown-publish` card. Just before its integration publication, run `attach-unknown`; it authenticates a dedicated DEV gate token and registers an intentionally unidentified reader via `POST /api/pull-gates/register`. It never claims work. The reader appears in the actual `/api/operator/runtime-compatibility/readers` response. Keep it registered during the push attempt (the real gate registration ages out after two minutes; renew with a new capture id if needed). The card's runtime compatibility blocker must name that reader and the Git head must be unchanged. After the capture, stop registrations; the unknown reader ages out under the existing rule. Allow normal catalog recovery and settle or archive the test card before collecting the final inventory.

```sh
dev capture-readers --capture-id known-before-unknown
dev capture-remote --capture-id unknown-before
dev attach-unknown --capture-id unknown-live --runner-token-file "$unknown_gate_token"
# Observe the real publication hold in the card, then:
dev capture-remote --capture-id unknown-after --task-purpose unknown-publish
```

For the dropped-lease injection, keep the dedicated `DLONG` lease card in Backlog. The following bounded command uses the existing fenced acquire, renew and release endpoints with the fixture coding runner token. It acquires a short lease without starting an agent, withholds renewal until the server's granted expiration, reacquires, checks that the fence and lease id changed and that renewal of the stale lease fails, then releases the new lease. The old lease expires even if the command is interrupted. If a replacement lease is acquired, it is released in the cleanup path. Do not run this against a task the daemon is executing.

```sh
dev drop-lease --runner-token-file "$coding_token" --output "$obs/dropped-lease.json"
```

### W1 routine work

Admit the `DFAST` routine card, run coding and review, and complete an integration gate. Capture claim, renewed lease and settlement from the server responses and attempt evidence. Admit `DASSET`'s `publish` card and record its real runtime receipt and the remote's before/after develop refs as in W2. Capture readers while publishing. Record gate and review outcomes from their pipeline evidence.

```sh
dev sample --sample-id w1-1
dev capture-readers --capture-id routine
dev capture-remote --capture-id routine-before
# Wait for the real publish card's integration push.
dev capture-remote --capture-id routine-after --task-purpose publish
dev sample --sample-id w1-2
```

Run the lost-sample path separately. `--drop` drives an external probe after journaling its expected id, discards the result before append, and leaves the scheduled id. The ordinary W1 sample checker detects the missing id and returns hold. Do not remove a persisted sample manually.

```sh
dev sample --sample-id lost-1
dev sample --sample-id lost-2 --drop
dev sample --sample-id lost-3
```

### W3 restart, rollback and restore

Keep DEV admission closed for the restart and recovery drill. Use the [backup and restore contract](../setup/studio-backup-restore.md) and [k3s rollback](../setup/k3s-install.md#rollback) on DEV only. After the candidate starts, restart it using the operator's namespace deployment procedure and capture the same archived card. The capture uses the archive and task-detail endpoints and hashes durable attempt outcomes from `/api/attempts/tasks/{taskKey}`. Compare the prior release read, candidate restart read and read after a verified restore. Use the supported backup verification and offline restore path to an empty disposable DEV location. Start the selected API over the restored data with external networking blocked, or restore the disconnected DEV installation at a quiet point and bring it back with the candidate. Verify the restored archive, attempt outcome and exact API digest before admitting fresh work. Never start a restored active lease; keep admission closed and use the recovery fencing procedure.

Rehearse same-schema rollback to the recorded predecessor through the DEV environment repository (with the observed schema guard), verify the predecessor commit and its archive read, then return to the exact candidate. Separately rehearse backup/restore across a genuine schema advance, recording the pre-advance backup id and verified restoration of its original schema on disposable DEV storage. The attempt authority schema-6 to schema-7 procedure is documented in [filesystem](../../system/contracts/filesystem.md#where-jobs-live). Reads of the restored archive must be present in the journal. If the installation has only one compatible release or the backup cannot be verified, hold W3.

```sh
dev capture-data --capture-id old-restarted
# After the verified DEV restore and return to the candidate:
dev capture-data --capture-id old-restored
dev sample --sample-id w3-1
dev sample --sample-id w3-2
```

For the blocked downgrade path, capture the actual live DEV attempt authority schema (only the schema number is read inside the API pod) and the target's supported schema from its exact source commit. The final command invokes the real `write-env` switch boundary with that lower target and checks that the refusal occurs before a dry-run output can be written. `write-env --current-schema N --target-schema M` applies the same guard before either dry-run or actual environment repository operations. Supply both schema values for rehearsal switches. The existing deploy command without these rehearsal parameters retains its existing interface. No container or Flux change is made by the downgrade injection.

```sh
dev capture-schema --downgrade-record "$older" --output "$obs/blocked-downgrade.json"
```

### W4 provider and access

Run exactly one minimal real provider canary per configured enabled route, using DEV accounts only, inside the existing [provider live-probe cap](../setup/dev-prod-identities.md#4-provider-accounts-and-the-dev-live-probe-cap). Record route, metering label, real call count, outcome and measured cost, within the configured per-route limit and the combined USD 2 budget. Do not repeat a billable call when its receipt is missing. To test quota recovery, use the account cap or existing DEV quota-admission hold, observe the refused request and then the successful recovery when the limit is released. Record the actual hold and recovery receipt ids. The synthetic stress command exercises twenty deterministic external reads and makes no provider calls.

```sh
dev stress --requests 20 --output "$obs/stress.json"
```

Repeat the [installation isolation check](install.md#isolation-check) for the candidate. Retain its non-secret inventory as `$attempt/dev-isolation.json`. Use the existing authorization matrix and the owner's scratch denial probes to verify that DEV cannot claim PROD work, write a PROD repository or write the PROD environment folder. The PROD authentication check is the identity-only route of the install runbook, without claiming work. Do not attempt a real write against a PROD project or environment. Record the demonstrated denials in W4.

## Allowed destinations

The egress observation covers the DEV namespace workloads during each rehearsal, including short-lived jobs, both runner generations and the node's registry pulls for the DEV release. Use the KORI operator's connection-level egress capture (firewall/flow audit and DNS or TLS hostname correlation) from before the first sample until after the final workload. Record every external destination as a lowercase `host:port` (an unresolved IP is an unexpected destination). Keep the raw flow evidence privately with the deployment; do not capture authentication headers or request bodies. DNS, pod/service traffic and the DEV ingress are internal infrastructure traffic and are not counted as external destinations. Unattributed traffic, an incomplete collection window, or unknown hostnames hold qualification.

| Allowed external destination | Use |
|---|---|
| `github.com:443`, `api.github.com:443` | DEV-owned Git remotes in the config, DEV GitHub App and environment repository operations. Repository ownership and PROD denial checks are required in addition to the hostname check. |
| `ghcr.io:443`, `pkg-containers.githubusercontent.com:443` | Read-only registry pulls of the pinned images. |
| `api.openai.com:443`, `chatgpt.com:443` | Configured Codex canary routes. |
| `api.anthropic.com:443` | Configured Claude canary routes. |
| `api.individual.githubcopilot.com:443`, `api.github.com:443` | Configured Copilot canary routes, if enabled. |
| `generativelanguage.googleapis.com:443` | Configured Gemini API canary routes, if enabled. |

Provider entries are allowed only when declared in `providerRoutes`. Any further host for a provider or registry redirect requires a documented update to this contract and the allowlist before qualifying that route. The check compares exact hosts and ports, without wildcard domains or substring matching. DEV should use HTTPS for fixture remotes. The owner's separate install authorization probe of PROD runs outside the DEV workload observation window.

At the end of the run, close admission, settle gates, retain two final fleet samples and capture inventory. Before capturing, record the completed egress observation and any out-of-pod credential reference names (runner homes, registry and DEV GitHub App) in `connections.json` using the observation envelope below. `capture-inventory` lists projects using the project registry, active coding/review and integration leases using their existing reads, and secret reference names from the secret metadata listing and the pod specs. Take the inventory at gate quiet point because the gate capacity read only exposes occupancy. Every fixture project has an explicit `belongsToProd` flag in the final inventory, as does each open lease and secret reference. Unclassified identities or unapproved names are treated as holds for isolation. The command never reads a Kubernetes Secret object's values.

```sh
dev sample --sample-id final-1
# One minute later:
dev sample --sample-id final-2
dev capture-readers --capture-id final
dev capture-inventory --connections "$obs/connections.json" --output "$obs/fixture-inventory.json"
```

## Observation and receipt format

The CLI keeps captured samples, reader cohorts, remote observations, archive read results and the seed inventory in the deploy journal. For actions that need the operator to drive a switch, gate, backup, provider or access probe, record the normalized observed facts in separate JSON files in `observations/`. The command validates conditions and derives outcomes from facts. It never uses an operator-entered workload verdict as a qualification result. Operator measurements are trusted observations, not signatures. Keep the underlying server, Git and provider receipts with them for review.

Each observation object begins with `environment: "dev"`, `releaseId`, `commit`, `digests`, `runId` (copy these from the journal's `candidate` and `runId`), and actual `startedAt`, `finishedAt` ISO-8601 UTC timestamps inside the rehearsal window. Add the following fields. IDs refer to captures in the journal. Never put free-form task text, secret values or raw production logs in these files. The generated `dropped-lease.json`, `blocked-downgrade.json`, `stress.json` and `fixture-inventory.json` already have the envelope.

| File | Additional fields |
|---|---|
| `workload-W1.json` | `expectedSamples: ["w1-1","w1-2"]`, `readerCapture: "routine"`, `remoteBeforeCapture`, `remoteAfterCapture`, `claim`, `renew`, `settle`, `review: {"outcome":"passed"}`, `gate: {"outcome":"passed"}`, `publication`, `baseline`, `measured`. |
| `workload-W2.json` | `expectedSamples: ["w2-1","w2-2"]`, `readerCapture: "overlap"`, `remoteBeforeCapture`, `remoteAfterCapture`, `switchedAt`, `review: {"before": lease, "after": lease}`, `gate: {"before": lease, "after": lease}`, `publication`, `baseline`, `measured`. |
| `workload-W3.json` | `expectedSamples: ["w3-1","w3-2"]`, `oldFormatBeforeCapture: "old-before"`, `oldFormatAfterRestartCapture: "old-restarted"`, `oldFormatAfterRestoreCapture: "old-restored"`, `sameSchemaRollback: {"fromSchema":7,"toSchema":7,"observedCommit": prior commit,"restoredCandidate": candidate commit}`, `schemaAdvanceRestore: {"fromSchema":6,"toSchema":7,"backupId": observed id,"verified": true,"restoredSchema":6}`. Schema numbers here illustrate the actual documented migration; use the observed values. |
| `workload-W4.json` | `canaries: [{"route":"codex","meterLabel":"agt-dev","calls":1,"costUsd": measured cost,"outcome":"passed"}]` (one entry per enabled route), `quota: {"hold": receipt id,"recovery": receipt id}`, `access: {"prodWork":"rejected","prodRepository":"rejected","prodDeploy":"rejected"}`, `baseline`, `measured`. |
| `lost-sample.json` | `expectedSamples: ["lost-1","lost-2","lost-3"]`. |
| `unknown-reader.json` | `beforeCapture: "known-before-unknown"`, `unknownCapture: "unknown-live"`, `remoteBeforeCapture: "unknown-before"`, `remoteAfterCapture: "unknown-after"`. |
| `connections.json` | `captureComplete: true`, `outboundConnections: ["github.com:443", ...]`, `additionalSecretReferences: [names]`. Include unknown or rejected destinations in the actual observed list. |

A lease object uses the observed `taskKey`, `leaseId`, `runnerId`, `fencingToken` integer, `acquiredAt`, `expiresAt`; renewal must extend expiry. For W1 settlement add `outcome: "Released"` or `"settled"`. For W2 use the review lease and gate's actual authority identity (the owning runner, lease/run id and fence) and include `observedAt` before and after the switch; the after object has `outcome: "settled"`. These values can be read from the real lease API, the attempt projections, and gate claim/settlement receipts. A publication object has `commit` (full pushed SHA), `receiptId` from the integration log, `result: "published"`, and `readers` (the complete list of reader instance ids covered by the compatibility receipt). Remote/head and reader identities are checked against the journal captures. Baseline and measured objects have `workload` (same fixture name/shape), `requests` (same count), `errors`, `fatalErrors`, `p95Milliseconds`, `queueSeconds`, `throttledSeconds`. The baseline includes `budgets` with a numeric permitted increase for each of the five metric fields. Fatal error count must never increase. Record the budgets before switching.

The final reset-and-run command checks all observed paths and writes the receipts in one atomic journal update. Expected injected holds and the refused downgrade fail are recorded separately and count as completed injection exercises only when their checks ran and returned the expected reason. The ordinary workload paths, offline preflight, switch, convergence, canary and retirement must pass and the isolation and access checks must pass. Missing, mismatched or malformed evidence holds the affected path. A nonzero command exit blocks promotion. The command leaves the finished journal immutable; after correcting a failed path, qualify a new run with a fresh run id.

```sh
"$rehearsal" reset-and-run --config "$config" --record "$candidate" \
  --journal "$journal" --observations "$obs" --downgrade-record "$older" \
  --preflight "$attempt/preflight.json" --isolation "$attempt/dev-isolation.json"
```

Each JSON object in `journal.json.receipts` has the following contract. `fixture-inventory.json` and `access-check.json` sit next to this journal. The journal stores `qualificationPassed` and `isolationPassed` as summary flags. A consumer must require the exact candidate identity and every ordinary receipt, the four checked injection outcomes and isolation. A `qualificationPassed` run is a completed rehearsal, not proof of the separate continuous 24-hour soak or release-manager approval.

| Field | Values |
|---|---|
| `kind` | `preflight`, `switch`, `convergence`, `workload-W1` through `workload-W4`, `canary`, `retirement`. |
| `environment` | `dev` for DEV, `prod` for a successful private PROD-shaped preflight. |
| `releaseId`, `commit`, `digests` | Released `vX.Y.Z` or `vX.Y.Z-dev.sha<FULL_SHA>`, full immutable candidate commit, map of image names to `sha256:...` from the candidate image manifest. |
| `startedAt`, `finishedAt` | UTC ISO-8601 timestamps for the path and receipt completion. |
| `result` | `pass`, `hold`, `fail`. |
| `reason` | Specific observed outcome or missing evidence; the lost sample names its id, unknown-reader names its identity, reclaimed lease names task and new lease, downgrade names both schemas. |
| `injection` | `none`, `lost-sample`, `unknown-reader`, `dropped-lease`, `blocked-downgrade`. |
| `queueSeconds`, `buildSeconds`, `availabilitySeconds`, `convergenceSeconds` | Nonnegative seconds when the boundaries were measured. Omit unobserved values; no guessed zero. The observation can supply these measured values. |
| `observationSha256` | SHA-256 of the normalized, release-bound facts used by a workload or injection. Its presence on the injected outcome distinguishes a checked expected hold from a missing injection. |

The receipt can also contain `readers`, `errorDeltas`, `oldFormatResults`, candidate pod identities, backup id, and injected lease or schema details. The offline preflight adds `apiImage`, `network: "none"`, and `startupSeconds`. Keep private observations with the deploy journal so a review can locate the corresponding server and operator receipts. No credential values are part of the receipt contract.

## Cleanup and verification

Resume DEV admission only when the restoration and identity checks are green. Remove the dedicated gate enrollment when no longer needed, after it ages out and has no leases. Archive fixture cards using Studio, retain journals, and reset the four repositories via their DEV-only normal workflows as described above. For permanent cleanup, archive the four fixture projects through the project registry UI and remove their App grants via GitHub. Keep the archived cards and deployment evidence. No direct mutation of a Studio task store is needed.

Local author verification (does not need KORI credentials):

```sh
python3 -I deploy/k8s/tests/test_dev_rehearsal.py
```

The test uses disposable synthetic observations and the real qualification CLI and schema refusal boundary. It checks all four injection outcomes and exercises refusal of missing, mismatched and unsafe evidence. It does not stand in for the KORI receipts. The test is also included in `deploy/k8s/tests/k8s-package.test.sh`.

AGT-5035's [continuous delivery controller](continuous-delivery.md) publishes
the same DEV receipt envelope in its deploy journal. It records the
environment Git commit in switch and convergence receipts, distinguishes
the applied environment revision from the applied product revision, and
records queue, build, availability and convergence seconds at their measured
boundaries. It collects non-billable smoke evidence in a held canary receipt
until the capped provider rehearsal is completed. The `qualify` operation
imports the exact-release workload, canary and retirement receipts and
retains the original qualification journal, including preflight and
injection evidence.

The [PROD promotion gate](../agt-prod/promotion-and-rollback.md) reads the
retained exact release qualification journal and the continuous
`promotionSamples` of the current deployment. The controller stores these
samples only when the promotion telemetry collector is configured. The
24-hour clock starts after the candidate canary and convergence; a deployment
change or telemetry gap restarts qualification.
