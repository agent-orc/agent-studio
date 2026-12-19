# Benchmark runs

A benchmark run compares a fixed kit with a specified team variant inside one
fresh project. Each run gets its own private repository, project and team.
Benchmark data is installation event data stored as one atomic JSON record per
run under `<TaskRepository>/.metadata/bench/<id>.json`.

## API

These installation routes require an Owner or workspace Operator with
`workspace.settings.write`. Creation uses the signed-in human actor for
project and team-publication audit records. The benchmark creation request
authorizes activation of the template members inside this specific new
project. Ordinary team placement retains its existing Owner step-up contract.

| Request | Response |
| --- | --- |
| `POST /api/bench/runs` | 201 with the started run and its detail URL in the Location header. |
| `GET /api/bench/runs` | 200 with an array of runs, newest first. |
| `GET /api/bench/runs/{id}` | 200 with one run. 404 `bench-run-not-found` for an unknown UUID. |

### Create

The request body has the following fields.

| Field | Meaning |
| --- | --- |
| `kit.repository` | The kit repository's GitHub URL, registered project ID or registered project name. A configured installation kit repository is also accepted. |
| `kit.ref` | Git branch, tag or commit ID, using letters, digits, dots, underscores, slashes or hyphens. |
| `kit.version` | A single folder name under `kit/`, using letters, digits, dots, underscores or hyphens and starting with a letter or digit. |
| `kit.checksum` | 64 hexadecimal digits, the SHA-256 of the exact bytes of `kit/<version>/SHA256SUMS`. |
| `templateRepository` | A project creation template ID, such as `static-web` or `container-service`. |
| `variant.id` | The caller's variant identifier. |
| `variant.teamTemplateId` | An ID in the team template catalog, including shipped templates. |
| `variant.teamTemplateVersion` | Positive immutable team template version. Defaults to 1. |
| `variant.members` | An object keyed by template member slot ID. Every slot must appear exactly once. Each value has `cli`, `model`, `level` (low, medium, high or xhigh), and `skills` (an array of [role skill declarations](role-skills.md), possibly empty). |
| `budgetTokens` | A positive integer lifetime token budget. |
| `timeLimitHours` | A positive finite number of hours. |

Studio checks the manifest at the requested revision using its GitHub App
repository access, or the local checkout for a kit with no GitHub remote or
an explicitly configured local kit. A manifest that
cannot be read returns 400 `bench-kit-unavailable`. A different checksum
returns 400 `bench-kit-checksum-mismatch`. Both checks precede any creation of
a run record, project, repository or team. Invalid request fields and slot
mappings return 400 `invalid-bench-run` or `invalid-bench-variant`.
Unknown team template versions return 404 `team-template-not-found`.

The installation may set `Bench:KitRepository` to the kit URL, which registers
it for Studio-host-only GitHub App access. An optional `Bench:KitCheckout`
names a local checkout of that configured repository. This supports a local
kit in tests and offline installations. `Bench:WorkspaceId` defaults to the
default workspace. `Bench:RepositoryOwner` defaults to the first configured
project-onboarding allowed owner. Project provisioning applies its existing
repository template, owner allow list and build validation. If
`Bench:ExecutionRunner` is configured, Studio assigns that runner and enables
automatic pickup after team placement. Local installations enable local
automatic pickup. A networked installation without an assigned runner has
paused pickup until its execution runner is assigned.

Studio records the request, provisions the project and publishes the selected
template using the existing team publication transaction. Variant member
settings are saved on each activation as `benchmark`. Member occurrence
model selection uses the specified CLI, model and level as a hard pin.
The activated role snapshot carries the requested skills and thinking level.
The request supplies all variant settings. The kit's `variants.json` is
independent reference material for subsequent benchmark phases. Creation
leaves the fresh project's board empty for the later planning step.

## Run record and limits

A run includes `id` (UUID), `kit`, `templateRepository`, `variant`,
`budgetTokens`, `timeLimitHours`, `projectName` (unique `bench-<uuid>`),
`projectId` (nullable during creation), `state`, `createdAt`, `startedAt`,
`endedAt` (UTC times, null when absent), and nullable `failure`.

| State | Meaning |
| --- | --- |
| `created` | The checksum passed and the creation record exists. Provisioning or team publication is in progress. |
| `running` | The project and team are ready. Time runs from `startedAt`. |
| `budget-reached` | Lifetime project token usage reached or exceeded the specified budget. |
| `time-reached` | The time limit elapsed. |
| `finished` | Reserved for benchmark phase completion. |
| `failed` | Setup failed or was interrupted. The record identifies the project if registration succeeded. |

The Studio worker checks runs every five seconds against the same lifetime
total used by the project [token usage summary](../domains/tokens.md), with a
fresh ledger read for enforcement, and the UTC clock. Time is checked first when both limits are observed together.
Once reached, Studio durably latches the terminal state and end time, pauses
automatic pickup via the existing deferred-mode control and parks Ready
cards in place with the visible reason `bench-budget-reached` or
`bench-time-reached`. It retries holds on subsequent checks, including after
restart and for later Ready cards. A card already running finishes its
current work. The sampling interval and work already admitted before the
limit can cause measured usage to exceed the budget.

Setup failures retain a failed record for diagnosis. A provisioner failure
uses the existing project-create compensation. A failure after project
creation leaves the project identifiable with pickup paused. An interrupted
creation record becomes failed on the next worker sweep. Phase triggers,
external deployment checks, jury scoring and board presentation are
subsequent contracts.
