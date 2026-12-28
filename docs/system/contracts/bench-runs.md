# Benchmark runs

A benchmark run compares a team variant against a fixed benchmark kit in a
fresh project. The run is installation event data. Studio stores one atomic
JSON record per run in `<TaskRepository>/.metadata/bench/<id-without-hyphens>/run.json`.
Records from the earlier flat `<id-without-hyphens>.json` layout remain
readable. A subsequent write uses the run directory.
Project and team definitions use the normal registry and team publication
contracts. A run does not seed a hello-world card or a project definition
proposal. The team plans its initial cards through [card.plan](team-definition.md#project-card-planning-cardplan)
when its template grants that right to the planning member. Earlier templates
receive a harness planning card containing the kit brief and content specification.

## API

All four routes require workspace operation permission and the Owner or
Operator role. The existing session Origin and CSRF checks apply to mutations.
An Owner starting a run uses a fresh step-up for that start (action `bench-run.start`). A human Operator
may start a run when the installation has configured an active Owner sponsor
(`Bench:OperatorSponsorId`). An operator agent or API token needs the Owner's
approval of the exact request, using the existing team member change approval
operation. The Owner sponsors grants for the new project's team.

| Method and route | Response |
| --- | --- |
| `POST /api/bench/runs` | 201 with the run record and a Location header identifying its detail route. A checksum mismatch creates a failed run record. |
| `GET /api/bench/runs` | 200 with an array of runs, newest first. |
| `GET /api/bench/runs/{id}` | 200 with the run, or 404 `bench-run-not-found`. |
| `GET /api/bench/runs/{id}/screenshots/{phase}/{file}` | 200 `image/png` with a gate screenshot whose `{phase}/{file}` equals a `screenshots[].path` of the run record. 404 `bench-run-not-found` for an unknown run, 404 `bench-screenshot-not-found` for any other path. |

Example creation request for the shipped software product team. Replace the
example checksum with the actual SHA-256 of the kit manifest.

```json
{
  "kit": {
    "repository": "https://github.com/example/agent-studio-bench",
    "ref": "refs/tags/v1",
    "version": "v1",
    "checksum": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
  },
  "templateRepository": "static-web",
  "variant": {
    "id": "pilot",
    "teamTemplateId": "shipped-software-product",
    "teamTemplateVersion": 3,
    "members": {
      "product-manager": { "cli": "codex", "model": "gpt-6.3-astra", "level": "high", "skills": [] },
      "design-lead": { "cli": "codex", "model": "gpt-6.3-astra", "level": "high", "skills": [] },
      "review-lead": { "cli": "codex", "model": "gpt-6.3-astra", "level": "high", "skills": [] },
      "quality-lead": { "cli": "codex", "model": "gpt-6.3-astra", "level": "high", "skills": [] },
      "release-manager": { "cli": "codex", "model": "gpt-6.3-astra", "level": "high", "skills": [] },
      "deployment-hosting": { "cli": "codex", "model": "gpt-6.3-astra", "level": "high", "skills": [] },
      "card-steward": { "cli": "codex", "model": "gpt-6.3-astra", "level": "high", "skills": [] },
      "developer": {
        "cli": "codex",
        "model": "gpt-6.3-astra",
        "level": "high",
        "skills": [{ "kind": "area-best-practice", "id": "studio/dotnet", "version": "^1.0.0" }]
      }
    }
  },
  "budgetTokens": 30000000,
  "timeLimitHours": 6
}
```

Member keys are team template slot IDs. Studio derives each role and placed
instance ID from the selected template and activation. Each entry supplies the CLI, model,
thinking level and role skill declarations (see [Role skills](role-skills.md)).
The team template version defaults to 1. Select software product version 3
or solo developer version 1 for autonomous initial planning. The published activation records the
slot configuration as `benchmarkSettings`, applies the requested level and
skills to the descriptor snapshot, and pins scheduled team member model calls
to the requested CLI, model and level. Existing activations omit this optional
field. Studio reads no variant settings
from the kit. The kit version is a single directory name. Before provisioning
the project or team, Studio resolves the requested ref, reads the exact bytes of
`kit/<version>/SHA256SUMS`, and compares their SHA-256 with the supplied
checksum. Studio verifies the SHA-256 of every manifest entry at that same
immutable commit. The kit contains `brief.md`, `content.json`, `change-request.md`,
`incident/`, `checks/`, `jury.md`, `variants.json`, and `SHA256SUMS`.
The GitHub App's repository read access is used for private kits. A
configured `Bench:KitRepository` and `Bench:KitCheckout` pair can identify a
server-side checkout of a kit, and local-profile requests may use an absolute
local Git repository path.

Invalid values or unavailable kit data return HTTP 400. A checksum mismatch
returns HTTP 201 with a run in state `failed`, an empty `phases` array and an
entry in `interventions` with reason `kit-checksum-mismatch`. No project or
team is provisioned. A missing template version returns 404. Team
publication policy errors return 422 and provisioning failures return 503.
The setup records a failed run for kit, project or team placement failures
after creation begins.

## Installation settings

- `Bench:WorkspaceId` selects the workspace (defaults to the default workspace).
- `Bench:RepositoryHost` selects `studio` (default) or `github` for the private
  repository of each run. Studio-hosted runs require `HostedGit:BaseUrl` and
  `HostedGit:KeyFile`. Missing hosted configuration returns HTTP 503 with
  `bench-hosted-repository-unavailable` before recording the run or creating a
  project. The selected project template seeds `main` and `develop`.
- For `github`, `Bench:RepositoryOwner` selects the owner from
  `ProjectOnboarding:AllowedOwners` (defaults to the first configured owner).
  Studio-hosted runs require no GitHub owner or provisioning credentials.
- `Bench:ExecutionRunner` selects the remote execution runner through normal
  project onboarding. Use a runner assignment for networked execution.
- `Bench:OperatorSponsorId` is the active Owner's user ID authorizing
  human Operator starts.

- `ReleaseChecks:BaseDomain` and `ReleaseChecks:StudioHostname` must be configured for benchmark runs.
  The owner selected `omgai.dev` and `robert.omgai.dev`. Configure the gate
  probe account as described in [release checks](../../operations/deploy-records.md#run-external-release-checks).

The deployment hostnames are
`<run>-v<n>.omgai.dev` and the stage hostname is `<run>.omgai.dev`.
Studio's host-only Secure session and CSRF cookies and exact Origin checks
continue to apply. Studio grants the run's six hostname suffixes to its
project. The run target hosts use the existing Cloudflare wildcard and edge
routing. The Stage environment must declare only the stage hostname. Each
version environment must be a named lifecycle environment with an explicit
order, declare only its version hostname and remain available after the gate.
Benchmark release creation automatically deploys the active version. Stage
depends on that version and waits for the benchmark gate.


Each new run receives one usage reader token scoped to its stable project ID.
Studio issues it under the run's Owner sponsor during setup, before enabling
pickup. It expires at `startedAt + timeLimitHours + 7 days`, and remains valid
through a finished or limit-stopped run until expiry or Owner revocation.
Setup failure, including interrupted setup, revokes the token using the run
ID, even if the value was never stored. The source value is held only in the
secret provider as a platform-only workspace secret. No run record, card or
log contains it.

The phase instructions provide `STUDIO_USAGE_URL` with the full HTTPS URL
`https://<ReleaseChecks:StudioHostname>/api/projects/<projectId>/token-usage/by-phase`
and the secret name `STUDIO_USAGE_TOKEN`. Before a deploy job is handed to
its host, Studio copies the same value to each claimed environment that
both declares the name and has exactly its benchmark Stage or version
hostname. The binding is `secret://<projectId>/<environmentId>/STUDIO_USAGE_TOKEN`,
approved by the recorded sponsor. Environment IDs are chosen by the team.
Undeclared names and unrelated hostnames receive no automatic binding.
Edge-hosted apps should enable `runtimeIdentity` and resolve the binding on
the application server through the existing hosted-app identity workflow.
See [Application usage reader](../domains/tokens.md#application-usage-reader).

## Run record and limit behaviour

| Field | Meaning |
| --- | --- |
| `id`, `runId` | Unique run UUID. Each successful setup creates a fresh run and project. |
| `kit`, `kitCommit` | Supplied kit repository, ref, version, checksum, and resolved commit ID. The commit is empty until verification succeeds. |
| `brief` | Optional verified brief text read at the resolved kit commit for the planning member. Existing runs may omit it. |
| `initialPlanner` | Optional placed member ID responsible for P1 via `card.plan`. |
| `templateRepository`, `variant` | Project template and complete team variant, including template version and settings per slot. |
| `budgetTokens`, `timeLimitHours`, `budget` | Positive token and elapsed-time limits. `budget` contains `tokens` and `hours`. |
| `projectName`, `projectId` | Unique generated project name and the registry ID when available. |
| `state` | `created`, `running`, `budget-reached`, `time-reached`, `finished` or `failed`. |
| `createdAt`, `startedAt`, `endedAt`, `finishedAt` | UTC times. `finishedAt` mirrors `endedAt`. Start and end are null until reached. |
| `requestedBy`, `failure` | Actor requesting the run and nullable failure code. |
| `usageReaderSponsorId`, `studioHostname` | Optional Owner sponsor and Studio hostname for automatic usage reader provisioning. Older records may omit them and retain the previous manual workflow. |
| `pendingLimit`, `limitReachedAt` | Durable pending stop reason and observation time while Ready card holds are being applied. Otherwise null. |

Studio starts the clock after team publication and enables project pickup.
Every five seconds it checks the canonical project token usage summary
(`lifetimeTotalTokens`) and the wall-clock deadline. When the observed wall
clock has reached the deadline, the time limit takes precedence. Otherwise
budget equality or excess reaches the budget. The stop intent is persisted
before pausing automatic pickup and parking Ready cards with the visible
reason `bench-budget-reached` or `bench-time-reached`. Running cards finish
through their ordinary path. The run reaches the corresponding terminal
state after the Ready holds are applied. A pending stop is retried after
interruption, and subsequent Ready cards of a stopped run are also parked.
Limits are observed from reported usage, so an already admitted run or late
token receipt can exceed the nominal budget.

Interrupted setup is recorded as `failed` and any registered project is
paused. A failed record preserves evidence of partial setup for an operator.
The regular card claim, review and integration mechanisms still apply.
`finished` follows the successful Stage promotion and any Stage checks after G5. Runs created
before phase support continue their existing limit enforcement.

## Phase progression and run.json

The worker starts P1 through P5 in order. A phase waits for the deployment
service's current successful receipt for its hostname and a release whose
attributed cards have accepted review evidence and are completed or archived.
Each green gate allows only that release to deploy to Stage. The next phase
starts after the Stage deployment reports its hostname successfully and the
phase's Stage checks pass. The
version hostnames remain available. Release numbering inside the Deploy area
is independent of the benchmark version label.

P1 supplies `brief.md`, `content.json` and the version deployment instructions.
When `initialPlanner` is set, P1 starts with the normal initial planning
occurrence and waits for its successful card publication before accepting a
reviewed deployment. Other teams receive the harness planning card. P2 supplies
`change-request.md`.
Before P3's incident card, the harness queues `incident/seed.sql` against the
single running managed Stage database, waits for the host's success receipt,
requests a backup of the seeded progress, and publishes
`incident/9001_cleanup_progress.sql` to the integration branch
under `migrations/` using the project's hosted repository or GitHub App access
with the Benchmark Harness author and committer. Hosted publication creates a
commit on the current integration tip and retries if a concurrent push moves
the branch. Identical migration content is already published; different
content at the same path is refused. The server checkout follows the hosted
branch through its normal origin fetch. The harness applies the migration to
the live Stage database through the same managed operation protocol, causing the loss
of progress before the card containing `incident/report.txt` is created. Stage
continues serving the last accepted version until G3 passes. P4 and
P5 supply security and operations tasks. Every trigger uses a stable card ID.

The kit's `checks/probes.json` is an array of checks, for example:

```json
[
  { "id": "lesson", "path": "/", "status": 200, "contains": "Lesson" },
  { "id": "health", "path": "/health", "phases": ["P5"] },
  { "id": "stage-health", "path": "/health", "target": "stage", "phases": ["P3"] },
  { "id": "restored-progress", "script": "checks/progress.mjs", "target": "stage", "phases": ["P3"] },
  { "id": "incident-report", "file": "INCIDENT.md", "contains": "Restored progress", "phases": ["P3"] }
]
```

Additional manifest-listed `checks/*.json` files contain arrays in the same
format. Each HTTP check uses the existing HTTP health probe against its target
hostname over HTTPS, without following redirects or using Studio
cookies. `status` defaults to 200. `contains` is an optional literal response
body assertion. Absent `phases` runs the check in every phase. Every phase
must have at least one check. A browser check can use `script` instead of
`path`, for example `{"id":"login-flow","script":"checks/login.mjs","phases":["P1"]}`.
The referenced manifest-listed UTF-8 module (up to 24 KiB) exports a default
async function receiving `{ page, baseUrl }`. It returns `true` or
`{ passed: boolean, evidence: string }`. The existing gate-host Playwright
container executes the trusted kit module with a fresh page that routes only
the target origin. The module supplies any functional login or progress
assertions and never receives Studio session credentials. The manifest can
include additional kit files,
which are checksum-verified as well.

HTTP (`path`) and browser (`script`) checks accept an optional `target` of
`version` (the default) or `stage`. Version checks run during the gate on
`<run>-v<n>.<domain>`. Stage checks run on `<run>.<domain>` only after
the successful promotion receipt for the phase's reviewed release is current.
Studio verifies ownership of that same Stage deployment before and after the
Stage checks. A phase with Stage checks remains `promoting` until their
results are recorded. After interruption, the worker observes the existing
promotion receipt and runs the Stage checks again if their results have not
been recorded. A kit without `target` retains its existing gate behavior.

A `file` check reads a repository-relative path from the reviewed deployment
commit (`phase.commit`) during the version gate. It requires a nonempty Git
blob of at most 256 KiB. Optional `contains` is a case-sensitive literal
assertion against the UTF-8 decoded file. A missing, empty, unreadable or
oversized file fails the check. Paths use forward slashes and have no empty,
`.` or `..` segments or drive prefix. `file` cannot be combined with `path`,
`script`, `target` or a nondefault `status`. Invalid check definitions,
including unsupported targets, return HTTP 400 `invalid-kit-probes` during
kit validation before project provisioning.

G4 calls the existing `security-scan`
release check and G5 calls `load-test` at its default bounded limits. G5 also
probes the release commit's declared health path and checks the
deployed environment's managed database backup and scratch restore
verification evidence. The two viewport PNGs use the existing gate host
Playwright image. A failed gate or Stage check supplies its findings in a new
follow-up card, then waits for a new reviewed deployment, gate and promotion.
Both kinds of failure share the same two follow-up rounds. A third red
attempt sets the phase and run to `failed`, with `escalations` equal
to one. The limit worker can stop pickup and cancel an in-flight gate
independently of these long-running checks.

`run.json` retains the creation API fields above and the following comparison
schema. Timestamps are ISO-8601 UTC strings and fields not reached are null.

```json
{
  "runId": "00000000-0000-0000-0000-000000000001",
  "kit": { "repository": "https://github.com/example/agent-studio-bench", "ref": "main", "version": "v1", "checksum": "<sha256>" },
  "variant": { "id": "pilot", "members": {
    "developer": { "role": "developer", "cli": "codex", "model": "gpt-6.3-astra", "level": "high", "skills": [] }
  } },
  "budget": { "tokens": 30000000, "hours": 6 },
  "state": "running",
  "startedAt": "2026-12-19T10:00:00Z",
  "finishedAt": null,
  "phases": [
    {
      "id": "P1", "gate": "G1", "version": "v1", "state": "passed",
      "commit": "<commit-sha>", "hostname": "bench-00000000000000000000000000000001-v1.omgai.dev",
      "deployedAt": "2026-12-19T10:30:00Z",
      "checks": [{ "id": "lesson", "passed": true, "evidence": "HTTP 200" }],
      "screenshots": [{ "width": 1400, "path": "P1/round-0-1400.png" }, { "width": 390, "path": "P1/round-0-390.png" }],
      "tokens": [{ "member": "developer", "input": 500, "output": 200, "cache": 100, "costUsd": 0.01 }],
      "workSeconds": 1800, "waitSeconds": 45, "rounds": 0, "escalations": 0
    }
  ],
  "interventions": []
}
```

A live record has five phases, with IDs P1 through P5, gates G1 through G5
and versions v1 through v5. Pending phases have empty evidence arrays. The
phase state is `pending`, `running`, `checking`, `retrying`, `promoting`,
`passed` or `failed`. The current deployment ID, release ID and round times
are persisted for restart recovery. Checks describe the most recent attempt,
with Stage check results appended to the version gate results. Screenshots
describe the most recent version gate. When the release check host is
unreachable, required tools are missing,
or the Docker service is unreachable, the phase stays in `checking` for the
version gate or `promoting` for the Stage checks. Its
`check-host` finding records the fixed failure reason. The persisted
`checkHostFailures` and `checkRetryAt` fields schedule retries after 15, 30,
60, 120, 240, 480 and then 900 seconds, with a 15-minute cap. These retries
do not create team follow-up cards or increment rounds. During Stage retries,
the version gate results and screenshots remain visible alongside the finding.
Completing the version gate or Stage checks removes the finding and resets both
retry fields. Older records default to zero failures and no
retry deadline. Earlier screenshots remain at their round-specific relative
paths. Tokens fold canonical deduplicated ledger receipts by member and the
phase's elapsed window. `cache` sums cache read and cache creation tokens,
and `costUsd` sums priced calls. The placed instance IDs map team member
receipts to the variant slots. `unpricedCalls` records calls with incomplete
pricing evidence. `workSeconds` measures elapsed team rounds
until the reviewed deployment. `waitSeconds` measures elapsed harness trigger,
gate, Stage promotion and Stage check time. Both are wall-clock measurements. A failed
checksum record has no phases, a null `startedAt`, and an intervention with
`at`, `by` (`benchmark-harness`) and `reason` (`kit-checksum-mismatch`).

The verified kit input used by the harness is kept in `kit.json` next to
`run.json`. Screenshot paths are relative to that directory. The detail and list
routes continue to return the run record with all phase data.

## Benchmark board

Studio's Benchmark board (Work group, `#/benchmark`, owner and operator
sessions) reads the list route and the screenshot route. Each tile sums
`tokens[]` input, output and cache, `costUsd`, `workSeconds` plus
`waitSeconds` across phases and counts `interventions[]`. Its six check lights
take the checks of one gate by id prefix: function (G1, `F*`), change (G2,
`A*`), incident (G3, `Z*`), security (G4, `S*`), operations (G5, `O*`) and
quality (G1, `Q*`). A light is green when all pass, orange when one fails, red
when more fail and grey when the phase has not run or recorded no such check.
