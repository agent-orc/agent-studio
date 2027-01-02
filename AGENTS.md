# AGENTS.md

> Root navigation card for Codex CLI, Claude Code, GitHub Copilot coding agent,
> and future agent surfaces. Keep this file short. Mandatory guardrails live
> here; domain system-of-record maps live in `docs/`.

Compatibility shims: [CLAUDE.md](CLAUDE.md), [GEMINI.md](GEMINI.md), and
[.github/copilot-instructions.md](.github/copilot-instructions.md).
Frontend-scoped rules live in [frontend/AGENTS.md](frontend/AGENTS.md) and
apply only under `frontend/`.

## Start Here

- Product overview: [README.md](README.md).
- Future-only product direction: [ROADMAP.md](ROADMAP.md).
- Canonical contribution and style conventions for all agents:
  [docs/start/contribution-and-style-guide.html](docs/start/contribution-and-style-guide.html).
- Documentation index: [docs/start/README.md](docs/start/README.md). Start there when you
  do not already know the right document.
- Operator setup and troubleshooting: [docs/operations/setup/](./docs/operations/setup/README.md).
- Familiar runtime, CLI, permission, filesystem, runner, or state-machine
  failure: search the thematic common-problems libraries
  ([docs/operations/common-problems/](docs/operations/common-problems/) and
  [docs/system/common-problems/](docs/system/common-problems/))
  before debugging from scratch.
- Current state of a designated topic (so we do not re-discover the same ground):
  [docs/concepts/designated-topics/](docs/concepts/designated-topics/README.md).
  The opt-in `post-agents-wiki-sync` step keeps these pointers consistent and the
  per-topic Current State pages fresh.

## Non-Negotiable Rules

- Orchestration transition rules live only in
  [orchestration-decisions/](orchestration-decisions/README.md). Hosts collect
  typed facts and apply returned decisions; do not duplicate rules in the
  monolith, Task Server, or engine adapters. Follow the
  [decision-library contract](docs/system/contracts/orchestration-decisions.md)
  and keep `TransitionDecisionBoundaryTests` and `MonolithDecisionBoundaryTests`
  green. Background deciders submit facts through `AiOperatorDecisionGateway`;
  the per-transition switch (default `Monolith`) selects whether the monolith
  or the Orchestrator Engine decides (AGT-3060).
- UI work obeys the Studio design rules in
  [docs/quality/design/studio-design-rules.md](./docs/quality/design/studio-design-rules.md),
  owned by the Design team member. Hard rules block through `npm run lint`;
  soft rules are review concerns.
- New or touched admin UI also obeys the flat-surface contract and reference
  mockup in
  [docs/operations/admin-design-guideline/index.html](./docs/operations/admin-design-guideline/index.html).
  Apply it incrementally; do not turn a scoped card into a broad restyling pass.
- Work only in the active dev checkout or assigned task worktree. Never edit
  `agent-taskboard-stable/`; stable updates only by the parent
  `update-stable.sh` after a verified dev batch.
- Never directly create, move, edit, delete, or rename anything under
  `agent-taskboard-workspace/projects/**` or
  `agent-taskboard-workspace/.metadata/**`. Use the application API. If the API
  lacks the operation, queue a task instead of bypassing it.
- For task creation, movement, reissue, archive, or triage, read the Task API
  skill first: [.agents/skills/task-api/SKILL.md](.agents/skills/task-api/SKILL.md).
- To operate a Studio installation (watch, accept, batch gate, deploy), read the
  operator skill first: [.agents/skills/operator/SKILL.md](.agents/skills/operator/SKILL.md),
  then the `operator-*` package it names for the command or runbook.
- Do not commit, push, amend, or mutate remotes unless this exact interactive
  task asks for it. Managed task runs leave git ownership to the platform; see
  [docs/operations/git/commit-push-doctrine.md](./docs/operations/git/commit-push-doctrine.md).
- For GitHub repositories, leave files under `.github/workflows/` unchanged.
  The Studio GitHub App lacks workflows permission. Put any needed workflow
  change as a unified diff with a reason under `## Owner step` in the card's
  `results/status.md`.
- Platform-owned commits are remote-durability boundaries: push them
  immediately by default in every managed repository. Keep network work off
  the run path, retry failures with bounded backoff, and surface final failures
  as typed operator-feed events rather than treating a local commit as durable.
- Follow the canonical contribution and style guide linked above. Its language
  policy applies to UI strings, backend errors shown to the UI, prompts,
  comments, docs, commits, and PR text. Do not introduce em dashes.
- In test fixtures, build fake credential-shaped values at runtime. Never write
  provider-shaped key literals into source files or commits.
- When adding a document under `docs/`, add one row to
  [docs/start/README.md](docs/start/README.md) in the same change.
- CLI crashes, run-outcome classification, retries, or orchestrator
  drive-to-conclusion: read
  [docs/concepts/orchestrator-drive-to-conclusion.html](docs/concepts/orchestrator-drive-to-conclusion.html)
  before changing that logic, and maintain it after. Append each incident to
  its case log (date, slug, what crashed, which terminal it reached).
- A repeatedly busy orphan worktree is a bounded drive-to-conclusion failure:
  after five preparation attempts, escalate it with a visible
  `worktree-blocked` gate item containing the busy path, and pause retries.
  Repeated `pick-reverted-no-run` notices remain rate-limited per task.
- Agent shell policy: default to bash/sh, prefer existing `.sh` scripts, and
  avoid PowerShell-specific file creation.

## Domain Maps

| Area | Read first | Owns |
|---|---|---|
| Orchestration decisions | [docs/system/contracts/orchestration-decisions.md](./docs/system/contracts/orchestration-decisions.md) | Pure transition rules in [orchestration-decisions/](./orchestration-decisions/README.md), typed facts and actions, authority floors, and the transition-rule architecture guard. |
| Runner | [docs/system/domains/runner.md](./docs/system/domains/runner.md) | Pickup, CLI run loop, outcome policy, supervisor loops, and the standalone remote runner (`runner/`, [runbook](./docs/operations/setup/linux-runner-host.md)). |
| Pipeline | [docs/system/domains/pipeline.md](./docs/system/domains/pipeline.md) | Pre/core/post steps, pipeline history, step contracts, and the review/aspect evidence contract (branch diff + `results/` inventory + card mode; when "deliverables missing" is legitimate). |
| Review | [docs/system/domains/review.md](./docs/system/domains/review.md) | Remote Review material, merge-base diff budgets, semantic verdict citations, grading, and acceptance-rail behavior. |
| Model routing | [docs/system/domains/model-routing-policy.md](./docs/system/domains/model-routing-policy.md) | Canonical model and thinking-level tiers, weighted selection, correctness floors, benchmark evidence, and quota handling. |
| Tasks | [docs/system/domains/tasks.md](./docs/system/domains/tasks.md) | Job folders, lane states, API mutations, task access, Dossier links and archive-inclusive history, and the project onboarding and central-store contract. |
| Frontend | [docs/system/domains/frontend.md](./docs/system/domains/frontend.md) | Angular surfaces, design system, Playwright proof. |
| Style guides | [docs/quality/README.md](./docs/quality/README.md) | Technology-aware Angular and .NET guidance selected into coding prompts; incorporates the hard design baseline. |
| Design rules | [docs/quality/design/studio-design-rules.md](./docs/quality/design/studio-design-rules.md) | Every Studio design rule with id, kind and check; hard rules are blocking lints, soft rules go to visual review. |
| CLI | [docs/system/domains/cli.md](./docs/system/domains/cli.md) | Claude, Codex, Copilot, Gemini drivers and quota probes. |
| ADRs | [docs/system/architecture/decisions/adr-archive.md](./docs/system/architecture/decisions/adr-archive.md) | Load-bearing decisions and deliberate non-goals. |
| Skills | [.agents/skills/README.md](.agents/skills/README.md) | Portable specialist workflows. |

## Product Boundaries

- Default task execution is sequential within one project.
- Parallelism across projects is in scope.
- Opt-in intra-project parallelism exists only through orchestrator-gated
  `maxParallelism`, isolated worktrees, and pipeline-owned git steps
  ([ADR-0052](docs/concepts/parallel-task-execution.md)).
- Do not add workflow engines, per-task workspaces, unbounded fan-out, or a
  design where the run agent manages git.
- The Companion App is reference code only. Do not extend it or advertise it as
  current product capability.

## Runtime And Stable

- Use `scripts/agent-check.sh frontend-e2e <paths>` for focused Playwright
  specs in a task worktree. It wraps the existing `npm run e2e` script, which
  publishes the backend and builds the frontend once on the runner, then
  serves those assets on isolated ports. Reuse the prebuilt assets for focused
  specs; do not start `ng serve` or `dotnet run` for routine Playwright checks.
- Dev backend port 5030 is offline by default. Agents may bring it up only via a
  Playwright spec from stable that uses
  [frontend/e2e/fixtures/dev-backend.ts](frontend/e2e/fixtures/dev-backend.ts).
- Do not start dev backend from a supervisor session, auto-mode loop, background
  watcher, or routine shell command.
- Stable is the supervisor seat. Never update stable mid-run. After a stable
  restart, verify runner mode and retry the resume path until the intended mode
  is visible.
- Backend lifecycle scripts are shell scripts. Prefer repo scripts such as
  [api.sh](api.sh) over ad-hoc process control.

## Verification

- Use [`scripts/agent-check.sh`](scripts/agent-check.sh) for builds, focused
  tests, guards, and lint while working. Run it once in the foreground and
  use the summary it returns. Read its full log only if the finished summary
  leaves a specific failure unresolved. Never poll build or test logs.
- Run `scripts/agent-check.sh build` for the solution build,
  `scripts/agent-check.sh test <class-or-filter> --project <alias>` for a
  focused .NET check, and `scripts/agent-check.sh guards` for all .NET guard
  checks. Run `scripts/agent-check.sh test --help` for project aliases.
  Omit `--project` to search all review-plan test projects. `backend` names
  every backend test project; once backend.Tests is split into area projects
  (see [backend test projects](docs/operations/testing/backend-test-projects.md)),
  `backend-<area>` names one of them.
- Run `scripts/agent-check.sh verify --base <ref> --test <project> <class>` as
  the self-check before delivery. When every changed path is a file in
  `frontend/` or `docs/` or Markdown in the repository root, and no .NET
  project takes it as an input, it runs only the guard classes that
  [`backend.Tests/Architecture/agent-check-guard-readers.json`](backend.Tests/Architecture/agent-check-guard-readers.json)
  records as readers of these places, plus each `--test` class. It builds only
  the projects these tests need, or nothing. Any other path and `--full` run
  every guard. Both lints always run. The receipt names the scope and its
  reason ([which tests are guards](docs/areas/gates-and-review/guide.md#which-tests-are-guards)).
- Use `scripts/agent-check.sh frontend-lint` for frontend lint,
  `scripts/agent-check.sh frontend-specs <paths>` for Angular unit specs, and
  `scripts/agent-check.sh frontend-e2e <paths>` for focused Playwright specs.
  Give frontend paths relative to `frontend/`. The wrapper also exposes
  `release-build`, `frontend-build`, `docs`, and `self-test`.
- The wrapper applies a timeout based on the check and host load, and
  overlapping identical checks in the same attempt share a result.
- Under Codex, run every command that may take longer than 30 seconds in one
  `exec` tool script. Keep the `write_stdin` loop inside that script so the model
  receives control when the command finishes. Give the shell command its own
  timeout shorter than the script's yield and print only the output tail. Allow
  for the wrapper's load-adjusted timeout up to the tool's limit.

  ```js
  // @exec: {"yield_time_ms": 1800000}
  let r = await tools.exec_command({cmd: "timeout 1500 scripts/agent-check.sh test TransitionDecisionBoundaryTests --project backend", yield_time_ms: 1000});
  let out = r.output;
  while (r.exit_code == null) {
    r = await tools.write_stdin({session_id: r.session_id, chars: "", yield_time_ms: 60000});
    out += r.output;
  }
  text(out.slice(-6000));
  text(`Exit code: ${r.exit_code}`);
  ```

- Under Claude Code, run the command in the foreground in one Bash call and set
  its `timeout` to fit the command. Claude Code 2.1.327 defaults to 120,000 ms with
  a 600,000 ms maximum by default. For longer commands the host can raise the
  maximum with `BASH_MAX_TIMEOUT_MS`.
- Keep waits in the original tool call. Separate `sleep`, `wait`, empty
  `write_stdin`, and repeated status calls resend the conversation.
- Detached coding workers delay repeated read-only Bash status commands through the status command guard.
- Regression reports need data first: reproduce, measure, find the test gap,
  write the failing regression test, fix, then repeat the original measurement.
- Prompt changes under `prompts/runtime/` are CLI behavior changes. Run the
  matching live probe, such as the `@billable` hello-world spec, or state why it
  could not be run.
- Visual or behavioral frontend changes require relevant Playwright coverage and
  screenshots. Persist review screenshots under the task `results/` folder when
  they must survive `test-results/` cleanup.
- Pure documentation-only changes do not need builds or Playwright. Verify the
  navigation, link targets, and diff.

## Finish Criteria

- Keep changes scoped to the task.
- Update docs and ADRs only when the change affects product direction, public
  behavior, architecture, CLI contracts, filesystem contracts, or agent workflow.
- ADRs are for load-bearing decisions and deliberate non-goals, not changelog
  entries or bug-fix notes.
- Report changed files and verification. If no documentation update is needed
  for a code change, say so briefly.
