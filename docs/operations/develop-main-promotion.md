# Develop to main promotion

`develop` is the work line. `main` is the release line. The standard promotion
train fixes the fetched `develop` tip as its exact candidate, checks the
pre-delivery verdict for that commit and command digest, publishes an annotated release marker with
`main`, and hands the new `main` SHA to the external Stable deploy watcher.
With `--release-dir` it also packages that SHA for deployment from the same
gated worktree, so a deploy does not run the full gate a second time (see
[One-gate deploy package](#one-gate-deploy-package)).

Use [the promotion command](../../scripts/release/promote-develop-to-main.sh)
for this repository. It is an operator command, not a worker pipeline step.
Managed task agents must leave commit, merge, tag, and push ownership to the
platform and operator boundary described in the
[commit and push doctrine](./git/commit-push-doctrine.md).

## Safety contract

The command fails closed when any of these facts is false:

- the operator checkout is clean and its `HEAD` equals fetched
  `origin/develop`;
- an optional required convergence commit is reachable from `develop`;
- the annotated `release/*` marker does not already exist;
- the candidate is a descendant of `main` before the gate and remains a
  descendant of the freshly fetched `main` immediately before the push;
- the candidate has a green post-merge check and either a matching green
  pre-delivery verdict or every suite command in
  [promotion-full-gate.sh](../../scripts/release/promotion-full-gate.sh) passes
  against that commit; build and packaging commands still run when the suite verdict is reused;
- the gate emits its completion marker and leaves the candidate checkout clean;
- the server accepts one atomic push containing both `main` and the annotated
  release marker; and
- remote verification resolves both refs to the tested candidate SHA.

An advance of `develop` during the gate is informational: the train logs the
new tip and still promotes the gated candidate. The newer commit waits for the
next train. A concurrent `main` update is safe only when the current `main`
remains an ancestor of the candidate. The command never force-pushes, and the
atomic non-force push closes the race after the final fetch. A red or incomplete
gate has no override. A blocked run removes the temporary worktree while the
durable evidence directory remains. A failed attempt can leave local annotated
tags. Verify their remote state before retrying with the same tag names.

The promotion full gate runs `tools-contract` before the build and writes
`tools-contract.json` in the gate evidence directory. Every declared studio-op
file must report a complete passing run. This applies when the full suite's
T4 verdict is reused. By default the gate runs the check on the candidate.

For a trusted Linux runner and gate that can share a directory, set
`STUDIO_OP_RECEIPT_DIR` on both invocations. The tools check reuses a complete
receipt only when the candidate SHA, Node command, toolchain, environment and
input digest match. A cache miss or incomplete receipt triggers a fresh run.
CI runs the check on the tagged candidate and uploads its receipt.

## Release Git authority

The train reads from `PROMOTION_GIT_URL` using anonymous HTTPS. It defaults to
`https://github.com/agent-orc/agent-studio.git`. Use the same explicit repository
for the initial fetch, final branch refresh, tag collision check and remote
verification. `--remote` selects the local tracking ref namespace. The checkout
can retain its existing Git remote configuration during the cutover.

For execution, set `PROMOTION_APP_TOKEN_COMMAND` to an absolute executable path
on the central release controller. The Git helper calls it with the explicit
HTTPS repository URL and `contents` or `workflows`. It returns one short-lived
installation token on stdout. The helper supplies authentication to the single
Git transport process and revokes the token when the process exits. Preview
and failed gates do not mint a write token. Release reads use a fresh Git
directory and ignore checkout remote URLs, Git credential helpers and SSH
configuration.

The repository provides the [central issuer](../../scripts/release/PromotionAppToken/Program.cs).
Publish it from the trusted release tools checkout:

```sh
promotion_issuer_dir=$(mktemp -d)
dotnet publish scripts/release/PromotionAppToken/PromotionAppToken.csproj -c Release -o "$promotion_issuer_dir"
```

The issuer needs the .NET 10 runtime. The service launcher binds
`PROMOTION_APP_REPOSITORY` to the product repository,
sets the numeric `PROMOTION_APP_ID` and `PROMOTION_APP_INSTALLATION_ID`, and
supplies `PROMOTION_APP_KEY_FILE` from the central service's protected secret
mount. Use a central release service identity to run the issuer. Restrict its
key and invocation to the trusted release controller, outside the general
runner accounts. The issuer verifies the repository's installation and limits
the token to that repository with Metadata read and Contents write by default.
For a promotion, the Git helper checks that the gated candidate is already on
protected `develop` and fast-forwards the current `main` tip. If that commit
range touches `.github/workflows`, the helper requests Workflows write for the
atomic push. The push requires the same `main` tip used to inspect the range.
Workflow deliveries receive their human review through the
[protected integration path](setup/github-app.md#protected-repository-publication-sm-10)
before they reach `develop`.

Set `PROMOTION_TAG_SIGNING_KEY` to an absolute path to the platform's SSH
signing key and `PROMOTION_TAG_ALLOWED_SIGNERS_FILE` to an absolute path to
the trusted signer list in OpenSSH allowed-signers format. The promotion train
signs the release marker and version tag after the gate. The push helper verifies
the named tag objects and their signatures before requesting a token. The
Release workflow verifies the pushed version tag with the repository variable
`PROMOTION_TAG_ALLOWED_SIGNERS`, which contains the same public allowlist.

Apply and rehearse the [protected repository rules](setup/github-app.md#protected-repository-publication-sm-10)
before replacing the deploy key.

## Operator checklist

1. Ensure no other operator is promoting `main`. Normal Agent Studio pickup and
   integration may continue; this train promotes only its gated start candidate.
2. Update the operator checkout to the current `origin/develop`. Confirm
   `git status --short --branch` is clean.
3. Preview the graph and manifest:

   ```sh
   ./scripts/release/promote-develop-to-main.sh \
     --dry-run \
     --required-ancestor 0f5372fce
   ```

4. Review `manifest-summary.tsv`, `manifest-commits.tsv`,
   `main-only-patch-review.txt`, `candidate-whitespace-review.txt`, and the
   candidate commit in the reported evidence directory.
   Historical committed whitespace is review evidence rather than a release
   veto; the mandatory build and test gate remains blocking. This file-level
   manifest is the manual bridge until the in-product REL-1 surface adds live
   task acceptance groups. It does not claim that integration equals
   acceptance.
5. Run the promotion with a deliberate release marker:

   ```sh
   ./scripts/release/promote-develop-to-main.sh \
     --execute \
     --required-ancestor 0f5372fce \
     --tag "release/$(date -u +%Y%m%d-%H%M%SZ)"
   ```

   The command supplies a tagger identity for the annotated marker and does not
   depend on the host's Git identity. Override the defaults when an operator or
   automation-specific identity is required:

   ```sh
   PROMOTION_TAGGER_NAME="Release Automation" \
   PROMOTION_TAGGER_EMAIL="release-automation@example.invalid" \
     ./scripts/release/promote-develop-to-main.sh \
       --execute \
       --tag "release/$(date -u +%Y%m%d-%H%M%SZ)"
   ```

   `PROMOTION_TAGGER_NAME` defaults to `Agent Studio Promotion`, and
   `PROMOTION_TAGGER_EMAIL` defaults to
   `promotion@agent-studio.invalid`.

   Add `--version-tag vX.Y.Z` for a version release. The tag must match the pinned
   candidate's `VERSION` and is created in the same atomic push as `main` and the
   promotion marker.

   Add `--release-dir <directory>` when this train also feeds a deploy. The
   package then lands in `<directory>/<candidate sha>/`; see
   [One-gate deploy package](#one-gate-deploy-package).

6. Verify `promotion-record.json` says `status=promoted`, `gate=passed` or `gate=reused`, and
   `atomicPush=true`. Verify the remote `main` and each peeled tag resolve to
   the recorded `candidateSha`. Review the tag object IDs in `remote-refs.tsv`.
   With `--release-dir`, also verify `releasePackage.status=written`.
7. Pass `--project <name>` on the `--execute` run (an Agent Studio project
   name, e.g. `Agent Studio`) so the atomic push step also requests branch
   reclaim - see "Branch reclaim after promotion" below. Omitting it only
   skips that request; the branches are still picked up by the next periodic
   sweep.
8. Monitor the deploy handoff. The deploy cron described below detects the new
   `main`, waits for Stable to become safe to restart, runs `update-stable.sh`,
   and verifies the deployed checkout. Tabs that were already open show
   **Agent Studio was updated – reload to continue** when they next receive an
   API response or reconnect to SignalR. Use Reload in that notice to load the
   new frontend; unsent composer drafts persist per tab.

### Recording verified operator candidates

After any operator candidate push that advances `develop`, open Project
Settings and use **Sync checkout** when the observed checkout is behind. The
action fetches origin and fast-forwards only a clean checkout. If the checkout
is dirty or locked, resolve that condition first. This also applies when a
candidate is pushed outside the promotion train.

After the verification host passes the full suite and the candidate is
published to `develop`, record its evidence for every covered card. Use an
Operator API token with the all-projects (`*`) grant; a coding agent or Runner
credential cannot post this evidence. The summary file is JSON with the
published candidate SHA, card keys, verification host, suite commands and
totals, UTC start and end times, and the verification log path:

```json
{
  "candidateSha": "0123456789abcdef0123456789abcdef01234567",
  "cards": ["AGT-3166", "AGT-3171"],
  "verificationHost": "gate-host-01",
  "suites": [
    {"command": "dotnet test agent-taskboard.sln", "passed": 1200, "failed": 0, "skipped": 4},
    {"command": "npm --prefix frontend run test:ci", "passed": 230, "failed": 0, "skipped": 0}
  ],
  "startedAtUtc": "2026-10-20T09:00:00Z",
  "endedAtUtc": "2026-10-20T09:40:00Z",
  "logFile": "verification.log"
}
```

```sh
STUDIO_OPERATOR_TOKEN=<operator-token> python3 scripts/record-operator-candidate.py \
  verification-summary.json --url https://studio.example --project AGT
```

The script computes the log SHA-256 and posts the summary. The route checks
that origin can be fetched and the candidate is an ancestor of the refreshed
published integration branch. It checks that each
card's reviewed delivery is an ancestor or patch-equivalent. It returns a
reason for each refused card. Successful card records and their timeline
audit events are append-only; reposting identical evidence is a no-op, even
when a different authorized operator posts it. The original record and actor
remain unchanged. A changed summary for the same candidate and delivery is
refused, including when two posts race. Patch-equivalent records bind the reviewed result and
attempt. The board and reconciliation check later commit attribution against
the recorded candidate tree, so a late attribution does not change the
immutable receipt. A missing timeline audit event is repaired on the exact
record-bearing card when Studio restarts, including archived cards. The repair
checks the full timeline even when the event has fallen beyond the regular
16 MB read tail. Lane moves and audit repair share the project lane mutex.

### Detached launch

A train that must outlive the operator's terminal or SSH session is started
with exactly this pattern:

```sh
setsid env --default-signal=HUP,INT,QUIT,TERM,PIPE \
  ./scripts/release/promote-develop-to-main.sh \
    --execute \
    --tag "release/$(date -u +%Y%m%d-%H%M%SZ)" \
  > "promotion-$(date -u +%Y%m%d-%H%M%SZ).log" 2>&1 < /dev/null &
```

`setsid` gives the train its own session without a controlling terminal, so a
closing terminal never sends it `SIGHUP` and no `nohup` is needed. `env
--default-signal` (coreutils 8.32 or newer) starts the train with the default
disposition for every stop signal, whatever the launching shell handed down.
Stop a detached train with `kill -TERM <pid>` (or `-INT`, `-HUP`); the gate
capacity window then stops the gate and restores the runner quotas.

Do not launch with `nohup` and do not rely on a bare `&` from a script. Both
hand the whole process tree an ignored signal, and bash cannot trap a signal
that was ignored when it started: `nohup` sets `SIGHUP` to ignored, and a
non-interactive shell starts every `&` command with `SIGINT` and `SIGQUIT`
ignored. The train's `HUP` or `INT` path then silently does nothing. On
4 October this blocked two trains in the release shell contract tests
(`SIGHUP exit code: expected '129', got '0'` under `nohup`, then the same for
`SIGINT` under `setsid ... &`). Since AGT-3014 the gate-window tests reset the
dispositions for the helper they test, so they pass under any launcher, and the
helper logs `SIG<name> was ignored when this process tree started` and records
`signals-ignored-at-entry` in `gate-window.env` instead of failing the gate.
That signal is still not available to stop the train, which is why the pattern
above stays the contract.

The 1 August pre-promotion convergence at `0d8d6794a` merged the remaining
`main` fixes into `develop`. Any later `main`-only change must likewise be
converged into `develop` before promotion. The exact-SHA train does not create a
merge commit and cannot override a divergent branch graph.

## Mandatory full gate

The gate uses the same honest-CI principle as tag-bound releases, but it does
not publish versioned binaries. It runs, in order:

1. Locked dependency identity guard: verifies that `backend/packages.lock.json`
   exists, `OrchestratorApi.csproj` requires its NuGet lock file, and a locked
   restore does not rewrite it;
2. .NET solution restore: restores `agent-taskboard.sln` with `--locked-mode`;
3. Frontend dependency install: installs dependencies with the npm 11.21.1
   version declared by `frontend/package.json` via Corepack;
4. Production dependency audit: checks production dependencies for high and
   critical vulnerabilities;
5. Release shell contract tests: runs the release scripts test suite, including
   promotion and deploy-watcher tests;
6. .NET Release build: builds the solution in Release configuration without
   restoring again;
7. .NET full non-machine-bound suite: runs every solution test project in
   bounded parallel shards, including the
   legacy-plane completion contract test
   (`backend.Tests/Runner/LegacyRunnerCompletionContractTests.cs`);
8. Deployment regression scenario (smoke): runs the
   [deployment regression scenario](testing/deployment-scenario.md) at
   `smoke` level, which runs the coding attempt on the v1 plane and on the
   legacy runner plane the production fleet uses;
9. Frontend lint: runs the CI lint command;
10. Frontend type-check: checks frontend types;
11. Frontend unit tests: runs the CI unit test command; and
12. Frontend production build: builds the production frontend.

For a project with `delivery.fullSuite: required`, a production declaration
defaults the setting to `required`; without production it defaults to
`optional`. Explicit values are `required`, `optional`, and `off`. The release
endpoint requires a green candidate before it accepts a release unless the
setting is `off`. A green post-merge run on the candidate always counts. A
project that is not in post-merge mode never gets a post-merge run, so there
a green pre-main gate receipt or a batch gate publication on that exact SHA
counts instead. `optional` also admits a candidate of
a project that has no post-merge history at all. A red suite verdict always
blocks; `required` also blocks a missing verdict. A refused release answers
with an `error` and a `nextStep`, and the project Deploy area shows the last
refusal until a release is created. The Task Server stores the verdict by project,
candidate SHA, and a digest of the committed `project.yml` and gate script.
On an exact green match the train records `gate=reused`, skips the .NET and
frontend test suites, and still restores, builds, lints, audits, and packages
the candidate. A command digest change runs the suites again.

The script is the source of truth; a step added to or removed from it must be
mirrored in this list in the same change.

A gate that exercises only the v1 plane is not evidence for the fleet: Stable
0.9.3 passed it and then had every production completion rejected on the
legacy plane (AGT-2985).

Machine-bound suites remain separately scheduled evidence and are never hidden
inside the normal green result. The promotion gate excludes them explicitly,
matching the repository test contract and release workflow.

## Gate capacity window

The train runs on a runner host next to the coding and review units. On
27 September 2026 (release 0.9.3, trains `release/20260927-103354Z` and
`release/20260927-112445Z` on agent-runner-01) a busy fleet drove the load
average to 40 to 114 on 12 cores: `OrchestratorApi.Tests` took 42 instead of 9
minutes and the deadline-bounded deployment regression scenario failed twice
without a defect. Its step budgets are part of the deployment contract and are
not raised to hide an oversubscribed host. Instead the train reserves capacity
for its gate (AGT-2982).

[release-gate-window.sh](../../scripts/release/release-gate-window.sh) wraps the
full gate and, on every `--execute` run:

1. records the current `CPUQuota` of `agent-runner.service` and
   `agent-runner-review.service` (`systemctl show -p CPUQuotaPerSecUSec`);
2. sets a runtime train-window quota with
   `sudo -n /usr/bin/systemctl set-property --runtime <unit> CPUQuota=<N>%`.
   By default the window leaves `RELEASE_GATE_RESERVED_CORES=5` cores to the
   gate and splits the rest two sevenths to coding and five sevenths to
   review, each at least one core. On 12 cores that is `200%` coding and `500%`
   review, the same window the operator applied by hand on 27 September.
   `RELEASE_GATE_CODING_QUOTA` and `RELEASE_GATE_REVIEW_QUOTA` override the
   values. The window never raises a unit above its recorded quota;
3. refuses to start hot: when the 1-minute load is above
   `RELEASE_GATE_MAX_LOAD_FACTOR` (default `2`) times the core count, it polls
   every `RELEASE_GATE_POLL_SECONDS` (default `15`) for at most
   `RELEASE_GATE_SETTLE_SECONDS` (default `300`) while the throttle takes
   effect, then starts the gate regardless and logs that it started hot;
4. runs the gate in its own process group and measures the load at its start
   and end and its duration; and
5. restores the recorded quotas from a trap on every exit path: a green or red
   gate, a helper error, and `INT`, `TERM`, or `HUP`. On a signal the helper
   first stops the whole gate process group, not only its immediate child: it
   sends `SIGTERM` to the group, sends `SIGKILL` to whatever is still alive
   after `RELEASE_GATE_STOP_GRACE_SECONDS` (default `30`), and restores the
   quotas only once no process of the group remains, so no orphaned test or
   build process keeps running at full runner load. An unlimited unit is
   restored with the empty `CPUQuota=` reset. A stop signal that was already
   ignored when the train started (see "Detached launch") cannot be trapped;
   the helper logs it, records `signals-ignored-at-entry`, and keeps the other
   signal paths.

`RELEASE_GATE_WINDOW` selects the policy: `auto` (default) applies the window
when the units are loaded and, when a quota cannot be set (for example the
sudoers rule is missing), rolls back what it applied, logs a warning, and runs
the gate unthrottled. `required` refuses to run the gate instead; the train
then records `status=blocked-gate-window`, `gate=not-run`, and leaves `main`
unchanged. `off` never touches the units but still records the load evidence.
A host without the runner units records `mode=skipped`.

While the window is active the review daemon sees the lower role `cpu.max`, so
its claim clamp (`floor(role quota cores / 2)`) admits fewer review workers
instead of starving admitted ones. Running workers keep going at reduced
speed. The restore writes the recorded value back as a runtime property: the
effective quota is the pre-train value, and the runtime drop-in below
`/run/systemd/system.control/` disappears at the next reboot. If onboarding
changes a persistent role quota before then, remove
`/run/systemd/system.control/<unit>.d/50-CPUQuota.conf` and run
`systemctl daemon-reload` as root, or reboot, so the runtime value does not
shadow the new persistent one.

### Sudoers rule

The host sudoers policy
[deploy/agent-host/sudoers.d/agent-runner](../../deploy/agent-host/sudoers.d/agent-runner)
grants the service account exactly this call shape, installed by
`sudo ./scripts/harden-agent-runner-host.sh --apply`:

```sudoers
Cmnd_Alias AGENT_RELEASE_GATE_WINDOW = \
    /usr/bin/systemctl ^set-property --runtime agent-runner[.]service CPUQuota\=([1-9][0-9]{0\,5}%)?$, \
    /usr/bin/systemctl ^set-property --runtime agent-runner-review[.]service CPUQuota\=([1-9][0-9]{0\,5}%)?$
```

The argument regular expression needs sudo 1.9.10 or newer (Ubuntu 24.04 ships
1.9.15). It admits only a runtime `CPUQuota` of a whole percentage, or the empty
reset, on the two runner units: no persistent change, no other property, and no
other unit. A regular expression is required because the restore writes back
whatever quota onboarding derived for the host, which an enumerated list cannot
cover. Verify the rule from the operator account with `sudo -n -l`. Agent CLIs
run with `NoNewPrivileges=true` and cannot use it.

### Why a quota window and not a priority slice

The card allowed a dedicated systemd slice with a `CPUWeight` well above the
runner units instead. The quota window was chosen because:

- `CPUWeight` only arbitrates between sibling cgroups. The operator runs the
  train from a login session in `user.slice`, while the runner units live in
  `system.slice`. A high-weight slice below `user.slice` competes only with
  other user sessions; to outrank the runner units the gate would have to run
  as a system unit, which means granting `systemd-run` through sudo. That is an
  arbitrary root command, far wider than two runtime `CPUQuota` assignments.
- A weight shares CPU under contention but does not shed load. A quota also
  lowers the review daemon's admission clamp, so fewer review workers start
  instead of many starving ones tripping their no-CPU-progress and silence
  watchdogs.
- The quota window is exactly the manual mitigation that worked on
  27 September, now automated with a restore on every exit path.

### Evidence

`gate-window.env` in the evidence directory is the helper's raw record.
`promotion-record.json` carries the attributed fields: `hostLoadAtGateStart`,
`hostLoadAtGateEnd`, and `gateDurationSeconds` (numbers, `null` when the gate
did not run), `appliedQuotas` (per unit, the recorded and applied `CPUQuota`),
and `gateWindow` (`mode`, `cpuCount`, `reservedCores`, `loadThreshold`,
`loadBeforeWait`, `loadWaitSeconds`, `quotasRestored`, `gateExit`). A slow or
red gate with a high `hostLoadAtGateStart` or `loadWaitSeconds` at the bound
points to host load rather than a defect. `quotasRestored=failed` is also
logged as a warning in `promotion.log`; restore the recorded values from
`appliedQuotas` by hand in that case.

## Release marker and evidence

The signed `release/<UTC timestamp>` tag records promotion. An explicitly
requested `--version-tag vX.Y.Z` also triggers the existing [Release workflow](../../.github/workflows/release.yml).
The workflow verifies the platform tag signature and `VERSION`. It publishes
with its per-job GitHub credential after the security posture report and the
installation smokes complete. A stable claim requires the separate stable-freeze
evidence described in
[release semantics](../concepts/release-semantics.md) and
[the Stable release contract](./stable-release-contract.md).

By default the command writes evidence beneath Git's local
`promotion-results` path. Set `PROMOTION_EVIDENCE_DIR` or pass
`--evidence-dir` to use an operator-owned durable location. The record includes
the start `develop`, previous `main`, exact candidate, required ancestor,
gate-script blob, gate result, promotion marker, optional `versionTag` (empty
when omitted), atomic-push result, and the gate capacity
window evidence described above. Logs include the full
gate output, tag creation output, and remote push response. A tag or push
failure after a passed gate writes `status=blocked-tag` or
`status=blocked-push`, retains `gate=passed`, and records the command error so
the evidence directory remains complete.

## One-gate deploy package

Until AGT-3099 every deploy ran the full gate twice for the same SHA: once in
the promotion train and again in the operator's `run-final-verified-release.sh`
on a clean checkout, which only then published and packed the release. On
12 and 13 October 2026 the promotion gate took 91 minutes and the second gate
97 minutes, `OrchestratorApi.Tests` alone 72 minutes in each. The second run
proved nothing new: same SHA, same gate script, same toolchain.

`--release-dir <directory>` makes the train write that package itself, from the
gate worktree, after the verified atomic push and before the worktree is
removed:

1. `dotnet publish backend/OrchestratorApi.csproj --configuration Release
   --no-build --no-restore` into `backend/`, reusing the gate's Release build
   (output in `release-publish.log` in the evidence directory);
2. the gate's production frontend build `frontend/dist/frontend/browser` into
   `frontend/`, plus `frontend/dist/frontend/3rdpartylicenses.txt` when
   present;
3. `RELEASE-SHA` (the candidate SHA) and `FULL-GATE`
   (`PROMOTION_FULL_GATE=passed:<sha>`) in both `backend/` and `frontend/`;
4. the gate log as `full-gate.log`; and
5. `release.tar.gz` with only `backend/` and `frontend/`, and `release.sha256`
   with its digest.

This is the layout `fetch-remote-artifacts.sh` validates, so the deploy flow
becomes:

1. On the gate host (the host `fetch-remote-artifacts.sh` reaches as
   `RemoteGate__SshHost`), run the train with `--release-dir` pointing at the
   directory configured there as `REMOTE_RELEASE_ROOT`:

   ```sh
   ./scripts/release/promote-develop-to-main.sh \
     --execute \
     --tag "release/$(date -u +%Y%m%d-%H%M%SZ)" \
     --release-dir /srv/agent-studio-releases
   ```

2. Read `releasePackage` in `promotion-record.json`
   (`{"status":"written","directory":...,"archive":...,"sha256":...}`).
3. On the devspace, run `fetch-remote-artifacts.sh <candidate sha>`. Do not
   run `run-final-verified-release.sh` for a SHA that already has a package;
   it refuses an existing `release.tar.gz` anyway.

The package is written only when the gate passed and the push was verified. A
red, incomplete, or dirty gate, a tag or push failure, and a failed remote
verification leave no package and record `"releasePackage":null`. The package
is built in a hidden `.<sha>.partial.*` staging directory beside the target and
renamed into place only when complete, so a packaging failure or a stop signal
never leaves a partial package. The target directory is checked before the
gate: an unwritable `--release-dir` or an existing `<directory>/<sha>/` records
`status=blocked-release-dir` and leaves `main` unchanged, because a package is
immutable once written.

Packaging cannot endanger the push because it runs after it. When packaging
fails after a verified push, `main` and the tag stay promoted, the record keeps
`status=promoted` with
`"releasePackage":{"status":"failed","directory":...,"error":...}`, the log
warns, and the command exits with code `8`. Without `--release-dir` the train
behaves as before and records `"releasePackage":null`. In `--dry-run` the
option is only logged.

For automatic stage deployment, configure the backend's
`Deploy:ReleaseEvidenceRoot` to the same absolute directory as `--release-dir`.
Keep that directory writable only by the promotion train and readable by the
backend. The release credential cannot submit a digest on its own: the backend
checks the package hash, passed gate log, promoted record, and exact artifact
manifest under `<release-dir>/<candidate sha>/` before it queues stage. The
train writes the record and manifest only after the package is complete. For a
container target, pass `--deploy-image-ref <registry tag>` and
`--deploy-dockerfile <relative path>`; the train builds and pushes that image
from the gated checkout and records the returned registry digest. A prebuilt
image with a matching revision label does not qualify.

### Release evidence and registry handoff

The backend reads five files from
`<Deploy:ReleaseEvidenceRoot>/<candidate sha>/` when the build job calls
`POST /api/deploy/gate-releases`. They must describe the same candidate:

| File | Required evidence |
|---|---|
| `release.tar.gz` and `release.sha256` | The archive hashes to the 64-character lowercase SHA-256 in the digest file. |
| `full-gate.log` | Contains the exact line `PROMOTION_FULL_GATE=passed`. |
| `promotion-record.json` | `status=promoted`, `gate=passed` or `gate=reused`, `candidateSha=<candidate sha>`, `atomicPush=true`, and `releasePackage.status=written` with `releasePackage.sha256` equal to `release.sha256`. Its `gateRunId` is the release tag recorded as provenance. |
| `deploy-artifact.json` | `project`, `commit`, `artifact`, and `sourceSha256` match the request and package digest. For a static package, `artifact` is `release-package@sha256:<package digest>`; for a container it is the pushed image reference with its registry digest. |

The train writes `deploy-artifact.json` and copies the final promotion record
after packaging. It then sends JSON `{ "project": "...", "artifact": "...",
"commit": "<candidate sha>" }` with its `runner.release` service credential.
The backend also requires that commit on the project's integration branch.
Only this credential can push into the release registry. The backend takes
`builderIdentity` from the authenticated runner ID, not from the JSON body.
A successful request returns `202` with the release and queues Staging;
invalid or unverified evidence returns `400`. A release superseded by a newer
commit returns `409`
with `"reason":"superseded"`; the train logs that one response and treats
other refusals as failures. The operator release route can select only a
previously registered digest for the exact commit, so it cannot supply missing
build evidence. See the [registry and leased transfer contract](../concepts/deployment-first-class.md#release-artifact-registry-ip-d3-a).

## Generated changelog section

AGT-4788 (Owner decision E18): after a `202` from the stage queue, the train
reads the created release's `id` from `deploy-queue-response.json`. It then
runs `scripts/release/changelog-section.sh --project <name> --version <id>
--out <evidence>/changelog-section.md` against `ATP_API`, with
`AGENT_STUDIO_API_TOKEN` when set. The script waits up to 120 seconds while
the Studio compares the release commits. A failure is logged in
`changelog-section.log` and never fails the promotion, which is already pushed.
To record the section, commit it to develop:

```sh
scripts/release/changelog-section.sh --section-file <evidence>/changelog-section.md --changelog CHANGELOG.md
```

The section is inserted above the newest released section; rerunning replaces
it instead of adding a second copy. The section format is in
[deployment-first-class.md](../concepts/deployment-first-class.md#release-pages-and-the-generated-changelog-agt-4788).

## Branch reclaim after promotion

AGT-2793: `develop`/`main` promotion is the last point at which a task's
`task/*`, `runner/*`, `delivery/*`, and `agent-studio/results/*` refs become
eligible for deletion (see "Branch cleanup" in
[task-integration-and-merge-workflow.md](../concepts/task-integration-and-merge-workflow.md)).
Promotion itself runs as a runner-host shell script, outside the backend
process, so it has no in-process transition to hook the reclaim trigger off
of. Instead, once the atomic `main` + tag push is verified (`write_record
promoted ...`), the script best-effort calls
`POST /api/git/branch-reclaim/promotion?project=<name>` against the backend
(`ATP_API`, default `http://127.0.0.1:5031`) when `--project` was given. That
endpoint resolves the project's configured repository and runs
`BranchReclaimTriggerService.ReclaimAfterPromotionToMain`, which sweeps all
six ref namespaces for every project (not just the one that promoted) and
records evidence the same way the integration and archive triggers do. A
failed or skipped call is logged in `branch-reclaim.log` inside the evidence
directory and never fails or reverts the promotion; the next periodic
`GitBranchRetentionHostedService` sweep (`GitRetention:IntervalHours`, default
24h) covers anything missed.

## Deploy cron handoff

The one-shot Stable watcher now supports `ATP_RESTART_TRIGGER=main-advance`.
This is the handoff for the repository-backed operator Stable checkout. It does
not replace the immutable `vX.Y.Z` plus build-manifest deployment contract for
packaged installations. Run it from a host scheduler with an external lock so
long updates cannot overlap:

```cron
* * * * * flock -n /var/lock/agent-studio-main-deploy.lock env ATP_RESTART_TRIGGER=main-advance ATP_WORKSPACE=/srv/agent-taskboard-workspace ATP_STABLE_CHECKOUT=/srv/agent-taskboard-stable ATP_UPDATE_SCRIPT=/srv/agent-taskboard-dev/scripts/update-stable.sh /srv/agent-taskboard-dev/scripts/supervisor/restart-stable-after-batch.sh >>/var/log/agent-studio-main-deploy.log 2>&1
```

Set `ATP_STABLE_READ_URL` for both the watcher and updater when using a
non-default source. The default is the product's public GitHub HTTPS URL,
with no GitHub credential. A `file:///` URL can identify a trusted local
read mirror in installations that already provide one. The watcher, updater
and checkout-based Update Service share the release Git helper. Set
`ATP_RELEASE_GIT_SCRIPT` to its absolute path for a copied updater or for
Update Service bootstrap before Stable has this helper in its checkout.

The tick is a no-op while Stable already matches remote `main`. When `main`
moves, it still requires runner-idle state and the existing bounded merge-gate
drain before invoking the updater with the observed full SHA. If the updater's
fetch sees a different SHA, it defers before stopping Stable. A later cron tick
retries when Stable is still behind or a remote check failed. The watcher logs
these conditions and never changes task state.

## Failure and recovery

- Gate failure on a loaded host: compare `hostLoadAtGateStart`,
  `hostLoadAtGateEnd`, and `gateDurationSeconds` with a quiet run before
  debugging the failing test. Confirm `gateWindow.mode=applied`; `unavailable`
  means the sudoers rule is missing and the gate ran unthrottled.
- `[release-gate-window] SIG<name> was ignored when this process tree started`
  in the train log: the train was launched with `nohup` or a bare `&`. The gate
  still runs, but that signal cannot stop it. Use the "Detached launch" pattern
  for the next train.
- Candidate-ancestry or gate failure: inspect the evidence, converge the branch
  if needed, fetch the new tips, and start a new run. A `develop` advance alone
  does not invalidate a gated candidate.
- An unsuccessful push gets one retry with a fresh App token when the read
  source confirms that the prior main and absent tags still match. If the
  second attempt also fails with that same remote state, the record reports
  `blocked-push` and includes the push errors. Check App coverage and branch
  rules, then clear any confirmed unpushed local tags or select a new marker.
- If the push lost its acknowledgement, the train accepts the result only when
  remote main, the exact annotated tag objects and their peeled commits match
  the candidate. Otherwise `push-outcome-unknown` with `atomicPush=null` or
  `pushed-verification-failed` with `atomicPush=true` requires inspection of
  `remote-refs.tsv` before another attempt. The train holds deployment handoffs
  until verification succeeds. `blocked-remote-read` identifies an unavailable
  tag collision check or final pre-push branch refresh.
- Annotated tag failure: remote `main` and the release marker remain unchanged.
  The record reports `status=blocked-tag`, `gate=passed`, and the tag error.
  Correct the configured tagger identity or local repository problem, then
  rerun from fresh refs without repeating diagnosis from an incomplete evidence
  directory.
- Release package failure (exit code `8`, `releasePackage.status=failed`):
  `main` and the release marker are promoted and stay that way. Read the
  `error` and `release-publish.log`, then build the package for that SHA
  separately, for example with `run-final-verified-release.sh`, which runs the
  gate again. Do not rerun the promotion; `main` already contains the SHA.
- Deploy failure: the promotion remains a valid release fact. Diagnose the
  external updater and use its rollback procedure; do not rewrite `main` or
  move the release marker.
- Runner host deploy: `agent-runner-deploy` waits up to ten minutes after the
  restart for one accepted completion from the new Coding service invocation
  and otherwise prints the rollback command to the previous runner release.
  Follow the
  [post-restart completion check](setup/linux-runner-host.md#post-restart-completion-check)
  before you declare a runner release deployed.
- Released regression: revert the offending change through normal `develop`
  work and run a new promotion. Reserve an immutable Stable rollback for the
  deployment incident response path.
