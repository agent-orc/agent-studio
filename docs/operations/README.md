# Operations

Operator-facing setup, runtime, security, and git workflow docs.

## Documents: kinds, states and the board columns

The product calls every Dossier a **Document** and shows its kind (Owner
decisions E1, E10 and E14 of 07.12.2026, AGT-4766). Code, routes, keys
(`AGT-W…`) and the folder layout keep the name `workbench`. The kinds, their
states and the five board columns live in one place,
[`backend/Features/Docs/DocumentLifecycleMap.cs`](../../backend/Features/Docs/DocumentLifecycleMap.cs).
The Studio and the API clients read the labels from the list and detail
payloads; none of them keeps a copy of the map.

Each kind keeps its own state names, and every state belongs to one column:

| Kind (`kind`) | Draft | Proposed | In delivery | Current | Archived |
|---|---|---|---|---|---|
| Plan (`plan`) | `draft` | `proposed` | `in-delivery` | `current` | `archived` |
| Story (`story`) | `draft` | `proposed` | `in-delivery` | - | `done` |
| Decision (`decision`) | `draft` | `open` | - | `decided` | `superseded` |
| Research (`research`) | `draft` | - | `in-progress` | `published` | `outdated` |
| Guide (`guide`) | `draft` | - | - | `current` | `archived` |
| Goal (`goal`) | `draft` | `proposed` | `active` | - | `done` |

A document without a kind uses the column names as its states. The state
label is the state name in sentence case (`in-progress` reads In progress).

**Stored fields.** `workbench.json` (schema 1) carries `kind`, the state of
record `state` in the kind's vocabulary, and the system `status` that the
decision, documentation and archive services read. The column of a state
decides the status it is stored with: Draft `draft`, Proposed
`decision-pending`, In delivery `decided` (an existing `active` stays
`active`), Current `documented`, Archived `archived`. A record without
`state`, or whose `state` sits in another column than its `status` (an older
writer or a decision confirm changed only `status`), reads as the state its
kind has for the status's column. That is also the label mapping of the stored
values: `draft` Draft, `decision-pending` Proposed, `decided` and `active` In
delivery, `documented` Current, `archived` Archived. Where a kind lacks the
column, the status lands in the kind's own state: a story in `documented` is
`done`, research or a guide in `decision-pending` is `draft`, a decision
document in `decided` or `active` is `decided`, a guide in `decided` or
`active` is `current`, a goal page in `documented` is `active`. A document of
the kind Goal belongs to exactly one goal; see
[The page of a goal](goals.md#the-page-of-a-goal). Optional `owner` (one team member id) and `contributors`
(team member ids) name the people; the ids come from
`backend/Policies/team-members/*.team-member.json`.

**Brief list.** `GET /api/workbenches?view=brief` answers a small list for the
phone's Read page (AGT-5396):
`{ count, projects: [{ id, name, documents: [...] }] }`, newest document first.
Each document has `id`, `key`, `title`, `kind`, `updatedAt`, `sentence` (one plain
sentence of the summary, at most 160 characters), `minutes` (reading time),
`questions` (open questions that still wait for an answer) and `current` (false
for history). Titles and sentences carry no Markdown. Invalid documents are left
out. 200 documents stay below 60 KB; when long sentences exceed that, those of
history documents are shortened first. `project` and the access rules work as in
the full list. Without `view`, or with any other value, the answer is the full
list described next.

**Index.** `GET /api/workbenches?view=index` answers what every Studio page needs
to name, link and count documents (AGT-5641): `{ count, items: [...] }` in the
order of the full list. Each item has `projectName`, `id`, `key`, `title`,
`status`, `stateLabel`, `column`, `phase`, `pattern`, `valid`, `entryPath`,
`updatedAtUtc` and `openDecisionCount`, with the same values as in the full
list. `project` and the access rules work as in the full list.

**Derived state.** The list (`GET /api/workbenches`,
`GET /api/projects/{project}/workbenches`) and detail
(`GET /api/projects/{project}/workbenches/{id}`) endpoints return per document
`kind`, `kindLabel`, `state`, `stateLabel`, `column`, `columnLabel`, and the
hint `derivedState`, `derivedStateLabel`, `derivedColumn` and a one-line
`derivedReason`. `stateCheck` is true where stored and derived state differ;
the Studio then shows a small `check` badge with the reason as tooltip. The
detail endpoint also returns `states`, the kind's states with their labels and
columns, for the state menu. The
rules are checked in this order, over the document's existing cards (the
same membership as the documentation projection; missing references do not
count):

1. Archived: status `archived`, or review verdict `superseded` or `historical`.
2. In delivery: at least one card is not terminal (`Cards: 12 of 17 done`).
3. Proposed: status `decision-pending` and no cards.
4. Current: every card is terminal (`Cards: 17 of 17 done`).
5. Draft: status `draft`.

When no rule applies the stored state stands. The column lands in the kind's
state as above: a story with all cards done is `done`, research waiting on
decisions is `draft`, research with open cards is `in-progress`, a decision
document with open cards stays `decided`, a guide with open cards stays
`current`. Nothing changes the stored state on its own.

**Writes.** Each write takes the descriptor's gate, refuses when another
descriptor write landed since it read the file (`stale-revision`), swaps the
JSON atomically and commits the one path. Schema 2 descriptors are refused
(`unsupported-schema`, 409).

- `POST /api/projects/{project}/workbenches/{id}/state` with
  `{ "state": "current", "reason": "Cards: 17 of 17 done", "actor": "Operator" }`
  sets the state of record. `reason` is required, one line, at most 500
  characters. It writes `state`, the column's `status`, `statusReason`,
  `updatedAt` and `editedBy`, and appends
  `{ state, kind, editedBy, editedAt, note }` to `lifecycleHistory`. A state
  the kind does not have is refused with `invalid-state` (400) and names the
  allowed states, for example "A Guide document has the states draft,
  current, archived." Moving to the state the document already has is
  `idempotent` and writes nothing.
- `PUT /api/projects/{project}/workbenches/{id}/kind` with
  `{ "kind": "plan", "reason": "…", "actor": "Operator" }` changes the kind and
  maps the state: Research becomes a Plan in `proposed` or a Decision in
  `open`; every other change keeps the column, or lands in the new kind's own
  state where it lacks that column (a Plan in delivery becomes a `decided`
  Decision). The history line records
  who, when and why (`Kind research -> plan: …`).
- `PUT /api/projects/{project}/workbenches/{id}/people` with
  `{ "owner": "product-manager", "contributors": ["quality-lead"] }` replaces
  both fields. Unknown team member ids, duplicates and an owner repeated as a
  contributor are refused (400); a null owner or an empty list removes the
  field.

The Studio's document page has a state menu with the kind's states; choosing
one asks for the reason and shows the last three `lifecycleHistory` entries.
The `studio-op doc` output for these labels and `--check` is a follow-up to
AGT-4761, which adds `studio-op doc`.

## Dossier relevance reviews

Each canonical Dossier may carry an optional `review` block in its colocated
`workbench.json` descriptor. Absence means the Dossier has never been reviewed.
The validator accepts this exact shape:

```json
{
  "review": {
    "verdict": "current",
    "supersededBy": ["AGT-W51"],
    "reviewedAt": "2026-09-12T14:00:00Z",
    "reviewedBy": "Operator",
    "note": "The architecture and operating guidance still apply."
  }
}
```

`verdict` is one of `current`, `partially-superseded`, `superseded`, or
`historical`. `reviewedBy` is `Operator` or a task key. Superseded verdicts
require at least one unique Dossier key in `supersededBy`; `note` is a
required sentence of at most 500 characters. `reviewedAt` is a UTC timestamp
ending in `Z` and is assigned by the server.

`PUT /api/projects/{projectName}/workbenches/{id}/review` is the only
application write path. It uses the normal mutation identity boundary
(`X-Client-Id`), atomically replaces `review`, appends the same entry to the
descriptor's `reviewHistory`, and commits the descriptor through the managed
project-repository mutation service. The Dossier orchestrator may use this
endpoint with its task key in `reviewedBy`.

Studio marks a review due when it is older than `Workbenches:ReviewDueDays`
(default 90), or when every related card entered Completed after the review.
The Dossier list also supports never-reviewed, older-than-30-days, and verdict
filters, plus review-age sorting.

## Zweck & Abgrenzung

Betriebswissen für Operatoren: wie das System aufgesetzt, betrieben, abgesichert
und per Git bewegt wird.

**Gehört hierher:** Setup/Onboarding, Runtime- und Observability-Verträge,
Sicherheitsarchiv, Git-Doktrin, Test-Workspaces, Remote-Host-Lebenszyklus sowie
die generierten Betriebs-Seiten (`common-problems/`, `learnings/`).

**Gehört nicht hierher:** erklärende Konzepte und Designentscheidungen (→
`concepts/`), Systemverträge und Domänenkarten (→ `system/`), Qualitäts- und
Style-Guides (→ `quality/`). Code-Verträge (Schemas, Config, In-App-Hilfe) liegen
unter `app/` und werden nur zusammen mit Code geändert.

| Area | Contents |
|---|---|
| [setup/](setup/README.md) | Project onboarding, CLI onboarding, first task, troubleshooting, and worktree stack. |
| [Project definition v2 proposal](docker-ausfuehrungswelt-migration/project-definition-v2-plan.md) and [draft schema](docker-ausfuehrungswelt-migration/project-execution.v2.draft.schema.json) | Inactive extension of [AGT-W51](docker-ausfuehrungswelt-migration/index.html): shared AGT/QS/Voice properties, quality applicability, source references and rollout gates. Active v1 remains unchanged. |
| [security/](security/overview.md) | Security overview, requirements, state, and reviews. |
| [runtime/](runtime/) | Product runtime observability and log-capture contracts. |
| [git/](git/) | Commit, push, and attribution doctrine. |
| [workspace-repository-lifecycle.md](workspace-repository-lifecycle.md) | TaskRepository path classification, hourly drift sweep, catch-up push, Git maintenance, size guard, and manual backlog recovery. |
| [windows-process-spawn-safety.md](windows-process-spawn-safety.md) | Windows console-allocation behavior, mandatory .NET and Node spawn flags, redirected-stream draining, and repository guard tests. |
| [temp-and-cache-hygiene.md](temp-and-cache-hygiene.md) | Who owns what an agent host writes outside its workspaces: the per-process suite temp root, the review executor's per-command temp purge, the product-owned preparation cache with its age and size bounds, and the supported reset for each (AGT-2858). |
| [api-stalls.md](api-stalls.md) | API stalls on a real-size workspace: the load harness, the measured causes, numbers before and after, the `api-stall` warning and the Operations stall panel (AGT-3369). |
| [page-speed.md](page-speed.md) | The main pages measured in a browser after each deploy of Studio: values, limits, setup, `GET /api/diagnostics/page-speed`, stored results and the attention item (AGT-5639). |
| [api-memory.md](api-memory.md) | API memory: the 6 December 2026 OOM, the causes fixed, the measured footprint against the container limit, the 70 % `api-memory-pressure` warning and the production heap-dump procedure (AGT-4744); the 7 December 2026 allocation churn, the `api-memory-churn` warning, the production-shaped load test, the churn diagnosis method and the GC settings decision (AGT-4797); the finding for a cache without effect (AGT-5414). |
| [journal.md](journal.md) | The page Journal: what changed, what the team learned and what waits; where each entry comes from, the read model and its routes (AGT-5599). |
| [improvements.md](improvements.md) | Daily list "where the time goes": route, table of losses, window, minutes per finished card, recording (AGT-5421); the loss a card should reduce and the check after its deploy (AGT-5422); the lesson of a closed check (AGT-5598); the Improvement scout (AGT-5424); the faults that the tests of a card did not find (AGT-5584). |
| [testing/](testing/) | Dedicated test workspace and probe contracts; Windows test baseline and platform gates. |
| [doku-inventur-2026-07/](doku-inventur-2026-07/README.md) | Per-document July 2026 inventory, sampled code checks, archive decisions, and the Phase 2 structure sketch. |
| [haertung-verteilte-ausfuehrung/](haertung-verteilte-ausfuehrung/index.html) | Distributed execution hardening, including runner incidents, invariants, and implementation history. |
| [lagebild-2026-08/](lagebild-2026-08/index.html) | Dated snapshot (03.08.2026) of where the system stands: component topology and hosts, CAR execution-layer status, card distribution across lanes, and open themes with card references. |
| [decision-surface/](decision-surface/README.md) | Ownership, artifact, action, and lifecycle contract for operator decisions on escalated tasks. |
| [board-statusmodell-ist-soll/](board-statusmodell-ist-soll/index.html) | German decision Dossier mapping every board lane transition and proposing integration, acceptance, and archive guards (AGT-2424, with AGT-2301 field evidence). |
| [research-deliverables/](research-deliverables/index.html) | Primary HTML report, companion-link, prompt-block, and lightweight-pipeline convention for Research tasks. |
| [workflow-sized-task-cutting.md](workflow-sized-task-cutting.md) | One-delivery card-cutting rules, bounded acceptance-scope contract, Dossier slice convention, and repeated-review escalation behavior. |
| [remote-hosts.md](remote-hosts.md) | Add, connect, drain, retire, revive, and permanently remove remote runner hosts. |
| [remote-task-server-local-studio.md](remote-task-server-local-studio.md) | Phase A architecture, security, migration, and sub-15-minute rollback plan for a private Hetzner Task Server with Robert's Angular Studio kept local. |
| [releases.md](releases.md) | Tag-driven release assets, component version matrix, guided install, drain-first update, health-gated auto-rollback, and honest CI contract. |
| [url-preview-diagnostics.md](url-preview-diagnostics.md) | URL Preview diagnosis classes, bounded evidence, recovery actions, and Project Settings quick setup. |
| [stable-release-contract.md](stable-release-contract.md) | Immutable Stable tags, build manifests, preflight comparison, rollback identity, and legacy migration. |
| [develop-main-promotion.md](develop-main-promotion.md) | Operator checklist and command for exact-SHA `develop` to `main` promotion, full gate, annotated release marker, and deploy-cron handoff. |
| [batch-gate-concept/](batch-gate-concept/index.html) | Decision dossier for batching eligible pending deliveries onto one fenced candidate, running one single-flight full suite, publishing exact-SHA results with per-member evidence, and isolating red members without racing the promotion train (AGT-2648). |
| [pipeline-delivery-target/](pipeline-delivery-target/index.html) | Pipeline target picture: test tiers T1 to T5 with the full suite after merge, nightly and once on the release candidate before delivery, red-develop attribution and repair, a Delivery section with one board column per declared environment, the Task Server and derived data instead of request-time git, and implementation cards P1 to P13; D1 to D10 decided on the recommended options (AGT-3276). |
| [rebase-merge-and-steering/](rebase-merge-and-steering/index.html) | Decision dossier on stage-specific rebase versus merge through the attribution lens, exact candidate-SHA promotion, current bounce-steer practice, deterministic backend automation, strong guardian escalation, and Batch Gate interaction (AGT-2662). |
| [installer-story/](installer-story/index.html) | German concept Dossier for the guided all-Docker install on a fresh Linux or Windows machine: component matrix, per-step flow with failure modes, Compose and secrets state, test protocol template, and the cut into a Linux run, a Windows run, and the installer implementation (AGT-2503). |
| [application-lifecycle/](application-lifecycle/index.html) | German concept Dossier for the full application lifecycle from a new project to production: three layers (Agent Studio tool, Agent Orchestrator platform, hosting as platform function with operator responsibility), ten lifecycle steps with current state, credentials per step, deployment forms, vanilla platforms V1 to V4, first playthrough and decisions (16.10.2026). |
| [integrierte-plattform/](integrierte-plattform/index.html) | German concept Dossier for one integrated platform from planning through CI/CD to hosting: five zones (tool, control, trust, work, run), the artifact as the only seam between CI and CD, shared building blocks with separate rules, security boundaries, hosting options, secrets and access (secret provider with built-in store and adapters, scopes, users, groups, roles, service accounts), stages S1 to S5 and decisions IP-D1 to IP-D10 (16.10.2026). |
| [workload-identitaet/](../workload-identitaet/index.html) | Decision Dossier for IP-D10 on signed identities and federation for runs, hosts, deployments and hosted apps. |
| [bereitstellung/](bereitstellung/index.html) | German programme Dossier for deployment after the Octopus Deploy pattern: map of Octopus concepts to the platform with stages P1 to P4, project area "Bereitstellung" and workspace dashboard, cards that know their environments, secrets compared with Octopus, rework of the existing Deployment panel, first projects, decisions BD-D1 to BD-D4 and cards BD-1 to BD-5 (16.10.2026). |
| [projekt-navigation/](projekt-navigation/index.html) | German concept Dossier for the project navigation: Deploy and Operations as main items, Dossiers as the bracket over cards instead of epics, the staged removal of epics, cards NV-1 to NV-3 and decisions EP-D1, NV-D1, NV-D2 (16.10.2026). |
| [orchestrator-waechter/](orchestrator-waechter/index.html) | Decision dossier for the global Orchestrator Watcher: trigger catalogue, inspect-rescue-analyze-report ladder, Activity visibility, model economy, authority boundaries, operating model, and recommended slices (AGT-2557). |
| [telemetry-layer/](telemetry-layer/index.html) | Decision dossier for a local-first telemetry layer across organization applications: current-state inventory, shared event model and privacy posture, hybrid file-buffer plus local-push bus, bounded orchestrator actions, Agent Studio operations-hub positioning, and a Coding Agent Chat pilot (AGT-2661). |
| [kontext-orchestrator-chats/](kontext-orchestrator-chats/index.html) | Decision dossier for context-aware project and task chats, including current evidence, context ownership, token budgets, UX sketches, and five delivery slices (AGT-2514). |
| [admin-design-guideline/](admin-design-guideline/index.html) | Decision-pending design guideline for flat, dense admin surfaces, with a light/dark Activity across projects reference, violation audit, and incremental adoption contract (AGT-2583). |
| [escalation-view-information-architecture/](escalation-view-information-architecture/index.html) | Decision-ready information architecture for escalated task details: the header owns the blocker, duplicate Pipeline and Result outcomes are removed, failed-step attention stays, and Result outcome rows become flat (AGT-2643). |
| [timeline-redesign/](timeline-redesign/index.html) | Decision-ready redesign for the Task Timeline and shared Activity presentation: event categories, incident recovery, explanatory technical popovers, bounded payload disclosure, newest-first navigation, light/dark AGT-2577 mockups, and implementation slices (AGT-2631). |
| [statusmd-konzept-karten/](statusmd-konzept-karten/index.html) | Decision dossier on missing generated `status.md` for Concept and Planning cards: complete scaffold inventory, remote V1 finalization root cause, reissue evidence, and decision-ready repair options (AGT-2555). |
| [article-document-authoring.md](article-document-authoring.md) | Authoring contract for the canonical article template, `ui` and `concept` patterns, full-bleed screenshot evidence, capture dates and provenance, and touch-only migration. |
| [demo-instanz/](demo-instanz/index.html) | Decision dossier for a public, read-only demo instance with pinned mock data, a full Dossier lifecycle gallery, a real Task Server, a replay-only Runner, hard execution denial, scrub proof, isolated hosting, reset operations, and implementation slices (AGT-2582). |
| [demo-instanz/replay-only-runner.md](demo-instanz/replay-only-runner.md) | Operator contract for slice S3: the signed replay trace schema, the sealing tool, the narrow `demo.replay` server scope and its typed denials, the claim-free service image, the Simulated labelling rule, and the compromise proofs (AGT-2668). |

Konvergenz-Probe 2026-07-30: develop ist der Arbeitsbranch.
| [deck-icon-exploration/](deck-icon-exploration/index.html) | Round 2 Deck icon alternatives for the multi-faceted project console, with light and dark proofs, recommendation, rejected Round 1 direction, and implementation seam (AGT-2355). |
