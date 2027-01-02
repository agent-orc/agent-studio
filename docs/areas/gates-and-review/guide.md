---
tags: [gates-and-review]
---

# Gates and review

This area covers the checks between a finished coding run and an accepted card: the Remote Review with its aspects and grade, the build and test gates (per card, batch, remote, post-merge), and the acceptance rail. Studio reviews every card, gates deliveries alone or in batches, and refuses an acceptance it cannot prove on the integration branch.

## At a glance

| Topic | Today |
|---|---|
| Review | Remote Review attempts are claimed, leased and reported by review hosts over `/api/v1`; aspects give pass, concerns or block, and a quality grade A to D sits on the card. |
| Batch gate | Off by default per project; when on, it groups reviewed deliveries into one candidate (close size 4, maximum 8, minimum 2) and runs the full suite once. |
| Isolation | A deterministic red batch is halved in order, at most ceil(log2 n) diagnostic runs per cycle; only a green survivor rerun publishes. |
| Remote gate | Gate work runs on Linux gate hosts, either over SSH or as an outbound pull worker. |
| After the merge | Testing strategy `fast` (default), `balanced` or `strict` decides what runs before and after the merge; post-merge runs execute on coding hosts. |
| Red tests | A test failing twice can be quarantined (held 24 h, one renewal, at most 3 held and 8 in total per project). |
| Acceptance | One integration truth (`TaskIntegrationStatusService`) feeds the board, the card and the acceptance check; the rail refuses once per state change. |
| Overrides | Accepting without green evidence needs an Owner confirmation (`card.accept-override`, level `click`). |

## What it does

### Review

| Part | What it does |
|---|---|
| Remote Review | A review host claims an attempt (`POST /api/v1/runners/{runnerId}/review-claims`), renews its lease and reports (`/api/v1/reviews/attempts/{attemptId}/report`). |
| Aspects and grade | Aspect runners report pass, concerns or block. The code-review step adds a grade: A complete with evidence, B small gaps, C concerns, D misses the goal ([CodeReviewGrade.cs](../../../backend/Features/Review/CodeReviewGrade.cs)). |
| Review evidence | `GET /api/tasks/{id}/review-projection` is the single projection for the Evidence tab, the escalation banner and `studio-op accept`. |
| Review packages | Project setting `review.package`: `off` or `shadow`. Shadow reviews packages beside the per-card review with no lane or verdict effect; `dossier` is defined but refused as not implemented ([ReviewPackageContracts.cs](../../../contracts/TaskServer.Contracts/ReviewPackageContracts.cs)). |
| Brief check | Before Ready, one model call checks the summary and brief; findings send the card back to Preparation, a failed or slow check lets it run ([brief check](../../system/contracts/brief-check.md)). |

### Gates

| Gate | What it does |
|---|---|
| Per-card build and test | Build, affected tests and guards on the delivery; exact-SHA verdicts are cached per project and can be invalidated. |
| Batch pre-check | Build and guard filter on one member before admission, when a spare slot exists; on by default for Agent Studio only. |
| Batch gate | One flight per project; queue is first in, first out with a 45-minute maximum wait; replay uses `git merge-tree` without checkout ([BatchGatePolicy.cs](../../../backend/Features/Gates/BatchGate/BatchGatePolicy.cs)). |
| Remote gate | `--remote-build-test-gate-worker` (SSH bridge) or `--pull-build-test-gate-worker` (outbound pull) modes of the backend binary. `BatchGate:Execution=claimed` makes batch suites claimable gate work. |
| Post-merge (develop checks) | Coding hosts claim a project window over `/api/runner/post-merge/projects` and run the merge-window suites on the integration tip ([post-merge API](../../system/contracts/post-merge-api.md)). |
| Test quarantine | Held quarantines hold only cards whose paths reach the test; flaky or environment failures get a 7-day report-only quarantine ([RedTestTriageFacts.cs](../../../orchestration-decisions/RedTestTriageFacts.cs)). |
| Remote author checks | Opt-in pilot: a running coding session sends a named build to spare gate capacity through `scripts/agent-check-remote` and gets an advisory receipt. |

#### Which tests are guards

The guard filter `FullyQualifiedName~.Architecture.|Category=Guard` runs with every card that changes .NET code or documents. A test that compares files across the repository can break through a change that names nothing it uses, so it must be in this filter.

| Test | Trait |
|---|---|
| Reads tracked repository files (source code, documents, prompts, scripts, project files), directly or through a helper, field, constructor or fixture class | `[Trait("Category", "Guard")]` on the method, or on the class when all its tests qualify |
| Reads only fixture data: `Fixtures` or `Golden` of a test project, or `testdata/` | None needed |
| Uses the repository root only to start a built component | None needed |
| Has `Category=MachineBound` | Keeps that trait and does not get `Guard` |

`ArchitectureTestSelectionGuardTests` checks the five .NET test projects of the review plan and names each test that reads the repository without one of the two traits. A new private helper that climbs to the repository root is recognized; the scan itself is in [RepositoryReadingTestScanner.cs](../../../backend.Tests/Architecture/RepositoryReadingTestScanner.cs).

The self-check of an author (`scripts/agent-check.sh verify`) runs fewer guards when every changed path is a file in `frontend/` or `docs/` or Markdown in the repository root. It then runs only the guard classes that [agent-check-guard-readers.json](../../../backend.Tests/Architecture/agent-check-guard-readers.json) records for the changed places:

| Key of the record | Guard classes | Run for a change in |
|---|---|---|
| `frontend`, `docs` | Read files in that folder | That folder |
| `root` | Read files directly in the repository root | Markdown in the root |
| `undetermined` | Read the repository, but the scan cannot tell where | Any of the three |

A .NET file, a path that a .NET project takes as an input, a project input whose MSBuild property cannot be resolved, any other path, `--full` and the rebuild after an interrupted check run every guard. The review, the integration check and develop do not use the record.

`GuardReaderRecordTests` fails when a guard class reads one of these places and the record does not name it, or when the record names a class without guard tests. The message lists each missing entry. Build the path from the repository root with literals or constants so that the scan can resolve it; a class that hands the root to a process, to product code or to a helper that the scan cannot follow (recursive, virtual or abstract) belongs under `undetermined`. The scan cannot see a test that reads the repository only through product code which finds the root itself. Record such a class by hand.

### Why a card's tests did not find a fault

When the full check on develop confirms a regression, the incident stores one
reason why the tests of the causing card did not find it (AGT-5584). Studio
compares the red test with the selection audit of the last settled review of
that card before the red run ([MissedFaultPolicy.cs](../../../backend/Features/Integration/PostMerge/MissedFaults/MissedFaultPolicy.cs)).
A local auto review stores this audit; for a remote review the commands of its
sealed plan are the audit.

| Reason | Meaning | What it points to |
|---|---|---|
| `not-selected-rule-test` | The review did not select the test, and the test is a rule test: it has the trait `Category=Guard` or lies in a folder `Architecture`. | The guards that every review must run. |
| `not-selected` | The review did not select the test, and it is any other test. | The mapping from changed files to tests. |
| `selected-and-green` | The review ran the test and passed. The fault needs the merged code of several cards, or the test does not fail every time. | The merge or the test, not the selection. |
| `unknown` | The incident has no attributed merge, no card or no selection audit, the review ran the test without passing, or the audit does not decide the question. Faults of frontend tests are often here. | The evidence, not the selection. |

An environment fault and a flaky test get no reason. The reason is computed
once. When a later run attributes the fault to another merge, Studio computes
it again and writes the old value to the incident log. After the first start
with this function, stored incidents of the last 60 days get their reason.
Insights shows the numbers on the page
[Improvements](../../operations/improvements.md#faults-that-the-tests-of-a-card-did-not-find).

### Acceptance

| Part | What it does |
|---|---|
| Acceptance check | Completion needs Git proof that a verified publication on the integration line contains the delivery; a receipt can come from the card's own verification, a later green gate or post-merge run, or a human candidate verification. |
| Acceptance rail | A hosted sweep over Human Review that diagnoses and recovers; it remembers each refused fingerprint and skips the card until a fact changes ([AcceptanceRailHostedService.cs](../../../backend/Features/Tasks/Acceptance/AcceptanceRailHostedService.cs)). Held cards (`AcceptanceRail:HoldList`, `orchestrator-hold`, decision blockers) stay put. |
| Only the Owner | Decisions groups finished, integrated cards that need the Owner under "Finished, only you can accept", each with one reason sentence ([hint and group](../../system/domains/tasks.md#acceptance-hint-and-the-owners-group-agt-5490)). |
| Acceptance readiness | A dry run of the completion for every Human Review card: ready, or the check that refuses and a prefilled round. |
| Operator acceptance | `studio-op accept` accepts only with green evidence and no open decision ([AcceptanceHintPolicy.cs](../../../backend/Features/Review/AcceptanceHintPolicy.cs)). The CLI reads the hint of the server and keeps [its own copy](../../../tools/studio-op/src/accept-policy.mjs) for an older one; the server still applies its own integration check. |

## How it fits together

```text
 coding run --> result ref
                   |
                   v
        +---------------------+      +------------------+
        | Remote Review       |----->| grade + aspects  |
        | (review host)       |      | review evidence  |
        +---------------------+      +------------------+
                   |
                   v
   per-card gate --> batch pre-check --> batch gate (local or remote host)
                   |                          | red: halving isolation
                   v                          v
           integration branch <-- publish green candidate
                   |
                   v
   post-merge run / receipt --> acceptance check --> Completed
                                     ^
                     acceptance rail and studio-op accept
```

Review and gates produce evidence; the acceptance check reads only Git ancestry plus a verification receipt, never a lane state.

## Where it is in the Studio

| View | Where | What you see |
|---|---|---|
| Batch lane indicator | Board, Auto Review and Human Review lane headers (`#/projects/:p/board`) | Current batch state and red alerts; click opens the batch panel. |
| Batch verification panel | Dialog from the lane indicator, the attention control, or a Magazine batch entry | Red and running batches, recurring failed tests, current plan, isolation, quarantine and per-task gates. |
| Acceptance readiness bar | Human Review lane header | Which cards would be accepted now and why others are refused. |
| Team tab of a card (Evidence and Code Review) | `#/tasks/:key/team`; the old `#/tasks/:key/review`, `?view=evidence` and `?view=code-review` open it | Review attempts, aspects, grade, gate results; the batch detail on the card. |
| Batch settings | Project Settings rail entry (`#/projects/:p/settings`), section "Batch verification" | Enable, scope (documentation or code), planner (threshold or look-ahead), sizes. |
| After-merge runs | Deploy area, Operations view | Post-merge runs of the project. A link with `run=<run id>` marks one run. |
| Missed faults | Insights, Improvements (`#/projects/:p/improvements`) | Faults of the full check per reason, with card and run. |

## Commands

| Command | What it does |
|---|---|
| `studio-op triage [--project P]` | Flights, red and isolating members, pending pushes, next safe member operation (`GET /api/operator/batch-triage`). |
| `studio-op eject CARD [--project P]` | Remove a member from a batch; the only member action during isolation. |
| `studio-op accept KEY...` | Accept with green evidence; exits 7 with `accept-refused` otherwise. |
| `studio-op accept-with-reason KEY "reason"` | Ask the server for an override completion with a written reason. |
| `studio-op accept --batch FILE` | Override acceptances for Owner confirmation; needs a session with `cards.accept-override`. |
| `studio-op post-merge run-again --project P --reason R` | One fresh post-merge run of the current tip (`gate.rerun`). |
| `studio-op post-merge lift-stop --project P --reason R` | Lift an environment stop on develop; needs a confirmation ([runbook](../../operations/develop-stop-environment-fault.md)). |
| `scripts/fetch-gate-artifact.sh URL RUN NAME OUT` | Download one gate artifact (`GET /api/gate-artifacts/{runId}/{name}`). |
| `scripts/agent-check-remote` | Remote author check: blocks for an approved remote build and prints its receipt. |
| `GET /api/projects/{p}/batch-gate/state` | Batch state, pre-check verdicts and counters, quarantined records; siblings `report`, `ledger`, `failed-tests`, `run-evidence`. |
| `POST /api/projects/{p}/batch-gate/close-now`, `.../queue-stalls/release` | Close the forming batch now; release a stalled queue. |
| `GET /api/pipeline/acceptance-rail` | Rail snapshot including `Suppressed`. |
| `POST /api/tasks/acceptance-readiness` | Dry-run acceptance for Human Review cards. |
| `GET`/`DELETE /api/projects/{p}/gate-result-cache` | Read or invalidate the exact-SHA verdict cache. |
| `/api/projects/{name}/test-quarantines` (`start`, `renew`, `lift`) | Manage test quarantines. |

## Limits and known gaps

- Review packages run only in shadow; the live `dossier` mode (slice S5) is refused. The packages Dossier lists S1, S5 and S6 as not built.
- The batch pre-check is on only for Agent Studio unless a project sets `preCheckEnabled`; if no slot frees before the batch deadline an unchecked member can join.
- Engine ownership of the batch-plan decision is refused while `TaskServer:BaseUrl` proxies orchestration; the monolith keeps it.
- The acceptance rail's refusal ledger is in memory: a backend restart re-evaluates every card once.
- The code comments say the `strict` strategy keeps the pre-merge batch gates; whether `fast` and `balanced` projects use the batch gate when it is enabled is not stated there (unverified).
- The remote author check pilot covers one physical bridge host.
- A failed or slow brief check lets the card run and records `brief-check-unavailable`.
- Doc drift: the pipeline domain map says `BatchGate:Execution=claimed` refuses startup with `TaskServer:BaseUrl`, but `Program.cs` now selects a Task Server subject authority in that case.
- Doc drift: the evidence-gate designated topic was last synced in July 2026; two operations folders keep German names (`remote-gate-zielbild`, `unverifizierte-lieferungen`).

## Plans and further reading

| Document | What it covers |
|---|---|
| [Review and gate on packages](../../review-gate-packages/index.html) | Package review and gate plan (PK1 to PK9), shadow slice state. |
| [Red test isolation](../../red-test-isolation/index.html) | Quarantine, line guardian, test envelope. |
| [Remote author checks](../../remote-author-checks/index.html) | Opt-in remote build pilot from a coding session. |
| [Merge gate economics](../../merge-gate-economics/index.html) | Archived analysis behind verdict reuse and affected-suite selection. |
| [Gates: batch gate and remote gate](../../operations/gates/index.html) | Operations Dossier; see also [batch gate delivery state](../../operations/gates/batch-gate.md). |
| [Remote gate target architecture](../../operations/remote-gate-zielbild/index.html) | Decided remote gate and integration boundary. |
| [Auto-review evidence gate](../../concepts/designated-topics/evidence-gate.md) | Designated topic pointer. |
| [Review lane runbook](../../operations/review-lane-runbook.md) | Review host capabilities, empty claims, stall alarm. |
| [studio-op](../../operations/setup/studio-op.md), [operator API](../../operations/operator-api.md) | Operator commands and routes. |
| [Review domain map](../../system/domains/review.md) | System of record for review, receipts and acceptance evidence. |
| [Pipeline domain map](../../system/domains/pipeline.md) | Gates, batch gate, post-merge, acceptance rail. |
| [Review plane](../../system/contracts/review-plane.md), [post-merge API](../../system/contracts/post-merge-api.md), [brief check](../../system/contracts/brief-check.md) | Contracts. |
