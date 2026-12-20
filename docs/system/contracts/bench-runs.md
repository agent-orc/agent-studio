# Benchmark runs

A benchmark run compares a team variant against a fixed benchmark kit in a
fresh project. The run is installation event data. Studio stores one atomic
JSON record per run in `<TaskRepository>/.metadata/bench/<id-without-hyphens>.json`.
Project and team definitions use the normal registry and team publication
contracts. A run does not seed a hello-world card or a project definition
proposal. The team plans its initial cards through [card.plan](team-definition.md#project-card-planning-cardplan).
Benchmark phases have a separate contract to follow.

## API

All three routes require workspace operation permission and the Owner or
Operator role. The existing session Origin and CSRF checks apply to mutations.
An Owner starting a run uses a fresh team activation step-up. A human Operator
may start a run when the installation has configured an active Owner sponsor
(`Bench:OperatorSponsorId`). An operator agent or API token needs the Owner's
approval of the exact request, using the existing team member change approval
operation. The Owner sponsors grants for the new project's team.

| Method and route | Response |
| --- | --- |
| `POST /api/bench/runs` | 201 with the started run and a Location header identifying its detail route. |
| `GET /api/bench/runs` | 200 with an array of runs, newest first. |
| `GET /api/bench/runs/{id}` | 200 with the run, or 404 `bench-run-not-found`. |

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

Member keys are team template slot IDs. Each entry supplies the CLI, model,
thinking level and role skill declarations (see [Role skills](role-skills.md)).
The team template version defaults to 1. Select software product version 3
or solo developer version 1 for autonomous initial planning. The published activation records the
slot configuration as `benchmarkSettings`, applies the requested level and
skills to the descriptor snapshot, and pins scheduled team member model calls
to the requested CLI, model and level. Existing activations omit this optional
field. Studio reads no variant settings
from the kit. The kit version is a single directory name. Before creating
anything, Studio resolves the requested ref, reads the exact bytes of
`kit/<version>/SHA256SUMS`, and compares their SHA-256 with the supplied
checksum. The kit contains `brief.md`, `content.json`, `change-request.md`,
`incident/`, `checks/`, `jury.md`, `variants.json`, and `SHA256SUMS`.
The GitHub App's repository read access is used for private kits. A
configured `Bench:KitRepository` and `Bench:KitCheckout` pair can identify a
server-side checkout of a kit, and local-profile requests may use an absolute
local Git repository path.

Invalid values, missing kit data or a checksum mismatch return HTTP 400
(`kit-checksum-mismatch` on a mismatch). No project, team or run record is
created for a mismatch. A missing template version returns 404. Team
publication policy errors return 422 and provisioning failures return 503.
The setup records a failed run if project or team placement fails after
creation begins.

## Installation settings

- `Bench:WorkspaceId` selects the workspace (defaults to the default workspace).
- `Bench:RepositoryOwner` selects the owner of the new private repository from
  `ProjectOnboarding:AllowedOwners` (defaults to the first configured owner).
- `Bench:ExecutionRunner` selects the remote execution runner through normal
  project onboarding. Use a runner assignment for networked execution.
- `Bench:OperatorSponsorId` is the active Owner's user ID authorizing
  human Operator starts.

Deployment phases will use an installation-configured base domain, with
`omgai.dev` as the owner's selected value. Their deployment hostnames are
`<run>-v<n>.omgai.dev` and the stage hostname is `<run>.omgai.dev`.
Studio's host-only Secure session and CSRF cookies and exact Origin checks
continue to apply. Deployment hostname allocation, DNS and hosting belong
to the phase and deployment work.

## Run record and limit behaviour

| Field | Meaning |
| --- | --- |
| `id` | Unique run UUID. A later POST always creates a fresh run and project. |
| `kit`, `kitCommit` | Supplied kit repository, ref, version, verified checksum, and resolved commit ID. |
| `brief` | Optional brief text read at the resolved kit commit for the planning member. Existing runs may omit it. |
| `templateRepository`, `variant` | Project template and complete team variant, including template version and settings per slot. |
| `budgetTokens`, `timeLimitHours` | Positive token and elapsed-time limits. |
| `projectName`, `projectId` | Unique generated project name and the registry ID when available. |
| `state` | `created`, `running`, `budget-reached`, `time-reached`, `finished` or `failed`. |
| `createdAt`, `startedAt`, `endedAt` | UTC times. Start and end are null until reached. |
| `requestedBy`, `failure` | Actor requesting the run and nullable failure code. |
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
`finished` is reserved for the subsequent phase completion workflow.
