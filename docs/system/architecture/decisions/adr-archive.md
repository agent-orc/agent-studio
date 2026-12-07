# Architecture Decisions

Only structural, load-bearing decisions land here. The bar is high: a decision belongs in this file when a future contributor would re-derive it the wrong way without it, or when there is a non-obvious thing the project deliberately does **not** do. Bug fixes, policy tweaks, defensive hardening, and individual feature choices stay in commits and code comments. If an entry reads like a changelog line, it is too small for this file.

Rough sizing test: an ADR captures a product or architecture *boundary* (sequential per project, deterministic orchestrator, four interaction modes), not a *fix* (re-issue policy details, capture-failure diagnostics, save-race guard). When a later decision changes a load-bearing one, supersede the old entry rather than deleting it.

Each entry uses the same shape:

```markdown
## ADR-NNNN - Title (YYYY-MM-DD)

**Decision.** One sentence.

**Context.** Why the question came up.

**Non-goals.** What this decision rules out, especially patterns that look attractive but are off the table.

**Reasoning style.** The lens future agents should reuse for similar questions.

**Implementation pointers.** Files / functions / commits that carry the decision today.

**Status.** Accepted | Superseded by ADR-MMMM | Deprecated.
```

Numbering is monotonic. Never reuse a number; never silently delete history.

---

## ADR-0001 - Sequential per-project, parallel across projects (2026-04-15)

**Status.** Superseded by [ADR-0052](#adr-0052---intra-project-parallelism-is-now-an-opt-in-orchestrator-gated-capability-2026-05-31) for current coding-task parallelism. This entry remains as historical context for why the product started with a serial default.

**Decision.** A single coding task runs per project at a time. Different watched projects run independently and may execute concurrently. No intra-project parallelism, no worktrees, no branch-per-task.

**Context.** Modern coding agents can run for hours, but multi-agent fan-out inside one project produces conflicts that cost more than the parallel speed-up wins back. The product is a workbench for keeping one project moving, scaled across many projects.

**Non-goals.**
- Worktrees, sandbox-per-task, or any setup that triplicates I/O for sequential work.
- Workflow engines and multi-step orchestration on top of the queue.
- Branch creation, switching, merging, or worktree management by the app.
- Letting two coding agents edit one project at the same time.

**Reasoning style.** Hard product boundary, not a defaulted setting. Any feature request that implies intra-project parallelism is surfaced to the user before implementing.

**Implementation pointers.** Historical pointers were [README.md](../../../../README.md), [ROADMAP.md](../../../../ROADMAP.md), and [AGENTS.md](../../../../AGENTS.md). Current implementation guidance is ADR-0052 plus the Product Goal / Hard Boundaries sections that now describe sequential-by-default, opt-in parallel slots.

**Status.** Accepted.

---

## ADR-0002 - Deterministic orchestration over prompt trust (2026-05-02)

**Decision.** The orchestrator parses CLI output for typed signals (`[[TASK_DONE]]`, `[[TASK_BLOCKED:<reason>]]`, `[[TASK_NEEDS_INPUT:<reason>]]`, `[[TASK_NOOP]]`), applies a deterministic post-run policy, and speaks for itself in the activity log when it makes a decision. Prompt wording remains useful, but is not the load-bearing layer.

**Context.** A session-loss recovery run silently no-op'd a user follow-up and replied "task done" in 4.6 s. The orchestrator accepted that report. The user surfaced the failure and asked for the steering layer to live in code, not in the prompt.

**Non-goals.**
- Building behavior that relies on the agent obeying soft instructions in a prompt template.
- Hiding orchestrator decisions in backend logs only; the chat must surface them.
- Adding an LLM call to classify outcomes when a hardcoded sentinel can.

**Reasoning style.** Pure-function libraries with their own test matrix per concern: parser, policy, meta channel. Heuristics are allowed only as a fallback and must announce themselves with a meta message so the user sees when the deterministic contract did not match.

**Implementation pointers.** [backend/Services/Runner/AgentOutcomeAnalyzer.cs](../../../backend/Services/Runner/AgentOutcomeAnalyzer.cs); [backend/Services/Runner/RunOutcomePolicy.cs](../../../backend/Services/Runner/RunOutcomePolicy.cs); [backend/Services/Runner/OrchestratorChatLog.cs](../../../backend/Services/Runner/OrchestratorChatLog.cs); [docs/system/contracts/agent-task.md](../../contracts/agent-task.md) "Output Contract"; [README.md](../../../../README.md) "Deterministic orchestration over prompt trust".

**Status.** Accepted.

---

## ADR-0003 - Four follow-up interaction modes; Extend writes a prompt-N.md timeline (2026-05-02)

**Decision.** `ContinueJobRequest.Mode` is a typed string with four values: `continue`, `steer`, `extend`, `newTask`. Each value selects a prompt frame in `RunPlanner.BuildContinuePrompt`. Extend mode also writes a new `prompt-N.md` (1-based) into the same job folder; the original `prompt.md` is never overwritten. The Task Description pane renders the timeline blog-style.

**Task-detail UI amendment (2026-07-13).** The four modes remain backend and API contracts for orchestrator and other non-UI callers. The task-detail Activity composer intentionally exposes only a message input and Send. It always submits `continue`, inherits the open task and its configured execution settings, and performs pause-then-send when the task is running. The removed mode, model, reasoning, permission, and context controls are not relocated elsewhere inside task chat.

**Context.** The user's actual workflow is a living chat session: continue, course-correct, extend the task, or open a new sub-task without losing context. Treating every follow-up as a generic next message produced "I'll wait for your request" no-ops on extensions. A single mode value carries the user's intent through the whole run.

**Non-goals.**
- Spawning a new job folder per extension. Same folder, blog-style timeline.
- Editing `prompt.md` in place when the user extends. Extensions are append-only.
- Removing the typed mode contract from backend, orchestrator, or other non-UI callers. The task-detail UI amendment changes only that composer.

**Reasoning style.** UX state is backend state too: the mode is a typed wire field, not a frontend-only flag. Extensions are evidence on disk, not just turns in a chat buffer, so any restart, log inspection, or Haiku summary can read the full timeline.

**Implementation pointers.** [backend/Shared/Models/CliModels.cs](../../../backend/Shared/Models/CliModels.cs) (`ContinueModes`); [backend/Shared/Models/TaskDetail.cs](../../../backend/Shared/Models/TaskDetail.cs) (`TaskPromptHistoryEntry`); [backend/Features/Runner/RunPlanner.cs](../../../backend/Features/Runner/RunPlanner.cs) `BuildContinuePrompt`; [backend/Features/Runner/TaskRunnerService.cs](../../../backend/Features/Runner/TaskRunnerService.cs) prompt-history append; [frontend/src/app/features/task-detail/task-detail.ts](../../../frontend/src/app/features/task-detail/task-detail.ts) (task-chat Continue and pause-then-send flow); [frontend/src/app/features/task-detail/components/protocol-pane/protocol-pane/protocol-pane.component.html](../../../frontend/src/app/features/task-detail/components/protocol-pane/protocol-pane/protocol-pane.component.html) (message-only composer); [frontend/src/app/features/task-detail/components/prompt-pane/prompt-pane.component.html](../../../frontend/src/app/features/task-detail/components/prompt-pane/prompt-pane.component.html) (history block).

**Status.** Accepted.

---

## ADR-0004 - Behavioral changes need a live probe (2026-05-02)

**Decision.** Any change to a file under `prompts/runtime/` or to a code path that determines what the CLI actually does (driver flags, output parser, post-run policy) is a behavioral change against the agent, not a textual change. Unit tests on rendered string content or pure-function inputs are necessary but not sufficient. Before claiming such a change is safe, run the `@billable` `claude-hello-world.spec.ts` (or the per-CLI equivalent) end-to-end and confirm the agent produces real work. Structural unit-test guards (e.g. "user task header appears before run-context header") sit alongside the live probe; they prevent silent regressions of the structural property but do not replace the probe.

**Context.** Two production-breaking regressions slipped through pure-function tests in this conversation: a session-capture loop and a prompt-restructure that made every Claude run exit in 3 s with "I'll wait for your request". Both passed unit tests because the tests verified template strings and planner outputs, not Claude's behavior on the resulting prompt. The user surfaced both as "tasks aren't being processed" and asked why tests didn't catch it.

**Non-goals.**
- Hand-waving the test gap as "integration is hard". The `@billable` probe exists, costs one Haiku call (~10 s), and is the ground truth.
- Shipping prompt-template edits without verification because "it should work". If the probe cannot be run in the current session, say so explicitly; do not silently ship.
- Moving every behavioral concern into Playwright. Pure-function tests stay; they pin the structural shape so the live probe only has to verify the wiring.

**Reasoning style.** Two-layer regression always has two layers of fix: a structural guard and a behavioral probe. Pure-function tests pin properties (order of content, planner decisions, sentinel parsing); the live probe is the only thing that proves the resulting prompt actually drives the CLI.

**Implementation pointers.** [AGENTS.md](../../../../AGENTS.md) "Prompt-template changes: live probe required"; [frontend/e2e/claude-hello-world.spec.ts](../../../frontend/e2e/claude-hello-world.spec.ts); structural assertions in [backend.Tests/Agents/TaskRunnerPromptTests.cs](../../../../backend.Tests/Agents/TaskRunnerPromptTests.cs).

**Status.** Accepted.

---

## ADR-0005 - Portable skills use a central library plus project lookup contract (2026-05-02)

**Decision.** Skills are stored and managed as portable workspace knowledge in agent-orchestrator, while each watched project exposes a README or agent-instruction lookup section so direct CLI sessions can discover the same skills.

**Context.** The user wants the orchestrator to be the main work surface, but also wants to move into direct Codex, Claude Code, Copilot, Gemini, or VS Code sessions without losing the reusable specialist workflows built up in the task processor. A skill system that only works during managed taskboard runs would create two disconnected worlds.

**Non-goals.**
- Making core orchestration depend on probabilistic skill activation.
- Storing the canonical skill source separately per CLI.
- Assuming every CLI has the same native skill mechanism.
- Requiring users to remember skill paths manually when working in a child project.

**Reasoning style.** Separate ownership from reach. The task processor owns the canonical skill library and deterministic attachment during managed runs. Watched projects own a small lookup contract that makes those skills visible to direct CLI sessions. Native CLI exports are adapters, not the source of truth.

**Implementation pointers.** [docs/concepts/skills-architecture.md](../../../concepts/skills-architecture.md); [README.md](../../../../README.md) "Portable skills, not CLI-local silos"; [AGENTS.md](../../../../AGENTS.md) "Portable Skills"; existing proto-skill files in [docs/system/cli/skills/](../../cli/skills); legacy project-level readiness service at [backend/Services/SkillReadinessService.cs](../../../backend/Services/SkillReadinessService.cs) and [backend/Endpoints/SkillReadinessEndpoints.cs](../../../backend/Endpoints/SkillReadinessEndpoints.cs). The project-facing skill guidance now belongs in the wiki-backed documentation flow, not in an Agent Docs readiness button.

**Status.** Accepted.

---

## ADR-0006 - Orchestrator runs as a separate CLI process with its own model and feed (2026-05-02)

**Decision.** When the orchestrator needs to make a decision on the user's behalf (today: an agent emits `[[TASK_NEEDS_INPUT]]` while the runner is in auto mode), it spawns the configured Claude CLI in one-shot JSON mode (`--output-format json`), captures the result text plus token usage, and writes the decision to a per-project `orchestrator.jsonl` log. The orchestrator's model is a per-project setting, default `claude-haiku-4-5`. It does **not** share a session with the active task agent and does **not** use Anthropic's HTTP API directly.

**Context.** The orchestrator started as a passive parser of CLI output. Auto-mode workflows expose situations where it must actively decide (which follow-up to send when the agent asks a question, whether the user's queued draft is still consistent, whether to override a stale plan). The user wants those decisions to be visible (their own feed with token counts), cost-visible by default, tunable (model is per-project), and overridable (the user can intervene on any decision and the override flows through the existing Continue path). The product also commits to "use what you already pay for" - subscriptions, not API keys - so the orchestrator must not introduce a new billing surface.

**Non-goals.**
- Calling Anthropic's HTTP API directly. The product's billing model is CLI subscriptions (Pro / Max / Team / Enterprise); a hidden API path would create real dollar cost where the user expects zero, and would require an API key the user does not need to provide today.
- Sharing a session with the active task agent. Every orchestrator decision is a clean one-shot call so its context is exactly the situation it is asked to judge - no leakage from prior task turns, no risk of the agent seeing orchestrator reasoning as user input.
- A long-lived orchestrator process. Each decision is a fresh CLI invocation; prompt caching at the Anthropic side handles repeated framing without us managing a daemon.
- Treating the orchestrator's theoretical API cost as a bill. The cost number in the UI is a comparison metric only; the disclaimer in [TokenSummary](../../../backend/Services/Runner/TokenSummary.cs) is load-bearing copy and must stay.
- Auto-firing orchestrator decisions on manual-mode projects. The trigger is explicitly gated on `auto-continuous` / `auto-single`. Manual mode keeps the question with the user. See [ProjectRunner.IsAutoMode](../../../backend/Services/Runner/ProjectRunner.cs).

**Reasoning style.** Treat orchestrator activity as first-class evidence on disk. The orchestrator log (`<watchPath>/.orchestrator/orchestrator.jsonl`) is the single source of truth: decisions, watchdog actions, queued follow-ups, and user overrides all land there with kind / topic / token usage / optional reasoning. Pure functions wherever possible (`TokenPricing`, `Watchdog.DecideState`, `RunOutcomePolicy.Decide`); the runner applies the side-effects. The frontend renders the same evidence the same way for everyone (orchestrator feed, project detail, token-summary block) so the user trusts what they see.

**Implementation pointers.** [backend/Services/Runner/OrchestratorRunner.cs](../../../backend/Services/Runner/OrchestratorRunner.cs) (the one-shot CLI invoker), [backend/Services/Runner/OrchestratorLog.cs](../../../backend/Services/Runner/OrchestratorLog.cs), [backend/Services/Runner/TokenPricing.cs](../../../backend/Services/Runner/TokenPricing.cs), [backend/Services/Runner/TokenSummary.cs](../../../backend/Services/Runner/TokenSummary.cs); the auto-mode hook in [ProjectRunner.OnCliFinishedAsync](../../../backend/Services/Runner/ProjectRunner.cs); the override endpoint in [RunnerEndpoints.cs](../../../backend/Endpoints/RunnerEndpoints.cs); the per-project model setting in [ProjectSettings.OrchestratorModel](../../../backend/Models/JobModels.cs); [frontend/src/app/components/orchestrator-feed.ts](../../../frontend/src/app/components/orchestrator-feed.ts), [frontend/src/app/components/project-detail.ts](../../../frontend/src/app/components/project-detail.ts), [frontend/src/app/components/token-summary-block.ts](../../../frontend/src/app/components/token-summary-block.ts).

**Status.** Superseded in part by ADR-0007: the "no long-lived process" non-goal is overturned. The session-id is now persisted per project and decisions resume the session via `claude -r`. The "no Anthropic API direct path" non-goal is still in force.

---

## ADR-0007 - Per-project long-lived orchestrator session for warm context (2026-05-02)

**Decision.** Each watched project owns one Claude session that is booted on app start and reused for every later orchestrator decision via `claude -r <sessionId>`. The session id, boot prompt preview, boot reply preview, and cumulative token totals are persisted at `<watchPath>/.orchestrator/orchestrator-session.json`. The session id and what was loaded on boot are inspectable in the UI; the user can also resume the session in their own terminal via the displayed `claude -r <id>` command.

**Context.** ADR-0006 ruled out a long-lived orchestrator process to keep things simple, on the assumption that prompt caching at the Anthropic side would handle repeated framing. In practice that left every decision as an opaque one-shot call: no warm project context, no inspectable "what does the orchestrator know about us", and token usage that piled up without being attributable to one running ledger. The user said it directly: *"ich hätte gerne irgendwie sowas wie: 'Was hast du alles gelesen? Wie wurdest du initialisiert?' Also soll nicht einfach nur im luftleeren Raum da sein. Am liebsten hätte ich glaube ich eine langlebige CLI Session, damit ich mich mit dem Ding wohlfühle."*

**Non-goals.**
- Calling Anthropic's HTTP API directly. Subscriptions still bill the work; ADR-0006's primary non-goal stays.
- A long-lived orchestrator *process*. We invoke `claude -p ... -r <id>` per decision and let the process exit; the session lives on Anthropic's side, not ours. This keeps the runtime stateless and the failure mode visible (one process per decision, exits cleanly).
- Sharing one session across projects. Each project's orchestrator has its own session so context does not leak; per ADR-0006 the orchestrator's model is also per-project.
- Hiding the boot. Boot prompt + reply + session id are surfaced verbatim in the project detail panel so the user can audit what the orchestrator was told and what it acknowledged.
- Eager re-boot on every backend restart. The persisted session id is reused; we only re-boot when no session is on disk, or when a resume call returns a "session not found" style error (we then drop the stale id and fall back to a one-shot for that decision).

**Reasoning style.** Trust + transparency over runtime cleverness. The session-on-disk model fits the same pattern as job session UUIDs (ADR-0003 chain): write what the CLI gave us, resume by id, fall back to a fresh boot when the id is stale. Keep the boot small (project README/AGENTS/ROADMAP truncated, recent log entries) so even on Opus the boot is a few cents at most.

**Implementation pointers.** [backend/Services/Runner/OrchestratorSession.cs](../../../backend/Services/Runner/OrchestratorSession.cs) (record + store + AccumulateUsage); [backend/Services/Runner/OrchestratorRunner.cs](../../../backend/Services/Runner/OrchestratorRunner.cs) (`DecideAsync` for boot, `ResumeAsync` for follow-ups, `CapturedSessionId` on the result); [backend/Services/Runner/ProjectRunner.cs](../../../backend/Services/Runner/ProjectRunner.cs) (`BootOrchestratorSessionAsync`, the resume path in the auto-mode NeedsInput hook, stale-session fallback); boot kicked off at app start by [TaskRunnerService.ExecuteAsync](../../../backend/Services/TaskRunnerService.cs); read endpoint `/api/runner/{name}/orchestrator-session` in [RunnerEndpoints.cs](../../../backend/Endpoints/RunnerEndpoints.cs); UI in [frontend/src/app/components/project-detail.ts](../../../frontend/src/app/components/project-detail.ts) "Orchestrator session" group.

**Status.** Accepted.

---

## ADR-0008 - Auto-loop circuit breaker for orchestrator-answered NEEDS_INPUT (2026-05-02)

**Decision.** When the project runner is in an auto mode and the active agent emits `[[TASK_NEEDS_INPUT:...]]`, the orchestrator answers on the user's behalf and re-issues the work as a Continue. The loop is bounded per job by `StuckLoopBudget` - by default `MaxIterations = 5` and `MaxOrchestratorTokens = 200_000` (configurable via `StuckLoop:*` in appsettings). When either ceiling is hit the loop stops, the chat receives a `[circuit-breaker]` orchestrator meta line, and the question enters the bounded `steer-pending` recovery described by the 2026-07-11 amendment below. Loop state is per-job, in memory, reset on any non-NeedsInput outcome (Done/Blocked/etc.).

**Amendment (2026-07-11, AGT-2071).** Leaving the question for the user no longer permits an unbounded wait. An unattended auto-mode steer records a durable `steer-pending` start time. After `Runner:SteerTimeout:TimeoutSeconds` (default 120 seconds), an answer that is unambiguous from task and branch context is queued as a Continue; otherwise the card routes to the normal blocked escalation. This preserves the loop budget while closing the five-hour AGT-2062/2067/2068 deadlock class.

**Context.** The user's product goal is "I drop a problem in and the system works on it stably until it's done, even when the agent has questions along the way." None of the four CLIs we drive (Claude Code, Codex, GitHub Copilot, Gemini) and none of the agentic loops we surveyed (aider, opencode) auto-answer the model's questions on the user's behalf - they all surface the question and stop. This product is deliberately different on that axis: in auto mode the orchestrator IS the user. That choice is only safe if the loop is bounded; without it a stuck conversation could spend the entire CLI subscription quota on a question the agent and the orchestrator cannot resolve together.

**Non-goals.**
- Token budget on the *agent's* run. The watchdog bounds wall-clock silence; iteration counts here are about how many *orchestrator* decisions are spent on one job, not how long the agent runs per turn.
- Persisting loop state across backend restart. A restart is itself a recovery boundary; the user can decide whether to resume the loop manually after one. (Persistence would require a sidecar file and the failure modes - stale counts on restart, contention with pending-intent.json - aren't worth the wins yet.)
- Hiding the loop. The kanban card shows an `auto-loop N/M` pill that turns amber at 80% of the iteration cap, the chat carries the orchestrator's per-decision meta line ("loop 2/5: ..."), and the orchestrator log records both the decision and the eventual circuit-break event.
- Restarting the spent orchestrator decision loop after circuit-break. Slice B may still supply one deterministic context-derived answer or escalate after its timeout, but it does not reset the loop budget or launch another unbounded decision cycle.

**Reasoning style.** Reference the closest OSS analogues for default sizing, then write the rule down so reviewers can argue with it. aider ships `max_reflections = 3` for its retry-after-output-didn't-satisfy loop ([base_coder.py](https://github.com/Aider-AI/aider/blob/main/aider/coders/base_coder.py)). The Claude Code Agent SDK's canonical "circuit breaker" example uses `max_turns = 30` for a different problem (one agent's tool-use round trips, not orchestrator decisions on top of an agent). Our 5/200k pair is in the same shape: generous enough for a normal multi-turn back-and-forth, tight enough that a stuck loop stops at a few cents of Opus spend. Cache-read tokens are excluded from the budget because subscription quota does not bill them.

**Implementation pointers.** [backend/Services/Runner/StuckLoopGuard.cs](../../../backend/Services/Runner/StuckLoopGuard.cs) (pure-function `Empty` / `Next` / `Decide` / `FormatBreakerMessage`); [backend.Tests/Runner/StuckLoopGuardTests.cs](../../../../backend.Tests/Runner/StuckLoopGuardTests.cs) (8 tests locking the contract); [backend/Services/Runner/ProjectRunner.cs](../../../backend/Services/Runner/ProjectRunner.cs) (`_stuckLoops` per-job counter, gate at the entry of `RunOrchestratorDecisionAsync`, advance after each call, reset in `OnCliFinishedAsync` on non-NeedsInput outcomes); [backend/Services/TaskRunnerService.cs](../../../backend/Services/TaskRunnerService.cs) (`LoadStuckLoopBudget` from `StuckLoop:*`, `GetStuckLoopStateForJob` for the API surface); UI snapshot via `WithRuntime` in [JobEndpointHelpers.cs](../../../backend/Endpoints/Jobs/JobEndpointHelpers.cs) and the `auto-loop N/M` pill in [job-card.ts](../../../frontend/src/app/components/job-card.ts).

**Status.** Accepted.

---

## ADR-0009 - Global orchestrator above per-project orchestrators (2026-05-02)

**Decision.** A singleton "global orchestrator" Claude session is booted at app start in addition to the per-project orchestrators (ADR-0007). The global session knows the watched-project roster and current job-state counts; it exists to answer cross-project questions (which project is starving, what's happening across the board, where should the user look first) and explicitly does NOT reach into any single task's NEEDS_INPUT decision - that stays the per-project orchestrator's job. The session id is persisted at `<TaskRepository>/.runtime/global-orchestrator-session.json`, exposed at `GET /api/runner/global/orchestrator-session`, and shown in the UI as a card at the top of the orchestrator panel.

**Context.** ADR-0007 deliberately kept orchestrator sessions per-project so context never leaks across projects. That works for "what should this single agent do next?" but leaves a gap for the user's cross-project questions ("welche Projekte brauchen jetzt Aufmerksamkeit?"). Without a global view, every cross-project question forces the user to scan all projects manually. A second session, sitting above the per-project ones, fills that gap without violating the per-project isolation: the global session has only roster-level facts, never the contents of a single project's docs.

**Non-goals.**
- Sharing the global session WITH any per-project session. They are independent Claude sessions; the global one cannot peek inside a project session and vice versa. ADR-0007's isolation is preserved.
- Letting the global orchestrator decide on a single agent's NEEDS_INPUT. That stays per-project; the boot prompt explicitly tells the global model to defer there.
- Calling Anthropic's HTTP API directly. Same non-goal as ADR-0006/0007: subscriptions still bill the work.
- A long-lived global *process*. We invoke `claude -p ... -r <id>` per question and let the process exit.
- Replacing the per-project orchestrator. The per-project sessions stay; the global one is additive.

**Reasoning style.** Mirror what already worked for per-project (ADR-0007): persist the session id on disk, reuse on restart, fall back to a fresh boot when the id is stale. Keep the boot prompt small (project roster + per-state job counts) so even on Opus the boot is a few cents. The boundary between "global" and "per-project" is the same boundary the user sees in the UI - one card for the board, one card per project.

**Implementation pointers.** [backend/Services/Runner/GlobalOrchestratorSession.cs](../../../backend/Services/Runner/GlobalOrchestratorSession.cs) (record + store + AccumulateUsage); [backend/Services/Runner/GlobalOrchestratorBootstrap.cs](../../../backend/Services/Runner/GlobalOrchestratorBootstrap.cs) (boot prompt builder + boot flow); kicked off in [TaskRunnerService.ExecuteAsync](../../../backend/Services/TaskRunnerService.cs) right after the per-project boots; read endpoint in [RunnerEndpoints.cs](../../../backend/Endpoints/RunnerEndpoints.cs); UI in [frontend/src/app/components/global-orchestrator-card.ts](../../../frontend/src/app/components/global-orchestrator-card.ts), mounted at the top of [project-detail.ts](../../../frontend/src/app/components/project-detail.ts) and [orchestrator-feed.ts](../../../frontend/src/app/components/orchestrator-feed.ts).

**Status.** Accepted.

---

## ADR-0010 - Deliberate kills surface as 'stopped', not 'failed' (2026-05-03)

**Decision.** Every place that calls `Process.Kill` on a CLI subprocess records a `RunStopReason` (UserStop / FollowupPause / Watchdog / Cancelled) before issuing the kill. `MonitorProcessAsync` feeds `(exitCode, reason)` through the pure `RunStatusClassifier`, which maps any non-`None` reason to the new `status = "stopped"` regardless of exit code. Only natural exits keep the legacy `completed` / `failed` mapping. The frontend treats `stopped` as a calm pill and skips the failure modal.

**Context.** On Windows, `Process.Kill(entireProcessTree:true)` deterministically returns `exitCode = -1`. The legacy classifier was a single inline `exitCode == 0 ? "completed" : "failed"`, so user pauses, the Pause-&-Send choreography (UI calls `/stop` then `/continue`), and the silence watchdog all surfaced in the UI as `"Task execution failed with exit code -1"` modals. The user reported this directly, both for an explicit pause and for the in-flight Pause-&-Send case. The reason field is the only honest signal of "we killed this on purpose"; without it the backend cannot tell its own kill apart from a real CLI crash.

**Non-goals.**
- Letting the watchdog or the host-shutdown cancellation path produce `failed`. Both are deliberate kills and must read as `stopped` so users do not chase phantom crashes.
- Encoding the stop reason in the persisted `RunRecord`. The reason is in-memory state used purely for classification at exit time; what survives on disk is the resulting `status`.
- A separate `cancelled` status alongside `stopped`. Older in-memory `CliExecution` snapshots may still carry the legacy `cancelled` value, and the frontend renders both with the same calm pill, but new code only emits `stopped`.

**Reasoning style.** Same shape as `Watchdog.DecideState` and `RunCompletionPolicy`: extract the rule into a pure helper with its own test matrix so the next contributor cannot quietly re-inline `exitCode == 0 ? completed : failed`. Reason metadata sits next to the kill, never derived afterwards from heuristics on log lines.

**Implementation pointers.** [backend/Services/Runner/RunStatusClassifier.cs](../../../backend/Services/Runner/RunStatusClassifier.cs) (enum + statuses + pure classifier); [backend.Tests/Cross/RunStatusClassifierTests.cs](../../../../backend.Tests/Cross/RunStatusClassifierTests.cs) (matrix); [backend/Services/Cli/CliExecutionServiceBase.cs](../../../backend/Services/Cli/CliExecutionServiceBase.cs) `Stop` + `MonitorProcessAsync`; matching changes in [backend/Services/CopilotCliService.cs](../../../backend/Services/CopilotCliService.cs); watchdog kill in [backend/Services/Runner/ProjectRunner.cs](../../../backend/Services/Runner/ProjectRunner.cs); API hint in [backend/Endpoints/Jobs/JobRunnerEndpoints.cs](../../../backend/Endpoints/Jobs/JobRunnerEndpoints.cs); frontend skip-modal in [frontend/src/app/components/job-detail.ts](../../../frontend/src/app/components/job-detail.ts) `applyExecutionState`; Pause-&-Send sends `reason=followup` in the same file; E2E in [frontend/e2e/stop-no-error-modal.spec.ts](../../../frontend/e2e/stop-no-error-modal.spec.ts).

**Status.** Accepted.


---

## ADR-0011 - CLI-process spawn boundary: prefer the underlying .exe (Claude only for now), tighten test coverage of the runner+watchdog chain (2026-05-03)

**Decision.** Two related changes, scoped narrowly to what we have evidence for:

1. **Claude only:** when the runner builds the `ProcessStartInfo` for Claude, it rewrites `<prefix>\claude.CMD` to the underlying `<prefix>\node_modules\@anthropic-ai\claude-code\bin\claude.exe` via [`ClaudeCliService.ResolveCmdShimToExe`](../../../backend/Services/Cli/ClaudeCliService.cs). The `.exe` is a single Windows PE bundle Anthropic ships; calling it directly removes the implicit `cmd.exe /c "..."` wrap that the `.CMD` invocation triggers. This is a defensible structural simplification and a removed variable for future hang investigations - it is **NOT** a proven fix for the original "agent silent after init" symptom (see Caveat below).
2. **All CLIs:** add an integration-test suite that exercises the runner + watchdog chain. Two test files live side by side:
   - [`CliSpawnIntegrationTests.cs`](../../../../backend.Tests/CliSpawnIntegrationTests.cs): five probes that drive the **live** Claude CLI through `ClaudeCliService.StartAsync`. Gated by `RUN_CLI_INTEGRATION=1`; default `dotnet test` shows them as **explicitly skipped** (xunit `SkippableFact` + `Skip.IfNot`), not silently passed.
   - [`CliWatchdogIntegrationTests.cs`](../../../../backend.Tests/CliWatchdogIntegrationTests.cs): deterministic, zero-quota tests that spawn a `node.exe -e "<script>"` child whose script we control. One script prints a stream-json init frame and stalls forever (the live hang shape); the test asserts the runner stops it cleanly with `RunStopReason.Watchdog` and finalises with `status=stopped`. Another prints five frames and exits, pinning the read-loop's frame-by-frame capture. These run on every default `dotnet test` invocation in well under 2s.

**Caveat (load-bearing).** The original symptom was reproducible only inside the live ASP.NET-hosted backend; it did NOT reproduce in any isolated test - including the `CliSpawnIntegrationTests` matrix that uses the real `ClaudeCliService.StartAsync`. The **`.CMD` hypothesis is not proven**: a `.CMD`-shim invocation with a realistic 8 KB prompt + agent-rules system-prompt-file streams correctly in isolation. The most-likely remaining triggers are (a) some interaction with concurrent `claude.exe` processes already running in the same per-cwd `~/.claude/projects/...` directory, (b) a runtime env-var difference between `dotnet test` and `dotnet run` ASP.NET hosting, or (c) an Anthropic API-side stall that happens to correlate with backend-spawned vs shell-spawned children. We **explicitly leave this open** so the next iteration starts from honest ground.

**Context.** Live runs of `claude.exe` (npm-installed via the `claude.CMD` shim) intermittently emitted their first `system/init` stream-json frame and then went silent until the runner's watchdog killed the process at 124s. Direct shell invocation with the same args worked in 4s. The .NET runner did `Process.Start("claude")` which Windows resolves to `claude.CMD`, which forces a `cmd.exe /c "..."` wrap. We chose the structural cleanup AND the test scaffolding both as a single commit so a future investigator has a baseline regression matrix to extend rather than re-deriving the diagnosis from zero.

The investigation also surfaced a parallel question from the user: "is this a WSL2 vs Windows thing? Should we make WSL2 a requirement?" The answer is no. Node's `process.stdout` block-buffers on pipes on every OS - WSL2 would not fix any buffering hypothesis, and the Windows-specific `.CMD` shim wrapping is solved by addressing it directly. WSL2 as a requirement would force a Linux variant of every CLI (Codex, Gemini, Copilot CLI), lose Windows-native authentication paths (Copilot CLI's Windows TUI), and would not change the underlying mechanics.

**Scope of this change (deliberately narrow).**
- Claude is the only CLI whose `BuildStartInfo` was changed. Codex and Gemini still resolve `GetCliPath()` through `ResolveExecutable()` and accept a `.CMD` path. They were never implicated in the live hang and we have no test evidence that the `.CMD` path harms them. If a similar symptom appears for either, the `ResolveCmdShimToExe` pattern is the obvious next move (Codex's npm shim points at `node.exe + bin/codex.js`, Gemini's at `node.exe + bundle/gemini.js`; the resolver would need to read the shim's `.CMD` text rather than walk a fixed sub-path).
- The base class gained a virtual `SpawnChildAsync` hook + `ChildHandle` abstraction so a future CLI can opt into PTY-based spawning without disturbing the headless pipe path. Today no subclass overrides it.
- The PTY-based spawn override that was briefly added during the investigation was reverted; pseudo-terminals do not co-exist cleanly with `claude -p` (the CLI sees `stdin = TTY` and exits with code 1). The hook is kept for genuinely-interactive CLIs - Copilot's `PtySession` is the existing example.

**Non-goals.**
- Forcing WSL2 / Linux as the runtime. The product targets Windows-native development.
- Running the live `RUN_CLI_INTEGRATION` matrix in default `dotnet test`. They burn real Anthropic quota; CI runs them on a nightly opt-in job, agents run them when investigating spawn issues (`RUN_CLI_INTEGRATION=1 dotnet test --filter CliSpawnIntegrationTests`).
- Mocking the CLI in the live matrix. The whole point of those tests is to drive the live binary so future package updates / Windows patches / CLI version bumps fail loudly. The deterministic coverage of the runner+watchdog chain lives in `CliWatchdogIntegrationTests` instead and uses a fake `node.exe` child.
- Persistent claude-process pooling. Each task run is a fresh process; we accept the spawn cost (~1s) in exchange for clean exit semantics.
- Treating the `ResolveCmdShimToExe` rewrite as a closed root-cause fix. See Caveat. Future work that proves a different trigger may move this rule from "structural cleanup" to "regression workaround" or remove it entirely.

**Reasoning style.** Test what can be tested deterministically, run the live probes opt-in, write down what is unproven so the next reader does not over-trust the fix. The five live probes triangulate observable shapes (`.exe` direct, `.CMD` shim, production code path with realistic prompt, sequential kill+restart). The two deterministic probes pin the runner's stream/stop chain shape using a fake CLI we fully control. Together they catch ~80% of plausible regressions; the missing 20% (live ASP.NET hosting interaction, concurrent-process contention) is what the open caveat is for.

**Implementation pointers.** The original Studio-owned spawn helpers and their
live/fake CLI tests were removed by ADR-0077 after CAR parity was established.
The retained operator guidance is
[`docs/system/cli/skills/cli-claude.md`](../../cli/skills/cli-claude.md).

**Status.** Superseded for card-run process ownership by ADR-0077. The historical
diagnosis remains useful, but CAR now owns the affected spawn mechanics.

---

## ADR-0012 - Existing coding agents are the execution engines, not raw model APIs (2026-05-03)

**Decision.** agent-orchestrator orchestrates existing coding-agent products, primarily CLI or SDK-backed local agents such as Codex, Claude Code, GitHub Copilot, and Gemini, instead of implementing its own API-backed coding-agent runtime. The app owns queues, lifecycle, state movement, protocol generation, review evidence, and cross-CLI fallback. The provider-owned agent owns planning, model/tool loop, editing mechanics, approvals, authentication, model routing, and native IDE or terminal fallback where available.

**Context.** The user wants to keep high-quality coding agents busy and make review easier while using the subscriptions already paid for. Codex and Claude Code are the clearest focus today because they are strong coding agents and have attractive subscription economics. Copilot and Gemini remain supported fallback paths where their CLIs expose enough control. The value of this product is not "another agent loop"; it is the local workbench around existing agents: ordered task queues, deterministic lifecycle boundaries, durable logs, screenshots, protocol summaries, and review handoff.

Recent CLI-integration research reinforces this boundary. OpenAI's Codex clients use a structured App Server protocol over JSON-RPC rather than treating a terminal PTY as the agent API. GitHub's Copilot SDK similarly talks to a Copilot CLI server over JSON-RPC and manages lifecycle from the SDK. VS Code terminal integration is useful for observation and human fallback, but it is not a reliable substitute for a typed agent protocol when the application must classify state, approvals, input requests, and shutdowns.

**Non-goals.**
- Building a custom API-key-billed coding agent loop while the subscription agents remain the primary value path.
- Hiding direct fallback. The user should still be able to drop into Codex, Claude Code, Copilot, Gemini, or a VS Code integration when that is the fastest way to recover or inspect a session.
- Treating PTY automation as the preferred integration layer when a structured protocol, JSONL mode, SDK, or provider session file is available.
- Making one provider permanent. If model economics or provider capabilities shift, the execution-engine boundary can be revisited.

**Reasoning style.** Build the missing workbench, not the agent. Existing coding agents already package a large amount of product engineering: tool approval UX, file editing, prompt/tool policies, auth, session history, model routing, and IDE affordances. agent-orchestrator should spend its complexity budget on the layer those tools do not share: queue utilization, deterministic orchestration, protocol/evidence capture, review ergonomics, and fallback across providers.

**Implementation pointers.** [README.md](../../../../README.md) "Use existing coding agents, not a custom agent runtime"; [ROADMAP.md](../../../../ROADMAP.md) "Product Thesis" and "Hard Boundaries"; CLI contracts in [docs/system/cli/supported-clis.md](../../cli/supported-clis.md); per-CLI adapters in [backend/Services/Cli/](../../../backend/Services/Cli); deterministic orchestration in [backend/Services/Runner/](../../../backend/Services/Runner).

**Status.** Accepted.

---

## ADR-0013 - Typed CliRunEvent adapter contract; phase-aware watchdog; structured channels over PTY (2026-05-03)

**Decision.** The runner ingests a typed event stream from each CLI, not raw byte streams. A new internal contract `CliRunEvent` defines the lifecycle vocabulary every adapter must produce: `RunStarted`, `SessionStarted`, `TurnStarted`, `OutputDelta`, `ToolStarted`, `ToolCompleted`, `Heartbeat`, `TurnCompleted`, `TurnFailed`, `NeedsInput`, `ApprovalRequested`, `ProcessExited`, `Killed`. Each per-CLI driver (Claude / Codex / Copilot / Gemini) is responsible for mapping its native protocol onto this contract:

- **Claude Code:** parse the `--output-format stream-json --verbose` NDJSON frames (system/init, rate_limit_event, assistant, tool_use, tool_result, message_stop) into `CliRunEvent`. The adapter already exists informally in `ClaudeCliService.TransformReadLine` and `OnOutputLine`; the change is to make it produce typed events instead of marker-line strings.
- **Codex:** prefer the **App Server protocol** (JSON-RPC over stdio, schemas at `codex-rs/app-server-protocol`) for new IDE-shape integrations. The current `codex exec --json` JSONL stream is the legacy fallback we keep because it works today; the adapter exposes the same `CliRunEvent` shape from either source so the runner does not care.
- **GitHub Copilot:** prefer the **Copilot SDK** (JSON-RPC against the Copilot CLI server, see `github/copilot-sdk`) where the subscription model permits. The PTY-driven `PtySession` interactive path stays for the human-in-the-loop slash-command probes (`/usage`, `/model`); typed events are produced from screen-scraped state.
- **Gemini:** parse `gemini -p ... -o stream-json` NDJSON the same way as Claude.

The watchdog operates on phase transitions of typed events, not on raw stdout silence. Phases: `Spawning` → `SessionInitializing` → `PromptConsumed` → `TurnInProgress` → `ToolExecuting` → `OutputDelta` → terminal. Each phase has its own silence budget; "no `SessionStarted` within 10 s of spawn" is a different failure mode than "no `OutputDelta` within 60 s of `TurnStarted`" and the orchestrator chat surfaces them differently.

**Context.** A 4-commit investigation (`061b3d9` → `923632e`) made the CLI-spawn boundary safer in concrete ways - direct `claude.exe` invocation, drain-race fix in the read loops, deterministic fake-CLI regression tests, honest ADR-0011 about the unproven root cause. None of those commits found the live "agent silent after init" trigger. Two parallel external code reviews converged on the same diagnosis: the runner is treating CLI output as text-soup when it should be treating it as protocol. A typed adapter layer changes the watchdog's question from "have I seen a stdout byte recently?" to "is the agent in a phase that should be producing events right now?" - and unlike "more PTY", that abstraction has a clear closing condition.

The reference clones at `c:/Projects/agent-taskboard-devspace/cli-source-references/` (cloned during the parallel research thread) confirm the direction:
- `openai-codex/codex-rs/app-server-protocol/`: full JSON-RPC schema for Codex's IDE integration. Event vocabulary maps almost directly onto our `CliRunEvent` shape.
- `github-copilot-sdk/`: SDK protocol with version 3 today; bindings for nodejs, python, dotnet, go, java. The SDK-vs-CLI boundary is exactly the pattern this ADR endorses.
- `anthropics-claude-code/`, `microsoft-vscode-copilot-chat/`, `github-copilot-cli/`: peripheral references; less protocol surface to copy.

**Non-goals.**
- Implementing all four adapters in one commit. The path is incremental: Claude first (because the live hang surfaced there and stream-json is already structured), then Codex (because App Server is the most architecturally sound), then Gemini (parity with Claude), then Copilot (because PTY interaction makes typed events hardest).
- Replacing the existing pipe path before the typed-event path is proven on at least one CLI. ADR-0011's `.CMD → .exe` fix and ADR-0011's drain race fix stay in place as defense-in-depth; this ADR is the next step, not a retroactive deprecation.
- Building Codex's full App Server client. We adopt the protocol's event shape; the transport stays our existing `codex exec --json` for now and migrates when the adapter contract is stable.
- Treating Claude Agent SDK as a path forward. Per ADR-0012, Anthropic's Agent SDK is API-key-based; using it would break the "subscriptions are the budget" boundary. We map the existing `claude -p --output-format stream-json` instead.
- Publishing our `CliRunEvent` shape outside the backend. It is an internal adapter contract, not a public API; renaming events as the contract matures is fine.

**Reasoning style.** Pin the contract first, migrate one CLI to it, prove the watchdog can operate on typed events, then migrate the rest. Each adapter ships with a deterministic fake-CLI regression test (extending the patterns in `CliWatchdogIntegrationTests.cs`) and a live RUN_CLI_INTEGRATION smoke (extending `CliSpawnIntegrationTests.cs`). The phase-aware watchdog tests belong in `WatchdogTests.cs` once the phase enum exists.

**Implementation pointers.** New (not yet written): `backend/Services/Cli/CliRunEvent.cs` (the typed event sum type); `backend/Services/Cli/Adapters/<Cli>EventAdapter.cs` (one per CLI); `backend/Services/Runner/Watchdog.cs` extended with phase logic; `backend.Tests/CliRunEventAdapterTests.cs` (fixture-driven mapping tests, no live process). Existing entry points stay: `CliExecutionServiceBase.StartAsync` keeps its public signature; the read-loop produces typed events via the adapter instead of raw `CliOutputLine`s. Reference clones at `c:/Projects/agent-taskboard-devspace/cli-source-references/`.

**Status.** Accepted as architecture direction. Implementation is staged; the existing pipe-based code path stays in use until each CLI's adapter ships and is proven by tests.

---

## ADR-0014 - Stale-session continuation is a first-class reliability target (2026-05-03)

**Decision.** Continuation after idle, stale, lost, or partially degraded sessions is a product-critical reliability target. Claude Code and Codex are the reference implementations. A resume command accepting a session id is not enough; the resumed run must act on the latest user follow-up, reconcile with job-folder evidence, and produce useful new output, a clear blocker, or a deterministic Recovery hand-off.

**Context.** The user's workflow depends heavily on daily and stale sessions: leave a coding agent alone for an hour or a day, return with a follow-up, and expect the system to continue reliably. Anthropic's [April 23, 2026 Claude Code postmortem](https://www.anthropic.com/engineering/april-23-postmortem) is the canonical external incident. Anthropic traced user-visible quality complaints to harness issues, not model degradation. One issue was specifically stale-session related: a change meant to clear older thinking once after a session had been idle for over an hour kept clearing it on every later turn, making Claude forgetful and repetitive. Their unit tests, end-to-end tests, automated verification, and dogfooding did not catch it because the bug sat at the intersection of context management, prompt caching, extended thinking, and stale sessions.

**Non-goals.**
- Trusting provider session state as the only source of truth. Job-folder evidence remains the recovery substrate: `prompt.md`, `prompt-N.md`, `status.md`, `logs/cli-output.log`, `logs/session-events.jsonl`, and `job.json.sessionChain`.
- Treating all CLIs equally in the next iteration. Claude and Codex define the standard first; Gemini and Copilot follow after the two primary paths are stable.
- Solving stale sessions by always starting fresh. Fresh recovery is the fallback, not the default, because preserving useful provider context is still valuable when it works.
- Building our own API-backed agent loop to avoid provider session bugs. ADR-0012 still stands.

**Reasoning style.** Separate "accepted resume" from "useful continuation". The runner should measure and test both. Accepted resume is a CLI-adapter concern; useful continuation is an orchestrator concern backed by disk evidence and `RunOutcomePolicy`. Live probes are required for provider behavior, but deterministic tests must pin the fallback contract so the same stale id is not retried forever and the user's latest follow-up remains primary during Recovery.

**Implementation pointers.** [ROADMAP.md](../../../../ROADMAP.md) "Stale Session Reliability"; [docs/system/cli/supported-clis.md](../../cli/supported-clis.md) "Session model"; [docs/system/cli/skills/cli-overview.md](../../cli/skills/cli-overview.md) "Stale-session invariants"; [docs/system/cli/skills/cli-claude.md](../../cli/skills/cli-claude.md) "Stale sessions are a harness-quality risk"; [docs/system/cli/skills/cli-codex.md](../../cli/skills/cli-codex.md) "Stale Codex sessions"; existing tests in [backend.Tests/Runner/TaskRunnerPlanTests.cs](../../../../backend.Tests/Runner/TaskRunnerPlanTests.cs), [backend.Tests/Runner/RunOutcomePolicyTests.cs](../../../../backend.Tests/Runner/RunOutcomePolicyTests.cs), and [backend.Tests/Tasks/SessionEventsTests.cs](../../../../backend.Tests/Tasks/SessionEventsTests.cs).

**Status.** Accepted.

---

## ADR-0014 - CLI child stdin is default-deny; pipe only when a payload exists (2026-05-04)

**Decision.** `CliExecutionServiceBase.StartAsync` no longer sets `RedirectStandardInput=true` unconditionally. When the per-CLI subclass returns a non-empty `GetPromptStdinPayload`, we redirect stdin, write the payload, flush, and close - same behaviour as before. When the subclass returns `null` or empty (today's NoOp / probe paths, tomorrow's resume-with-no-followup paths), stdin is **not redirected at all**: the child inherits the parent's already-non-interactive stdin from the ASP.NET host, which is closed-from-the-start, and that closed handle stops the CLI from blocking on a `read(stdin)` call during init.

**Context.** Two empirical findings from research / `cli-orchestration-survey-2026-05.md` and the long-running "agent silent after `system/init`" hang:

1. **claude-code#771 (upstream Anthropic).** The Claude CLI reads stdin during init and blocks on a connected stdin pipe that never delivers EOF in the order Node expects. Python's `subprocess.run(capture_output=True)` works because it sets `stdin=DEVNULL`; Node's documented workaround is `stdio: ['ignore', 'pipe', 'pipe']`. Our .NET equivalent is `RedirectStandardInput=false` (parent's stdin handle is inherited - closed under non-interactive ASP.NET hosting, equivalent to DEVNULL). The race between "child began reading stdin" and ".NET closed the writer end" was reproducible under `dotnet run` + Kestrel but not under `dotnet test`, which is why isolated tests passed while the live backend hung at exactly this seam.
2. **Convergent OSS evidence.** ZENG3LD/gate4agent, aannoo/hcom, awslabs/cli-agent-orchestrator, JeromySt/vscode-copilot-orchestrator, hoangsonww/AI-Agents-Orchestrator, microsoft/copilot-sdk - every cross-CLI orchestrator we surveyed defaults stdin to `'ignore'` / `DEVNULL` and only opens the pipe on a turn that actually has a payload. This is the converged pattern across Rust, TypeScript, Python, and Go orchestrators; it is the contract Anthropic expects and the contract every other CLI tolerates.

**Non-goals.**
- Removing the stdin pipe path entirely. Streaming follow-ups (the bidirectional `--input-format stream-json` mode for Claude continues, App Server / ACP JSON-RPC for Codex / Gemini) need a writable stdin; this ADR pins the *default* behaviour, not the only behaviour.
- Auto-detecting whether the OS will hand the child a NUL stdin. We do not interrogate `Console.IsInputRedirected`; the policy is "unless the subclass asked for stdin redirection, we don't redirect" and the subclass is the source of truth.
- Forcing this on Copilot. Copilot's `CopilotCliService` predates the base class and passes prompts via argv where possible.
- Treating WSL2 as a substitute. See ADR-0015 - claude-code#771 is platform-agnostic; WSL2 does not fix it. The stdin default-deny rule is correct on every platform.

**Reasoning style.** Default-deny matches our `RunPlanner` / `RunOutcomePolicy` aesthetic: the safer behaviour is the default; the unsafe behaviour requires the subclass to opt in. The diagnostic that landed this ADR (`backend.Tests/Agents/CliKestrelHostingRepoTests.cs`) reproduces the hang inside `WebApplicationFactory<Program>` so a future regression cannot ship without a red test.

**Implementation pointers.** [`backend/Services/Cli/CliExecutionServiceBase.cs`](../../../backend/Services/Cli/CliExecutionServiceBase.cs) (`StartAsync` stdin gate); [`backend.Tests/Agents/CliKestrelHostingRepoTests.cs`](../../../../backend.Tests/Agents/CliKestrelHostingRepoTests.cs) (claude-code#771 hosting repro); the long-form research that grounds this decision lives in [`docs/research/cli-orchestration-survey-2026-05.md`](../../research/cli-orchestration-survey-2026-05.md) section "R1. Fix stdin-handling per claude-code#771" and the per-repo NOTES.md files under `c:/Projects/agent-taskboard-devspace/cli-source-references/<repo>/`.

**Status.** Accepted.

---

## ADR-0015 - Windows-native runtime; WSL2 is a documented alternative, not a requirement (2026-05-04)

**Decision.** agent-orchestrator's reference platform is Windows-native (.NET on Windows, claude / codex / gemini / copilot CLIs from their official Windows installers). WSL2 is a fully supported alternative for users who prefer it; CI runs on both Windows and Linux runners. We do **not** require WSL2 to use this product, even though some failure modes are easier to reason about under Linux semantics.

**Context.** A long thread of CLI-spawn hangs raised the legitimate question: "should we just require WSL2 and stop fighting Windows?" The research deliverable `docs/research/wsl2-vs-windows-decision-2026-05.md` (retired 2026-07-19; see [operations/setup/linux-runner-host.md](../../../operations/setup/linux-runner-host.md)) (497 lines) examines this seriously. The split that emerged:

- **Genuinely Windows-specific failure modes:** the npm `.CMD` shim wrapping under `cmd.exe /c "..."` (ADR-0011's mitigation), Win32's coarse parent-handle inheritance via `bInheritHandles=TRUE`, ConPTY / winpty quirks for interactive CLIs, locale defaults of CP1252 vs UTF-8. WSL2 eliminates these.
- **Cross-platform failure modes:** Node's stdout block-buffering on pipes (still present on Linux), Anthropic / OpenAI rate limits and stream-json correctness, claude session-file lock contention in `~/.claude/projects/<encoded-cwd>/`, the prompt-trust-store dialog on first run. WSL2 does not eliminate any of these.
- **The dominant suspect (claude-code#771)** is in the cross-platform set. WSL2 does not fix it; the stdin-default-deny rule (ADR-0014) does, on every platform.

**Non-goals.**
- Forcing WSL2. The user's stated environment is Windows-native. Required-WSL2 onboarding adds 3-6 days per new contributor and breaks IDE workflows (Rider's WSL indexing is slow, the `\\wsl$\...` file-system bridge performs poorly for git-heavy workspaces). The benefit (eliminating Windows-specific suspects) is real but small once ADR-0014 is in.
- Pretending Windows-only is fine. We accept the platform-specific code overhead in `ClaudeCliService.ResolveCmdShimToExe`, `CliExecutionServiceBase.ResolveExecutable`, and any future Windows-only handle-curation P/Invoke. This overhead is documented and tested.
- Splitting into separate Windows-only and Linux-only branches. One source tree, platform-conditional code where required.
- Promising perfect feature parity on macOS. macOS works for development but is not the reference platform.

**Reasoning style.** When two execution environments would solve different subsets of a problem, fix the subset they share first. ADR-0014's stdin default-deny is in the shared subset. Only after that lands and a Windows-specific residual remains do we revisit WSL2; the trigger condition is "ADR-0014 plus env hardening shipped, hang still reproduces on Windows but not on Linux / WSL2 CI". Until that condition fires, WSL2 is a documented alternative, not a required runtime.

**Implementation pointers.** `docs/research/wsl2-vs-windows-decision-2026-05.md` (retired 2026-07-19; see [operations/setup/linux-runner-host.md](../../../operations/setup/linux-runner-host.md)) (the long form with empirical evidence per failure mode); [`backend/Services/Cli/ClaudeCliService.cs::ResolveCmdShimToExe`](../../../backend/Services/Cli/ClaudeCliService.cs) (the existing Windows-specific accommodation, ADR-0011); [`README.md`](../../../../README.md) "Use existing coding agents" (the platform-neutral product framing).

**Status.** Accepted. Re-evaluation trigger: a documented, reproducible hang that survives ADR-0014 + future env hardening on Windows but not on Linux / WSL2 CI.

---

## ADR-0017 - Supervisor as advisory layer above the deterministic orchestrator (2026-05-04)

**Decision.** The supervisor is an *advisory* layer above the orchestrator. It writes typed advisories to a shared per-project log, exposes four pre-emptive primitives (`cancelRun`, `pausePickup`, `forceFail`, `resume`) for the rare emergency, and consults a separate opt-in policy before any action becomes automatic. The orchestrator's deterministic post-run policy (ADR-0002) remains authoritative for routine outcomes.

**Context.** The user identified a missing layer: while the orchestrator decides per-run outcomes after the fact, no continuous external watcher asks "is this run on track right now? is anything stuck? should we intervene?" Building such a layer raises the question of how a higher loop can control a lower one without becoming a parallel orchestrator. The full analysis is in [`docs/research/orchestrator-meta-loop-analysis-2026-05-04.md`](../../research/orchestrator-meta-loop-analysis-2026-05-04.md).

**Non-goals.**
- A second deterministic orchestrator. The supervisor must not duplicate `RunOutcomePolicy`'s post-run decisions.
- Pre-emptive primitives as the default control path. Cooperative signalling (advisory + the orchestrator's existing tick points) is the default; emergency primitives are reserved for clearly broken behaviour.
- Auto-intervention enabled by default. The auto-intervention policy ships off and stays off until the user explicitly turns it on per instance.
- Inside-the-app guarantees about the supervisor itself surviving every backend failure. That role belongs to Layer 3 (the external system review monitor).

**Reasoning style.** Each layer owns its own state. The orchestrator state machine is single-writer; the supervisor records intent and the runner applies the side effect through existing paths (StopJob, SetMode). Feedback loops are blocked by source-tagging every event and filtering supervisor-sourced events out of supervisor input.

**Implementation pointers.** [`backend/Services/Supervisor/SupervisorContract.cs`](../../../backend/Services/Supervisor/SupervisorContract.cs) (typed records and ISupervisor surface); [`backend/Services/Supervisor/ProjectObservationService.cs`](../../../backend/Services/Supervisor/ProjectObservationService.cs) (read-only Observe); [`backend/Services/Supervisor/SupervisorInterventionService.cs`](../../../backend/Services/Supervisor/SupervisorInterventionService.cs) (the four primitives); [`backend/Services/Supervisor/HardHealthCheckHostedService.cs`](../../../backend/Services/Supervisor/HardHealthCheckHostedService.cs) (in-process every 10s, advisory-only); [`backend/Services/Supervisor/SoftReasoningHostedService.cs`](../../../backend/Services/Supervisor/SoftReasoningHostedService.cs) (CLI-driven every 5-10 min, off by default); [`backend/Services/Supervisor/AutoInterventionHostedService.cs`](../../../backend/Services/Supervisor/AutoInterventionHostedService.cs) (gated, off by default); [`scripts/supervisor/system-review.md`](../../../../scripts/supervisor/system-review.md) (Layer 3 stand-alone monitor).

**Status.** Accepted.

---

## ADR-0018 - Companion App via outbound-only relay (2026-05-04)

**Decision.** The mobile companion surface is reachable from a phone over a public relay that the local processor talks to with outbound-only HTTPS. The processor runs a HostedService that ticks every 10 s, pushing a full snapshot and pulling any queued commands in the same call. The phone is a separate Angular PWA that reads the relay's last snapshot and posts commands. Auth is a shared bearer token over TLS in V1; end-to-end encryption with a paired symmetric key is V2. The HostedService is default-off so a fresh checkout never phones home.

**Context.** The user wants a phone surface for pipeline visibility and for answering NEEDS_INPUT decisions while the local processor sits on a private machine without an inbound port. The constraint is hard: nothing on the local box may listen for inbound connections from the public internet. The chosen shape mirrors how every other phone-to-home tool that respects this constraint works (push-pull through a tiny relay), but it had not been built into this project yet.

**Non-goals.**
- A second SignalR hub on the local box, or any other inbound port. The processor's existing `JobHub` stays a localhost-only socket for the desktop UI.
- Persistent state on the relay. The relay is in-memory; a restart drops the snapshot and the next sync repopulates it within one tick. Lossy is fine for a status mirror.
- Live log streaming from the agent CLI through the relay. Only summarised pipeline + token + quota state goes over the wire. Full log evidence stays in the watched task folders where it already lives.
- Multi-user / multi-tenant. One processor, one shared token, one PWA install.
- End-to-end encryption in V1. The relay sees plaintext until the V2 pairing flow lands; the design doc and roadmap call this out so it cannot be forgotten.
- Mid-task push notifications. The PWA polls while open. VAPID-backed Web Push is V2.

**Reasoning style.** Match the existing supervisor model: optional layer, default-off, single-writer through existing services. The companion command dispatcher must not invent a new path into job state; every command kind translates into an existing in-process service call (`TaskRunnerService.ContinueJob`, `JobMutationService.CreateJob`, `TaskRunnerService.StartJob`). The snapshot builder is a pure function over already-served read surfaces (jobs, runner status, token summary, quota report) so it can be unit-tested without I/O. Outbound-only is the architectural property; everything else is replaceable later.

**Implementation pointers.** [`docs/concepts/companion-app-design.md`](../../../concepts/companion-app-design.md) (V1 contract with endpoints and DTO shapes); [`backend/Services/Companion/CompanionSyncService.cs`](../../../backend/Services/Companion/CompanionSyncService.cs) (HostedService tick loop); [`backend/Services/Companion/CompanionSnapshotBuilder.cs`](../../../backend/Services/Companion/CompanionSnapshotBuilder.cs) (pure snapshot folding); [`backend/Services/Companion/CompanionCommandDispatcher.cs`](../../../backend/Services/Companion/CompanionCommandDispatcher.cs) (queued command -> existing service); [`companion/relay/Program.cs`](../../../../companion/relay/Program.cs) (relay minimal API).

**Status.** Accepted.

---

## ADR-0019 - Platform owns the commit boundary (2026-05-04)

**Decision.** The runner is the only entity in the system that runs `git commit`. The CLI agent never commits, never pushes, never branches. Commits land deterministically on the `3-progress -> 4-review` transition through `JobTransitionService.MoveAsync`, are gated by a per-project `AutoCommit` setting, use a Haiku-rendered Conventional Commit message from [`prompts/runtime/commit-message.md`](../../../../prompts/runtime/commit-message.md), and stamp the resulting SHA onto `JobInfo.Commit`. Push is the runner's job too; today it is a known gap, deliberately tracked rather than delegated to the CLI.

**Amendment (2026-08-10).** The platform, not only task transitions, owns Git
history for its own repository mutations. A backend service that changes a
tracked project file must either use a non-versioned ignored runtime sidecar or
write through `ManagedRepositoryMutationService`. That boundary commits the
declared paths immediately, restores them to `HEAD` on commit failure, and
queues the exact SHA for background push. Task-run output still commits only at
the runner lifecycle boundary, and worker CLIs and LLM supervisors still never
own Git history. This amendment closes the discovery-scan incident where
automatic Dossier keys dirtied the integration checkout and caused accepted
task integrations to refuse their merges.

**Context.** Modern coding CLIs (Claude / Codex / Copilot / Gemini) each ship with their own opinion about whether to commit when they "finish": some will, some won't, none agree on message style, and none align with our state-machine transition. Letting the model commit splits authority over the same working tree between the CLI's own heuristics and the runner's lifecycle policy. The product needs a single author of git history per project so the run timeline, the per-run change set, and `JobInfo.Commit` all line up against the same SHA. The user's framing was explicit: "der Task Prozessor macht den Commit, der Task Prozessor pusht."

**Non-goals.**
- CLI-side commits, even as a fallback when the runner skips. A skipped commit (clean tree, AutoCommit off, run did not reach review) carries meaning. Laundering that signal into a silent CLI write is the failure mode ADR-0002 was written to prevent.
- Orchestrator-side commits via an LLM call ("the run is done, let the orchestrator wrap up by committing"). The orchestrator supervises the commit boundary but does not author git history; supervision speaks via `OrchestratorChatLog` typed entries, not via git.
- Per-CLI commit conventions. The platform produces one shape of commit message regardless of which CLI did the work, so the user reads consistent history.
- Branching, worktrees, PR-shaped review were out of scope for this ADR's first commit/push doctrine. ADR-0052 later added controlled task branches/worktrees as pipeline-owned isolation, not CLI-agent-owned git handling.
- `git commit --amend` after the fact. Each Progress -> Review transition produces a fresh SHA; amends conflict with the run-timeline's deterministic before/after SHA capture.

**Reasoning style.** Single state-machine writer applied to git history: exactly one path commits, exactly one path pushes, both gated by typed flags, both stamped onto the job for audit. The doctrine is publishable as a marketing claim ("models do work, the platform records work") and operational at the same time, so the public framing and the code path do not drift. Failure modes that look like edge cases (mid-run commit, split-brain message, branch drift, lost SHA stamp) are listed up front in [docs/operations/git/commit-push-doctrine.md](../../../operations/git/commit-push-doctrine.md) so a contributor evaluating a new feature can disqualify the wrong patterns without re-deriving them.

**Implementation pointers.** [docs/operations/git/commit-push-doctrine.md](../../../operations/git/commit-push-doctrine.md) (full doctrine, marketing layer + internal layer + suggested follow-ups); [`backend/Services/Jobs/JobTransitionService.cs`](../../../backend/Services/Jobs/JobTransitionService.cs) (commit gate on `3-progress -> 4-review`); [`backend/Services/Runner/RunCompletionPolicy.cs`](../../../backend/Services/Runner/RunCompletionPolicy.cs) (`ShouldMoveToReview`); [`backend/Services/GitService.cs`](../../../backend/Services/GitService.cs) (`AutoCommitAsync`, `GenerateCommitMessageAsync`, `Commit`); [`prompts/runtime/commit-message.md`](../../../../prompts/runtime/commit-message.md) (commit-message template); per-CLI confirmation rows in [`docs/system/cli/skills/cli-claude.md`](../../cli/skills/cli-claude.md), [`cli-codex.md`](../../cli/skills/cli-codex.md), [`cli-copilot.md`](../../cli/skills/cli-copilot.md), [`cli-gemini.md`](../../cli/skills/cli-gemini.md). Push: not yet implemented; tracked as the first follow-up in `commit-push-doctrine.md`.

**Status.** Accepted.

---

## ADR-0020 - Crash recovery doctrine for in-flight jobs (2026-05-05)

**Decision.** A backend crash mid-job leaves a recoverable state on disk, and the next backend boot resumes cleanly. Three rules carry the doctrine. (1) The runner persists `lastProgressAt` onto `job.json` on every CLI-output flush so the on-disk record reflects which job was alive most recently. (2) Right before the `3-progress -> 4-review` transition, the runner drops a tiny `completion-marker.json` into the job folder; the marker is cleared after a successful move. A marker that survives into the next boot signals "the runner crashed between deciding and moving". (3) On boot, before the first runner tick, `CrashRecoveryService` scans every project: surviving completion markers are completed via the existing `JobTransitionService.MoveAsync`, and uncommitted working-tree changes are committed under a fixed `Crash Recovery <crash-recovery@agent-taskboard>` author and attributed to the most-recently-active `3-progress` job by `lastProgressAt`. Every recovery decision is appended to `logs/backend/recovery.jsonl` and mirrored to the daily backend log.

**Amendment (2026-07-30).** Orphan working-tree changes are queued for an explicit operator decision and are never committed during the boot sweep. Pending entries with no task attribution and a non-empty file set consisting only of `.meta.json` read-evidence sidecars are classified as `trivial`. They remain uncommitted and surface as a persistent, dismissible notification that does not block the board. All attributed entries, and every entry containing code, documentation, or another non-sidecar file, remain `review-required` and use the confirmation modal. Each pending ID is the lowercase SHA-256 of the canonical project name, worktree path, classification, and first available finding timestamp, so an unchanged finding keeps its identity across backend restarts. The commit endpoint and operator-confirmed commit behavior are unchanged.

**Amendment (2026-10-13).** Leave uncommitted is durable for the same project, canonical worktree, classification, and dirty-file content fingerprint. The fingerprint is the lowercase SHA-256 of sorted dirty paths and their Git blob IDs, using `deleted` for missing paths. An unchanged finding remains dismissed across backend restarts but stays addressable by the commit endpoint. A changed file, path set, or classification offers it again; a timestamp change alone does not. A clean worktree or successful recovery commit clears the dismissal. The pending ID derivation above remains unchanged.

**Context.** Two silent crashes left agent-produced source changes uncommitted in the dev tree because the runner died after it had told the agent "you're done" but before the `3-progress -> 4-review` transition wired the auto-commit hook. A snapshot commit recovered the work manually. Without doctrine the next failure pattern would have been the same: agent evidence on disk, runner state inconsistent with it, the user reaching for `git status` to find out what was left over. Framing from the user: "wenn das System crasht, soll der Job seinen alten Zustand haben, hoffentlich alles gedumpt, und einfach weitermachen".

**Non-goals.**
- A second authority over job state. Recovery routes through `JobTransitionService.MoveAsync`, never pokes `state` in `job.json` directly. The single-writer state machine (ADR-0001 / ADR-0017) still holds.
- Auto-push during recovery. Push remains the user's gate (AGENTS.md "Stable update policy"); recovery only commits.
- Discarding work. Worst case recovery leaves files for a human to merge. There is no destructive path.
- A second commit author for normal completions. The `crash-recovery` author tag is reserved for boot-time orphan rescue; the regular `3-progress -> 4-review` auto-commit keeps the project's configured author.
- Distributed coordination. Recovery runs synchronously at boot before any runner tick, so the runner sees the recovered state on its first scan and a second crash mid-recovery is itself recoverable on the next boot.
- Per-line `job.json` writes. `lastProgressAt` updates at flush boundaries (post-run, on log writes), not on every emitted token.

**Reasoning style.** Crash recovery is a state-machine concern, not a logging concern: write the marker before the move, clear it after, scan for survivors at boot. The same reasoning applied to ADR-0019 ("platform owns the commit boundary") extends here - the platform also owns the *recovery* commit boundary. The author tag makes recovery commits findable in `git log` without requiring a separate audit table; the JSONL log is the structured side-channel for tools that don't want to grep history.

**Implementation pointers.** [`backend/Services/Runner/CrashRecoveryService.cs`](../../../backend/Services/Runner/CrashRecoveryService.cs) (boot scan, two-phase recovery, JSONL audit); [`backend/Services/Runner/CompletionMarker.cs`](../../../backend/Services/Runner/CompletionMarker.cs) (marker schema and lifecycle helpers); [`backend/Services/Runner/ProjectRunner.cs`](../../../backend/Services/Runner/ProjectRunner.cs) `OnCliFinishedAsync` (writes marker before `_transitions.MoveAsync`, bumps `lastProgressAt` on flush); [`backend/Services/Jobs/JobMutationService.cs`](../../../backend/Services/Jobs/JobMutationService.cs) `SetJobLastProgressAt`; [`backend/Services/GitService.cs`](../../../backend/Services/GitService.cs) `CrashRecoveryCommit` / `RepoHasUncommittedChanges` / `ResolveRepoRootForProject`; [`backend/Program.cs`](../../../backend/Program.cs) (sync boot call before `TaskRunnerService` starts, with crash-recorder fallback); locked by [`backend.Tests/Runner/CrashRecoveryServiceTests.cs`](../../../../backend.Tests/Runner/CrashRecoveryServiceTests.cs).

**Status.** Accepted.

---

## ADR-0021 - Stable does not restart itself; an external watcher does it at quiet boundaries (2026-05-05)

**Decision.** The stable instance never stops or restarts itself. A separate, sh-only watcher running outside the stable process polls for batch boundaries and, when stable is idle and at least N (default 3) new jobs have arrived in `4-review` since the last restart, delegates to the existing `update-stable.sh` in the parent devspace folder. The watcher lives at [`scripts/supervisor/restart-stable-after-batch.sh`](../../../../scripts/supervisor/restart-stable-after-batch.sh) and its loop wrapper [`scripts/supervisor/run-stable-restart-watcher.sh`](../../../../scripts/supervisor/run-stable-restart-watcher.sh).

**Context.** Stable serves the very source the orchestrated tasks edit. Two silent crashes traced back to a job touching `agent-taskboard-stable/` while stable was running it; ADR-0020 added recovery doctrine but did not address the *trigger* that produced the inconsistency. The user's framing was that stable runs "until the end of all days" through the queue and an external loop is responsible for stopping it, pulling new source, and starting it again at quiet boundaries. Putting that loop inside stable would re-create the original failure mode.

**Non-goals.**
- A daemon or hosted service. The watcher is a sh while-true wrapper, started by the user or a host scheduler. Same convention as Layer 3 system review.
- A second authority over job state. The watcher only reads `<workspace>/projects/<project>/4-review/` directory listings and `GET /api/runner/status`. It never mutates `job.json`, never calls a state-changing endpoint.
- A bypass for the existing update preflight. The watcher always invokes `update-stable.sh`, which gates on a clean worktree and a fast-forward pull. Direct `git pull` from the watcher is forbidden.
- Auto-push. Push remains the user's gate (AGENTS.md "Stable update policy"); the watcher only pulls.
- Restarts driven from inside stable. Any future "I should restart now" signal stable wants to emit goes through this external watcher, not through a self-call.

**Reasoning style.** The runtime that edits its own source must not also be the runtime that decides when to swap that source. Treat the swap boundary as an external concern — the same pattern as supervised processes elsewhere — and pick the boundary by observing both the workload (jobs settling into `4-review`) and the runner's idleness (`activeJobId == null`). When in doubt, skip the tick: a missed restart costs nothing, a mid-job restart costs work.

**Implementation pointers.** [`scripts/supervisor/restart-stable-after-batch.sh`](../../../../scripts/supervisor/restart-stable-after-batch.sh) (single-tick decision logic, JSONL audit at `<workspace>/logs/stable-restarts.jsonl`, snapshot state at `<workspace>/logs/stable-restart-watcher/snapshot.txt`); [`scripts/supervisor/run-stable-restart-watcher.sh`](../../../../scripts/supervisor/run-stable-restart-watcher.sh) (sleep-tick wrapper, default 60 s); [`scripts/update-stable.sh`](../../../../scripts/update-stable.sh) (the preflight, stop, fast-forward, install, restart, and browser boot-probe chain); [`scripts/supervisor/README.md`](../../../../scripts/supervisor/README.md) (operator docs alongside `run-system-review.sh`).

**Status.** Accepted.

---

## ADR-0022 - Orchestrator meta-cycle as the owner of pause-inspect-resume (2026-05-05)

**Decision.** A new per-project loop, the **meta-cycle**, owns the recurring pause-inspect-resume pattern that the supervisor session has been running by hand: pause the runner after N jobs reach `4-review`, inspect a fixed envelope of artefacts (commit-log diff, last-crash marker, supervisor advisories at or above a configurable severity, stuck-in-progress timer, expected per-job artefacts, runner-mode drift), pick exactly one of four actions (`resume`, `update-stable-then-resume`, `queue-fix`, `escalate-to-user`) with a typed reason, and write a structured `MetaCycleReport`. The loop reuses `SupervisorInterventionService.PausePickup` / `Resume` so there is exactly one pause implementation, never moves a job between lanes, never edits source code, and always queues a templated fix-task into `1-preparation` (never `2-ready`) so the human gate is preserved. Off by default; per-project enable in `project-settings.json`. The mockup at [`docs/mockups/orchestrator-meta-cycle/`](../../mockups/orchestrator-meta-cycle/README.md) is the spec.

**Context.** The supervisor session driving stable was running the same five-step recipe by hand for several iterations: set the runner to `auto-continuous`, watch the queue, pause after N jobs reach `4-review`, inspect artefacts, then either resume (and optionally `update-stable.sh`) or queue a fix. Building this into the supervisor (Layer 2) would conflate two cadences: the supervisor watches a *running* CLI every 10 s; the meta-cycle watches the *batch* shape only at quiet boundaries between jobs. Folding them invites a parallel orchestrator inside the supervisor, which would erode the determinism that ADR-0017 carved out.

**Non-goals.**
- A second pause mechanism. The meta-cycle does not call `SetMode` directly; it routes through the supervisor's existing pre-emptive primitives so the runner stays the single state-machine authority.
- Source-code edits. The meta-cycle queues fix-tasks; a regular CLI run does the editing. The hosted service has no write path that touches anything under `frontend/`, `backend/`, `prompts/`, or `docs/`.
- Auto-promoting fix-tasks to `2-ready`. The default placement is always `1-preparation` so a human reviews. A future per-project flag may opt specific templated topics into `2-ready`; first cut keeps the gate.
- Restarting the backend that hosts the meta-cycle. `update-stable.sh` is invoked as an external sh helper and only ever runs against `stable`; the dev backend that runs the cycle does not enable that action.
- Cross-project rollups. Each project runs its own loop independently. Cross-project review is Layer 3.
- Mid-run intervention. The meta-cycle never cancels a running CLI; that is `CancelRunAsync`'s job.

**Reasoning style.** Cadence picks the layer. High-frequency, low-stakes observation belongs in the supervisor; low-frequency, high-stakes decisions belong above it. Each layer reuses the layer below it for side effects (the meta-cycle calls into the supervisor; the supervisor calls into the runner) so there is exactly one implementation of each effect. Every cycle records its inputs, findings, action, and reason in a structured report so a future contributor (or Layer 3) can reconstruct what happened from disk alone.

**Implementation pointers.** [`docs/mockups/orchestrator-meta-cycle/README.md`](../../mockups/orchestrator-meta-cycle/README.md) (purpose and boundaries); [`docs/mockups/orchestrator-meta-cycle/taxonomy.md`](../../mockups/orchestrator-meta-cycle/taxonomy.md) (knobs, checks, action vocabulary, override surface); [`docs/mockups/orchestrator-meta-cycle/ui.html`](../../mockups/orchestrator-meta-cycle/ui.html) (control panel click-dummy); [`docs/app/schemas/meta-cycle-report.schema.json`](../../schemas/meta-cycle-report.schema.json) (report contract); [`backend/Services/Supervisor/MetaCycleHostedService.cs`](../../../backend/Services/Supervisor/MetaCycleHostedService.cs) and [`backend/Services/Supervisor/MetaCycleRules.cs`](../../../backend/Services/Supervisor/MetaCycleRules.cs) (per-project ticker and pure check rules, off when `Supervisor:MetaCycleEnabled = false`); [`frontend/src/app/components/project-meta-cycle-section.ts`](../../../frontend/src/app/components/project-meta-cycle-section.ts) (control panel section on the project detail page).

**Status.** Accepted.

---

## ADR-0023 - JSON-schema-first communication formats and a file-backed in-memory data layer (2026-05-05)

**Decision.** Cross-cutting structured data that flows between layers (disk, backend, frontend, supervisor, companion app) lives behind a JSON Schema, and the backend reads it through a small file-backed in-memory store, not through ad-hoc file handling. Schemas are Draft 2020-12, one concept per file under [`docs/app/schemas/`](../../schemas), named `<concept>.schema.json`, with `$id = https://agent-taskboard.local/schemas/<concept>.schema.json` and camelCase fields to match the backend's Web JSON serialiser. C# records, TypeScript interfaces, and the in-memory store derive from these schemas; the schema is the contract, not the C# type. The data layer is a generic [`InMemoryStore<T>`](../../../backend/Services/State/InMemoryStore.cs) over JSONL append-only files: load-on-first-access from disk, validate every read and every write against a schema-aligned validator, append under a per-file semaphore, and expose typed access by id, filtered queries, and an append-cursor primitive for incremental consumers (`ReadSince`). Disk is the source of truth; the in-memory projection is a view that can always be rebuilt by re-reading the files. First two concrete consumers are [`SupervisorAdvisoryStore`](../../../backend/Services/State/SupervisorAdvisoryStore.cs) over `logs/meta/<project>/observations.jsonl` and [`SupervisorInterventionStore`](../../../backend/Services/State/SupervisorInterventionStore.cs) over `logs/meta/<project>/interventions.jsonl`; [`AutoInterventionHostedService`](../../../backend/Services/Supervisor/AutoInterventionHostedService.cs) reads new advisories through the store rather than opening the file directly.

**Context.** As more cross-cutting state landed (supervisor advisories, supervisor interventions, meta-cycle reports, agent-message bus, token aggregates, planned audit findings and componentisation metrics), every consumer was opening the same JSONL files with its own `JsonSerializer`, its own cursor bookkeeping, and its own silent skip on malformed lines. The disk format and the in-memory shape were drifting; the companion app and the planned Layer 3 review skills had no contract to read against; new schemas were getting bolted on per consumer without a place that owned validation. The user's framing was explicit: many small JSON schemas, not a database; an in-memory data layer that loads the lot at boot and supports queries / search / aggregation with the same coupling pattern the bus already uses.

**Non-goals.**
- A database engine. No SQLite, no LiteDB, no EF, no embedded server. Every query path is a `List<T>` filter; performance lives in the file layout (one project per directory, JSONL sized for sequential read), not in indexes.
- A single shared schema document. One concept per file is the rule; cross-references live as `$id` URLs, not as `$ref` chains into a giant schema. Aggregate documents are a smell.
- A second authority over what the supervisor / runner does. The store reads and writes structured records; emergency primitives still route through `SupervisorInterventionService` and `TaskRunnerService`. The store does not pause, cancel, or commit.
- Ahead-of-time loading of all schemas at boot. The in-memory projection is per (workspace, project, store) and lazy on first access; eager boot-time loading would make the dev backend pay for every project before the user opens any of them.
- A code-generation step from schema to C# / TypeScript. The schema is the human-readable contract and the test fixture; the records are hand-maintained alongside it. A round-trip test pins the alignment.
- Rejecting unknown fields in legacy lines. The validator checks required fields, known enums, and length constraints; additive optional fields can ship without a schema-version bump. Strict-mode validation runs at append time so new garbage cannot enter; old garbage is skipped on read so a single bad line never breaks the projection.

**Reasoning style.** The schema is the boundary, the store is the projection, the file is the truth. Every cross-cutting record gets a Draft 2020-12 schema before its second consumer lands; the second consumer is the trigger that says "this is no longer one component's private blob". The store hides four operations every consumer was hand-rolling (load, validate, append-with-lock, read-since-cursor) so a new schema needs about ten lines of glue, not a new mini-implementation. Optimistic concurrency for an append-only log is "compare the file's monotonic version after my read"; locking is per-file via `SemaphoreSlim` so one project's writes never serialise across the workspace. The agent-message-bus store (ADR-extension implicit in the bus contract) and this store share the same shape on purpose: there is exactly one persistence pattern in the codebase, with the bus's projection-by-day and this store's projection-by-project as the two configurations.

**Implementation pointers.** [`docs/app/schemas/README.md`](../../schemas/README.md) (folder contract, conventions, validation policy); [`docs/app/schemas/supervisor-advisory.schema.json`](../../schemas/supervisor-advisory.schema.json), [`docs/app/schemas/supervisor-intervention.schema.json`](../../schemas/supervisor-intervention.schema.json), [`docs/app/schemas/token-aggregate.schema.json`](../../schemas/token-aggregate.schema.json) (first three concrete schemas); [`docs/app/schemas/agent-message.schema.json`](../../schemas/agent-message.schema.json) (extension point shared with the bus, ADR-aligned); [`backend/Services/State/InMemoryStore.cs`](../../../backend/Services/State/InMemoryStore.cs) (generic file-backed projection: load, validate, append-with-lock, read-since-cursor); [`backend/Services/State/SupervisorAdvisoryStore.cs`](../../../backend/Services/State/SupervisorAdvisoryStore.cs) and [`backend/Services/State/SupervisorInterventionStore.cs`](../../../backend/Services/State/SupervisorInterventionStore.cs) (first two consumers); [`backend/Services/State/SupervisorRecordValidator.cs`](../../../backend/Services/State/SupervisorRecordValidator.cs) (in-code validator mirroring the schema); [`backend/Services/Supervisor/AutoInterventionHostedService.cs`](../../../backend/Services/Supervisor/AutoInterventionHostedService.cs) (first consumer wired through `SupervisorAdvisoryStore.ReadSince`); locked by [`backend.Tests/Tasks/InMemoryStoreTests.cs`](../../../../backend.Tests/Tasks/InMemoryStoreTests.cs) and [`backend.Tests/Agents/SchemaRoundTripTests.cs`](../../../../backend.Tests/Agents/SchemaRoundTripTests.cs).

**Status.** Accepted.

---

## ADR-0024 - Task Access Layer as the single owner of job storage (2026-05-05)

**Decision.** All reads, lists, mutations, and lane transitions against on-disk job state go through one typed software layer, [`backend/Services/TaskAccess/`](../../../backend/Services/TaskAccess), exposed as `ITaskAccess` plus an `ITaskAccessHost` lifecycle. The layer boots once, loads every watched project's lane folders into a typed in-memory index keyed by `(watchPath, lane, jobId)`, watches the filesystem for external changes, and serves cheap reads off the index. Disk stays the source of truth on cold start; the index is a view that can always be rebuilt by re-reading the files. Mutations are narrowly typed (`UpdateField`, `AttachPrompt`, `AppendLogLine`, `Create`); lane transitions have their own typed entry point so the existing single-state-machine authority moves into the layer instead of being duplicated. Every find / list / snapshot call hands out an optimistic-concurrency token (`(version, mtime)`); a later mutation that carries a stale token is rejected with status `Conflict`. Subscribers register per project and receive typed `TaskChange` notifications so the runner, the supervisor, and the SignalR hub stop rescanning. The wire shape is fixed in two Draft 2020-12 schemas: [`docs/app/schemas/task-find-result.schema.json`](../../schemas/task-find-result.schema.json) and [`docs/app/schemas/task-mutation-request.schema.json`](../../schemas/task-mutation-request.schema.json). Phase 1 ships the contract and the schemas only; the in-memory store, mutations, and consumer migration land in phases 2 through 5 of the queued task `task-access-api-layer-extraction`.

**Context.** Six different services were touching job folders directly: `JobScannerService.FindJob`, `JobMutationService`, `JobStateMachine`, `ProjectRunner`, `ProjectObservationService`, and the Layer 3 review reader. Each one rescanned, each one re-parsed, each one raced every other one. The kanban poll already produced an O(N) disk-rescan regression (see ADR-0023's neighbour and the regression test [`JobsEndpointPerfTests.WithRuntime_Over200Jobs_FinishesWellUnderOneSecond`](../../../backend.Tests/JobsEndpointPerfTests.cs)). The product roadmap also wants multi-instance and multi-user options later; the only credible way to get there without re-implementing scanning per consumer is to give the codebase one place that owns task storage end-to-end. ADR-0023 already pinned the pattern for cross-cutting structured records (schema first, file-backed in-memory projection); this ADR extends the same pattern to the most touched concept in the system, the job folder itself.

**Non-goals.**
- A database engine. No SQL, no LiteDB, no EF. Files plus an in-memory index, same convention as the supervisor stores and the message-bus store.
- A second state machine. The "one running task per project" rule is not duplicated; it moves into the layer's transition path. The runner still owns it, just from inside the layer instead of from a sibling service.
- Hidden cross-instance synchronisation in phase 1. The typed surface is shaped to support a future HTTP relay (ETag-style optimistic concurrency, schema-fixed wire shapes), but the first cut is in-process. Multi-instance is a phase 5 deliverable, not a phase 1 promise.
- Backwards-compatibility shims for direct-filesystem readers after phase 5. The migration is the migration; no parallel facade survives once the flag flips on.
- Codegen from schema to C# / TypeScript. The schema is the human-readable contract and the test fixture; the records are hand-maintained alongside it (consistent with ADR-0023).
- Aggregate documents or per-job indexes on disk. The on-disk format does not change; this layer only owns the access path.

**Reasoning style.** One software boundary per concept. Job folders are the most-touched concept in the codebase, so they get the same treatment ADR-0023 applied to supervisor advisories and the message bus: schema first, file-backed in-memory projection, one writer pattern, one optimistic-concurrency primitive. Mutations are narrow on purpose: a typed `UpdateField` is harder to misuse than a generic "write whatever you want into job.json", and the typed transition entry point keeps the state machine auditable in one place. Phasing is one commit per phase behind a feature flag (`TaskAccess:Enabled`) so the migration can be reviewed slice by slice; phase 5 flips the default and removes the flag after a healthy stable cycle.

**Implementation pointers.** [`backend/Services/TaskAccess/ITaskAccess.cs`](../../../backend/Services/TaskAccess/ITaskAccess.cs) (read / list / mutate / transition / subscribe surface); [`backend/Services/TaskAccess/ITaskAccessHost.cs`](../../../backend/Services/TaskAccess/ITaskAccessHost.cs) (boot / reload / shutdown); [`backend/Services/TaskAccess/TaskAccessRecords.cs`](../../../backend/Services/TaskAccess/TaskAccessRecords.cs) (request / response / version / change records); [`backend/Services/TaskAccess/TaskAccessService.cs`](../../../backend/Services/TaskAccess/TaskAccessService.cs) (phase 2-4 façade in front of `JobScannerService` / `JobMutationService` / `JobStateMachine` / `JobTransitionService`); [`docs/app/schemas/task-find-result.schema.json`](../../schemas/task-find-result.schema.json) and [`docs/app/schemas/task-mutation-request.schema.json`](../../schemas/task-mutation-request.schema.json) (wire contracts); [`backend.Tests/Tasks/TaskAccessServiceTests.cs`](../../../../backend.Tests/Tasks/TaskAccessServiceTests.cs) (phase 2-3 acceptance + 200-job FindJob performance gate); architecture test [`backend.Tests/Architecture/JobFolderAccessIsolationTest.cs`](../../../backend.Tests/Architecture/JobFolderAccessIsolationTest.cs) (mechanical isolation rule; the whitelist after phase 4 is `Services/TaskAccess/*` + `Services/Jobs/*` + `JobWatcherService` + boot-time `CrashRecoveryService`, plus the unrelated npm-staging cleanup in `NpmShimHealer.cs`). Phase 4 migrated consumers (each removed its whitelist entry in the same commit): [`backend/Endpoints/ReviewDecisionsEndpoints.cs`](../../../backend/Endpoints/ReviewDecisionsEndpoints.cs), [`backend/Endpoints/ProjectSnapshotEndpoints.cs`](../../../backend/Endpoints/ProjectSnapshotEndpoints.cs), [`backend/Services/Supervisor/MetaCycleHostedService.cs`](../../../backend/Services/Supervisor/MetaCycleHostedService.cs), [`backend/Services/Runner/ReviewDecisionOrchestrator.cs`](../../../backend/Services/Runner/ReviewDecisionOrchestrator.cs), [`backend/Services/Runner/StaleProgressArchiver.cs`](../../../backend/Services/Runner/StaleProgressArchiver.cs), [`backend/Services/Runner/ProjectRunner.cs`](../../../backend/Services/Runner/ProjectRunner.cs).

**Status.** Accepted. Phases 1-4 shipped (2026-05-15); the `JobFolderAccessIsolationTest` whitelist has shrunk to its post-migration target (TaskAccess + Jobs + JobWatcherService + CrashRecoveryService + NpmShimHealer). Multi-instance synchronisation (phase 5) remains future work.

---

## ADR-0025 - Three-stage review pipeline: progress -> auto-review -> human-review (2026-05-05)

**Decision.** The review step is split into explicit lanes. The pre-ADR-0025 single `4-review` lane mixed two distinct audiences: orchestrator decisions in flight and tasks waiting on the user. The lifecycle is `1-preparation -> 2-ready -> 3-progress -> 4-auto-review -> 5-human-review -> 5e-escalated -> 6-completed -> 7-archive`. `4-auto-review` is the orchestrator's machine pass: `ReviewDecisionOrchestrator` reads the lane and either reissues (back to `3-progress`), accepts-as-done (forward to `5-human-review`), or escalates (forward to `5e-escalated` with a `[supervisor]` chat-note and an escalation verdict). The user always confirms the move from `5-human-review` to `6-completed`; the orchestrator never moves a task directly to `6-completed`. The kanban renders the review destinations with distinct visual treatment: `5-human-review` is for approval, `5e-escalated` is for operator decisions that cannot be rubber-stamped. A one-shot ordered migration on backend boot renames the legacy lanes (`4-review -> 4-auto-review`, `5-completed -> 6-completed`, `6-archive -> 7-archive`), rewrites each job.json's `state` field, and is idempotent.

**Context.** The single `4-review` lane was overloaded: jobs waiting on the orchestrator's review-decision tick lived next to jobs waiting on the user's accept-or-reject. The user could not tell at a glance which cards still needed them and which the orchestrator was still chewing on. A previous task (`orchestrator-review-lane-and-bubble-up`) explored Option B - sub-status inside one lane via `OrchestratorVerdict`, rendered as in-column swim-lanes - but the visual subdivision still asked the user to read every card to learn its audience, and it left the data model ambiguous (the lane no longer told you whose turn it was). Option A - a separate lane - makes the audience structural: a job in `4-auto-review` is the orchestrator's responsibility; a job in `5-human-review` is the user's. The user-visible result is a cleaner kanban; the data-model result is that lane membership is the one source of truth for "whose turn it is" so future surfaces (banners, notifications, the meta-cycle) can key off it without re-deriving from a verdict field.

**Non-goals.**
- Intra-project parallelism was not introduced by this lane split. Current cross-task coding admission is governed by ADR-0052; seven lanes are visual and do not themselves grant extra runner slots.
- A second state machine. Lane transitions still go through `JobStateMachine.MoveJob` / `JobTransitionService.MoveAsync`; the orchestrator's accept and escalate paths are policy that calls into the same single state-machine entry point.
- Migrating in both directions. The boot-time rename is one-way; the legacy lane folders are removed once empty so the next boot has nothing to do.
- Killing the per-job `OrchestratorVerdict` field on `JobInfo`. The verdict is still useful as a per-card badge (which path the orchestrator took) and stays sourced from the per-project decision journal; it is no longer load-bearing for lane subdivision because the lane itself carries that information.

**Reasoning style.** The lane is the user-visible audience marker. When a single lane has to express "the orchestrator might still touch this" and "you have to touch this", every UI consumer has to re-derive the answer from a sidecar field, every notification rule has to re-implement the same check, and every screenshot of the board hides the answer in card decorations. Splitting the lane resolves that by making the structural question ("whose turn is it?") a structural answer ("look at the column"). The migration is mechanical and idempotent because the lane rename is the entire payload of the change; rewriting `state` in `job.json` follows the rename so the on-disk and in-memory views stay aligned. The per-card visual treatment (machine vs eye icon) is supporting evidence, not the primary signal - the column header carries the meaning.

**Implementation pointers.** [`backend/Models/JobModels.cs`](../../../backend/Models/JobModels.cs) `JobStates` (constants `AutoReview` / `HumanReview` / renumbered `Completed` and `Archive`, plus `NumberedLegacyMap` for migration); [`backend/Services/Jobs/JobStateMachine.cs`](../../../backend/Services/Jobs/JobStateMachine.cs) `EnsureStateFoldersAndMigrate` and `MigrateNumberedLane` (boot-time idempotent migration; `LastNumberedLaneMigrationCount` for reporting); [`backend/Services/Runner/ReviewDecisionOrchestrator.cs`](../../../backend/Services/Runner/ReviewDecisionOrchestrator.cs) (`HandleAcceptAsDone` -> `HumanReview`; `HandleEscalateAsync` / `EscalateNoOpAsync` / `ProcessBlockedAsync` -> `HumanReview` + `[supervisor]` note); [`backend/Services/Runner/ProjectRunner.cs`](../../../backend/Services/Runner/ProjectRunner.cs) (`AutoReview` is the post-CLI target); [`backend/Endpoints/Jobs/JobCrudEndpoints.cs`](../../../backend/Endpoints/Jobs/JobCrudEndpoints.cs) (`ValidateTargetState` rejects pre-ADR-0025 lane names with a directed error message; the grouped output exposes both `autoReview` and `humanReview` and keeps a legacy `review` alias); frontend lane catalogue in [`frontend/src/app/app.ts`](../../../../frontend/src/app/app.ts) (`focusGroups`, `laneGroups`); migration test [`backend.Tests/JobStateMachineMigrationTests.cs`](../../../backend.Tests/JobStateMachineMigrationTests.cs); orchestrator routing test [`backend.Tests/ReviewDecisionOrchestratorRoutingTests.cs`](../../../backend.Tests/ReviewDecisionOrchestratorRoutingTests.cs); Playwright kanban spec [`frontend/e2e/kanban-seven-lanes.spec.ts`](../../../frontend/e2e/kanban-seven-lanes.spec.ts).

**Status.** Accepted.

---

## ADR-0026 - Orchestrator preparation lane + autonomy scale (2026-05-05)

**Decision.** A new optional `1a-orchestrator-prep` lane sits between `1-preparation` and `2-ready`; an optional `1b-needs-human-review` lane (hide-when-empty) catches bounces. A per-project `Orchestrator:AutonomyLevel` integer in `0..4` (`manual`, `cautious`, `balanced`, `confident`, `fully-auto`; default `balanced`) governs when the orchestrator-prep loop accepts a task, iterates on it, or bounces it back. The lane structure is **purely additive**: the existing numbered lanes (`1-preparation` ... `7-archive`) are unchanged, and the two new folders use lexicographic sort keys (`1a-`, `1b-`) so they slot between `1-` and `2-` on disk and in the kanban without a rename ripple. A new `OrchestratorPrepHostedService` runs per project, computes a clarity score on each task, and emits one of `accept` / `iterate` / `bounce`; the autonomy level gates the bounce. At level 0 the loop never moves a task forward without a human click. At level 4 it never bounces; an unclear-but-cap-reached task ships to `2-ready` with a `[supervisor]` chat-note. The slider lives in the project header; the next pickup tick honours its new value. The mockup at [`docs/mockups/orchestrator-prep-and-autonomy/`](../../mockups/orchestrator-prep-and-autonomy) is the spec.

**Context.** The kanban after ADR-0025 made it visible whose turn it was on the back end of the pipeline (`4-auto-review` vs `5-human-review`), but the front end had no symmetric structure: tasks moved from `1-preparation` straight to `2-ready` the moment the user dropped them in the queue, and the orchestrator had no chance to inspect a task before the runner picked it up. Two failure modes followed. Tasks with missing acceptance criteria got picked up and the agent invented its own; tasks that contradicted the predecessor in the queue ran to completion before anyone noticed. A second observation was strategic: the orchestrator's primary mandate is "the queue must not stop." Without a configurable knob, every pre-execution check is either always-bounce (queue stalls on borderline tasks) or never-bounce (the orchestrator silently invents scope). Splitting the lane and adding the autonomy scale lets the user pick the trade per project without code change. The numbering rename in the prompt's illustrative plan (`2-orchestrator-prep`, `3-needs-human-review`, ..., `9-archive`) was deliberately rejected; the renumbering ripple through frontend, tests, and existing job folders would have been the dominant cost of the change for no semantic gain. The additive sort-key approach (`1a-`, `1b-`) preserves every existing reference and yields the same kanban order.

**Non-goals.**
- Intra-project coding parallelism was not introduced by the prep lane. Preparation, review-decision, and intake are *lane* concerns that can run in parallel with the runner because they do not start a coding CLI. Current coding parallelism is governed separately by ADR-0052's slot policy and worktree isolation. The runner pulls from `2-ready` independently; the prep loop only mutates `1-preparation` / `1a-orchestrator-prep` and writes verdicts to `2-ready` / `1b-needs-human-review`, so the two loops do not need to coordinate.
- Bypassing the user. At autonomy 0..1 the queue is allowed to stall on ambiguity; the bounce lane (`1b-needs-human-review`) is the structural answer. The autonomy scale is the only knob that says "decide for me."
- Editing source code in the prep loop. The loop edits `prompt.md` inside the job folder and may write a `prompt-suggested.md`; it never touches code, ADRs, or tests. A bounce writes a typed reason; a fully-auto override writes a `[supervisor]` chat-note. Source edits stay with the runner.
- Replacing the deterministic post-run policy (ADR-0002). The autonomy scale is a pre-execution gate; the post-run path remains the deterministic `RunOutcomePolicy`.
- A second state machine. Lane transitions still go through `JobStateMachine.MoveJob`. `OrchestratorPrepHostedService` is a policy layer that calls into it.

**Reasoning style.** The lane shape is dictated by the audience question that ADR-0025 made explicit: "whose turn is it?". The orchestrator's pre-execution review has the same shape as the post-execution review. `1a-orchestrator-prep` is the orchestrator's machine pass before the runner takes the task; `1b-needs-human-review` is the user's, when the orchestrator hands the question back. The autonomy scale is the load-bearing knob because the cost of bouncing too aggressively (queue stalls) and the cost of bouncing too rarely (orchestrator invents scope) is asymmetric per project: a one-person research project tolerates aggressive autopilot; a shared production project demands a tight bounce. Hard-coding either side is wrong; making the user pick once per project, with a slider that moves at any time, is the minimal-policy answer. The additive lane numbering is a cost-of-change argument: the semantic value of renaming `2-ready` to `4-ready` is zero (nobody reads the number); the cost is a touch of every consumer. Take the cheap path. The bounce reason is typed (`missing-criteria`, `conflicts-prev`, `out-of-scope`, `under-specified`, `iteration-cap`, `external-input`) so the kanban card can render the headline without re-classifying the prompt at draw time. The clarity score is heuristic in the first slice because the heuristics are auditable, the model variant adds token cost, and the bands (`<0.40 / 0.40-0.69 / >=0.70`) are coarse enough to absorb heuristic noise. A fast-model variant is a follow-up slice; the bands and the autonomy gating do not change.

**Implementation pointers.** [`docs/mockups/orchestrator-prep-and-autonomy/`](../../mockups/orchestrator-prep-and-autonomy) (spec); [`backend/Models/JobModels.cs`](../../../backend/Models/JobModels.cs) `JobStates` (new `OrchestratorPrep` / `NeedsHumanReview` constants; `All[]` extended; legacy maps untouched), `ProjectSettings.AutonomyLevel`; [`backend/Services/Jobs/JobStateMachine.cs`](../../../backend/Services/Jobs/JobStateMachine.cs) `EnsureStateFoldersAndMigrate` (creates the two new folders idempotently; no rename); [`backend/Services/Supervisor/OrchestratorPrepHostedService.cs`](../../../backend/Services/Supervisor/OrchestratorPrepHostedService.cs) (per-project tick loop, gated by `Orchestrator:PrepEnabled`, default off; rate-limited by `Orchestrator:PrepCallsPerHour`); [`backend/Services/Runner/OrchestratorPrepRules.cs`](../../../backend/Services/Runner/OrchestratorPrepRules.cs) (pure-function clarity score and per-level verdict mapping); [`backend/Endpoints/ProjectSettingsEndpoints.cs`](../../../backend/Endpoints/ProjectSettingsEndpoints.cs) (`GET / PUT /api/projects/{name}/autonomy`); [`backend/Endpoints/Jobs/JobCrudEndpoints.cs`](../../../backend/Endpoints/Jobs/JobCrudEndpoints.cs) `ValidateTargetState` accepts the new lane names; [`frontend/src/app/app.ts`](../../../../frontend/src/app/app.ts) (lane catalogue, hide-when-empty for `1b-needs-human-review`); [`frontend/src/app/components/autonomy-slider.ts`](../../../../frontend/src/app/components/autonomy-slider.ts) (the slider component); migration + rules tests in [`backend.Tests/`](../../../../backend.Tests) (`OrchestratorPrepRulesTests.cs`, lane-creation assertion in the existing migration test).

**Status.** Accepted, with one lane retired. The `1a-orchestrator-prep` lane and the autonomy scale stand. The sibling `1b-needs-human-review` bounce lane was **retired** (the "Human decision needed" concept was obsoleted): prep now admits actionable cards straight to `2-ready`, and genuine "a human must decide" cases are escalated to `5e-escalated` through the human-review escalation funnel (`HumanReviewEscalation`). The `TaskStates.NeedsHumanReview` constant is removed; a boot migration in `TaskStateMachine.EnsureStateFoldersAndMigrate` moves any stray `1b-needs-human-review` folder to `2-ready` so no in-flight task is orphaned.

---

## ADR-0027 - Continuous decision review for running CLIs (2026-05-06)

**Decision.** While a job is in `3-progress`, the orchestrator continuously scans the active CLI's live output buffer for unresolved interruptive sentinels (`[[TASK_NEEDS_INPUT:...]]`, `[[TASK_BLOCKED:...]]`) and surfaces them as a typed pending-decision record on the project. Detection runs on the existing 5 s pickup tick in `ProjectRunner.TickAsync` (no parallel ticker). The result is exposed at `GET /api/runner/{project}/pending-decisions` and rendered as a prominent live banner on the project view, distinct in colour and shape from the post-run "review-decisions-pending" banner. The user replies through the existing `POST /api/jobs/{jobId}/continue` endpoint with `mode: steer`; the resulting `[user]` log line resolves the sentinel on the next tick and the banner clears on its own. We deliberately reuse the single sentinel grammar in `AgentOutcomeAnalyzer.SentinelRegex` (ADR-0002) instead of introducing a typed side channel between the agent and the runtime.

**Context.** Today the orchestrator only inspects agent output at run end via `AgentOutcomeAnalyzer.Analyze`. An agent that prints `[[TASK_NEEDS_INPUT:...]]` mid-run is invisible until the run finishes; the user only sees it as one chat line in the activity feed. The user's framing made the visibility gap explicit: "Wenn der Task einen Output hat, das sagt: 'Ich brauch jetzt das und das hier ist eine Decision', dann ist das irgendwie so ein Major Punkt. Das muss [...] sehr, sehr gut sichtbar sein und herausstechen." The brief left one open question: typed channel vs. output scanning. The detailed analysis is in [`docs/research/orchestrator-decision-protocol-2026-05.md`](../../research/orchestrator-decision-protocol-2026-05.md); the short answer is that every supported CLI already prints sentinels to stdout, the runner already keeps the buffer in memory and on disk, the brief explicitly asked us to piggyback on the existing 5 s output-buffer poll, and the detection is structural (sentinel match) rather than heuristic. A typed side channel would split the agent contract into two sub-grammars to keep in sync, force a per-CLI adapter, add a process boundary for emission, and invent a persistence story for backend restarts mid-run, all to deliver the same banner.

**Non-goals.**
- A typed agent-to-runtime channel for mid-run events. The single sentinel grammar from ADR-0002 stays authoritative; the live scanner reuses it.
- Re-implementing the supervisor's hard health-check loop (ADR-0017). Decision detection is structural, not heuristic; it watches for one specific token shape, not for stalls or quality regressions.
- A new write surface. Replies route through the existing `/continue` endpoint; the `[user]` log line is the resolution signal.
- Auto-deciding for the user. The auto-mode `RunOutcomePolicy` path that hands `NEEDS_INPUT` to the per-project orchestrator session (ADR-0008) only fires after the run *ends*; the live banner only fires *during* the run, when the orchestrator has not yet weighed in. They are temporally disjoint.

**Reasoning style.** Same shape as ADR-0002 and ADR-0017: pull deterministic signals out of the prompt-trust path and into a single-grammar parser. A regex on a tail window of the in-memory buffer is the minimum credible implementation; anything more (typed channel, structured event stream) would multiply moving parts without changing what the user sees. The cost-of-change argument also matters: every supported CLI emits sentinels in stdout today, so reuse covers Claude / Codex / Copilot / Gemini in one slice. Distinguishing the live banner from the existing post-run banner is a UI contract (different colour, different shape, with a textarea-and-send affordance) so the human reading the project view never confuses "the agent is still asking, right now" with "the orchestrator owes a decision in the 4-auto-review lane." Reuse of `ReviewDecisionParsing.LineHasFollowUpStream` for resolution detection means the live and post-run banners share one definition of "resolved"; a follow-up that clears one will clear the other.

**Implementation pointers.** [`backend/Services/Runner/PendingDecisionScanner.cs`](../../../backend/Services/Runner/PendingDecisionScanner.cs) (pure helper, scans a `CliOutputLine` buffer for the latest unresolved interruptive sentinel; reuses `AgentOutcomeAnalyzer.SentinelRegex`); [`backend/Services/Runner/AgentOutcomeAnalyzer.cs::SentinelRegex`](../../../backend/Services/Runner/AgentOutcomeAnalyzer.cs) (now public so callers share one grammar); [`backend/Services/Runner/ProjectRunner.cs`](../../../backend/Services/Runner/ProjectRunner.cs) (`TickPendingDecision` invoked from the existing `TickAsync`; `_activePendingDecision` latch; `GetPendingDecisions` surface); [`backend/Services/TaskRunnerService.cs`](../../../backend/Services/TaskRunnerService.cs) (`GetPendingDecisions(projectName)` proxy); [`backend/Endpoints/RunnerEndpoints.cs`](../../../backend/Endpoints/RunnerEndpoints.cs) (`GET /api/runner/{project}/pending-decisions` + `RunnerPendingDecisionDto` / `RunnerPendingDecisionsResponse`); [`backend.Tests/Runner/PendingDecisionScannerTests.cs`](../../../../backend.Tests/Runner/PendingDecisionScannerTests.cs) (regression tests for kind, resolution, latest-wins, tail window); [`frontend/src/app/services/job.service.ts::getRunnerPendingDecisions`](../../../frontend/src/app/services/job.service.ts) (HTTP client); [`frontend/src/app/components/project-detail.ts`](../../../frontend/src/app/components/project-detail.ts) (`livePendingDecisions` signal + `.proj-detail__live-banner` styles + `sendLiveDecisionReply` reusing `JobService.continueJob` with `mode: 'steer'`); [`docs/research/orchestrator-decision-protocol-2026-05.md`](../../research/orchestrator-decision-protocol-2026-05.md) (the long-form scan-vs-channel analysis).

**Status.** Accepted.

## ADR-0028 - Strict-iteration progress-first pickup with loud dead-letter (2026-05-06)

**Decision.** The per-project pickup loop walks **every** `3-progress` folder oldest-first by mtime before considering `2-ready`. A folder qualifies for resume regardless of whether it carries a captured session id or even a `cli-output.log`: the "no log" case means the previous attempt died before the CLI streamed anything, which is the most-restartable case, not the most-skippable. A folder whose autopickup runs have finished without producing a CLI output line for the configured budget (`PickupFailureThreshold`, default 3 consecutive silent attempts; `PickupOutputDeadlineSeconds`, default 60) is dead-lettered into `3a-failed-pickup/<slug>-pickup-failed-<utc-date>/` via `JobStateMachine.MoveFolderToFailedPickup` (single-state-machine authority). Each dead-letter appends one row to `<workspace>/logs/pickup-failures.jsonl` (schema: `docs/app/schemas/pickup-failure.schema.json`) and drops a `[supervisor] [pickup-failed]` chat-log note on the moved folder. Iteration is exhaustive within a tick: every over-budget folder is dead-lettered before the picker stops on the first under-budget folder, and only an empty `3-progress` lane lets the runner consider `2-ready`.

**Context.** Production observation on 2026-05-06: a runner picked up a fresh `2-ready` job while a `3-progress` folder for the same project still existed. The progress folder lost its `cli-output.log` to a race during a backend restart; the older `GetNextResumableProgressJob` filter required a captured session id to count a progress job as resumable, so the empty folder was skipped. The runner then started a brand-new ready job and the silent progress folder sat for over an hour with no log file and zero progress until a supervisor session manually moved it back to `2-ready`. The user's framing made the priority unambiguous: "Wenn irgendwas in Progress ist, bevorzuge das. Selbst wenn drei, vier, fünf Sachen drin sind, wird einfach aus Progress das nächste gezogen." The earlier code rule "resumable means has a captured session id" was a defensive optimisation that backfired: a folder with no log is the very case where re-running the prompt is safest because no agent context has been spent yet. Historically this paired with ADR-0001's one-job-per-project rule; under ADR-0052 it remains the per-slot resume priority and the existing loud-not-archived doctrine for boot-sweep verdicts (`StaleProgressArchiver` moves orphans to `3a-failed-pickup`, never silently to `7-archive`). The live pickup loop now follows the same loud doctrine for its own dead-letter path.

**Non-goals.**
- Intra-project parallelism was not part of this pickup rule. Iteration through `3-progress` is deterministic within the picker; ADR-0052 owns whether more than one admitted task slot may exist. The picker stops at the first under-budget folder it should resume; subsequent ticks pick the next one.
- A typed retry-budget surface in `job.json`. The per-slug attempt counter lives in memory only on `ProjectRunner._pickupAttempts`; a backend restart resets it. A restart is itself a recovery boundary, matching the wider runner pattern (`_stuckLoops`, `_consecutiveCaptureFailCount`).
- Auto-fixing the silent run. Dead-letter is a stop-loss, not a repair: the operator inspects `3a-failed-pickup/<slug>-pickup-failed-...` and the `pickup-failures.jsonl` row, decides whether the cause was infrastructure or content, and either deletes the folder or rebuilds the task.
- Time-based deadlines inside the run. The 60 s `PickupOutputDeadlineSeconds` is recorded as the operational meaning of a "silent" attempt; the runtime check happens passively at run-finish (zero captured output lines on an `AutoPickup` against a `3-progress` folder counts as one silent attempt). The watchdog (ADR-0013) still owns mid-run silence detection.

**Reasoning style.** Same shape as ADR-0020 (crash recovery doctrine) and the loud-not-silent rule for `StaleProgressArchiver`: every folder the orchestrator loses sight of has to surface visibly, never silently archive. The strict-iteration rule is the live-loop analogue of the boot-sweep rule. Per-slug attempt counting is the minimum credible circuit-breaker that does not require new disk state; mtime-based oldest-first ordering matches the existing `StaleProgressArchiver.MeasureFolder` shape and is deterministic. The retry budget at 3 was chosen for the same reason as `AutoFailureHaltThreshold` and `CaptureFailHaltThreshold`: a single transient hiccup does not flap the runner; three in a row is structural and warrants the dead-letter move. The threshold is pinned by `PickupLoopStrictIterationTests` so an unintentional change to e.g. 1 fails loudly.

**Implementation pointers.** [`backend/Services/Runner/ProjectRunner.cs`](../../../backend/Services/Runner/ProjectRunner.cs) (`TryPickProgressJobOrDeadLetter`, `ListProgressFoldersOldestFirst`, `OrderProgressByMtime`, `MeasureProgressFolderMtime`, `RecordPickupAttemptResult`, `DeadLetterUnrecoverableFolder`, `PickupFailureThreshold`, `PickupOutputDeadlineSeconds`); [`backend/Services/Runner/PickupFailureLog.cs`](../../../backend/Services/Runner/PickupFailureLog.cs) (writer, `PickupFailureRecord`, `PickupAttemptDiagnostic`, `BuildArchiveSlug`, `ProgressPickupCandidate`); [`backend/Services/Jobs/JobStateMachine.cs::MoveFolderToFailedPickup`](../../../backend/Services/Jobs/JobStateMachine.cs) (single-state-machine entry point for the dead-letter move); [`backend/Models/JobModels.cs::JobStates.FailedPickup`](../../../backend/Models/JobModels.cs) (`3a-failed-pickup` lane constant); [`docs/app/schemas/pickup-failure.schema.json`](../../schemas/pickup-failure.schema.json) (row shape); [`backend.Tests/Runner/PickupLoopStrictIterationTests.cs`](../../../../backend.Tests/Runner/PickupLoopStrictIterationTests.cs) (mtime ordering, silent-attempt counter, dead-letter move + JSONL row, threshold-pinned constants).

**Status.** Superseded by ADR-0051. The strict-iteration progress-first pickup and the per-slug retry budget survive; only the dead-letter *destination* changed - an over-budget folder now routes to `2-ready` (spawn failure, runner pauses) or `5-human-review` (task-shaped / zombie), never to `3a-failed-pickup`.

---

## ADR-0029 - Boot-sweep pickup failures land in `3a-failed-pickup` with a persistent banner (2026-05-06)

**Decision.** The boot-time `StaleProgressArchiver` sweep no longer routes orphan or empty `3-progress` folders to `7-archive`. Both verdicts now move into `3a-failed-pickup` (the lane introduced by ADR-0028 for the live-pickup dead-letter sibling), each card carrying a `failed-pickup-reason.md` placard with kind (`orphan` / `empty`), last activity, and sweep timestamp. Empty stale folders gain a synthesized minimal `job.json` so the kanban can render the card and the per-job state-field invariant holds. The kanban renders the lane with the kanban-board-design taxonomy's amber treatment (1 px outline, 12 px header dot) and suppresses the lane-collapse button while the lane is non-empty. A persistent amber banner sits at the top of the dashboard whenever any visible (filtered) project has at least one job in `3a-failed-pickup`; clicking the banner scrolls the lane into view and pulses its outline. Banner copy: `<N> jobs failed to pick up. Open the failed-pickup lane.` (singular `job` when N == 1).

**Context.** The kanban-board-design mockup (locked in [`docs/mockups/kanban-board-design/`](../../mockups/kanban-board-design)) had specified the optional `failed-pickup` lane (hide-when-empty, amber outline, amber dot, not collapsible while non-empty); ADR-0026 referenced this exact slug (`pickup-failures-loud-not-archived`) as the implementation task for the loud-not-archived contract. ADR-0028 picked up the live-pickup dead-letter side (`ProjectRunner.DeadLetterUnrecoverableFolder` now targets `3a-failed-pickup` via `MoveFolderToFailedPickup`); the boot-sweep side stayed silent until this ADR. Three production traces motivated finishing the contract: the original `arhciv-besser-darzustellen` 31-run loop where a stuck `3-progress` folder vanished into `7-archive` after the resume window expired, the `auto-pickup-cascade` post-mortem where five fresh job folders entered `3-progress` in ten seconds and the boot sweep on the next restart silently archived all of them, and the user's recurring observation that "ich seh's halt nicht" once a folder lands in `7-archive` — the lane returned to one-job-per-project but the orchestrator owed the user a visible signal that the runner had given up. The persistent banner is the cross-board surface that survives a collapsed lane and a project filter; the lane itself stays hide-when-empty so the happy-path board is uncluttered.

**Non-goals.**
- A second state machine. Lane transitions still go through `JobStateMachine.MoveJob`; the new `MoveFolderToFailedPickup` is a thin sibling of `ArchiveFolder` that targets a different state. Single-state-machine authority (per-task constraint) holds.
- Auto-reissue from the failed-pickup lane. ADR-0026 names "failure repair" as part of the orchestrator's primary mandate at autonomy >= 2; that wiring is a separate slice. This ADR is the surface that the reissue path will read from.
- Truly empty `3-progress` folders going to `7-archive` "for noise reduction". Empty folders are now also surfaced loudly with a synthesized `job.json` so the lane card renders. The cost is one extra placeholder per empty stale folder; the benefit is one fewer silent-archive path.
- Migrating the JSONL log on disk. The existing `archiveSlug` field is replaced by `failedPickupSlug` (orphan-recovery) and `destinationSlug` (pickup-failure); the JSONL files are internal logs with no external consumers, so the rename is part of the loud-not-archived contract rather than a compat shim. Old rows in existing files are not rewritten.
- A second amber surface on each card. The lane outline + the header dot + the banner share one colour token (`#f59e0b`); cards inside the lane keep their normal chrome so the eye lands on the lane edge, not on per-card flair.

**Reasoning style.** The user's framing is the rule: pickup failures are noticeable when they happen, not findable in `<workspace>/logs/orphan-recoveries.jsonl` afterwards. That maps cleanly onto a kanban lane plus a persistent banner. The lane is the steady-state surface; the banner is the always-on cross-board surface that survives lane collapse and project filters. Hide-when-empty keeps the happy-path board uncluttered (same rule already applied to `1b-needs-human-review` and `5-human-review`). The `3a-` sort key is the same additive trick ADR-0026 used for `1a-` / `1b-`: ASCII `-` (45) < `a` (97) so `3-progress` sorts before `3a-...`; `3` < `4` so `3a-` sorts before `4-auto-review`. Existing folders, code references, and tests stay valid. Single-state-machine authority means the routing change is a one-line swap inside the existing sweep paths — no parallel state machine, no duplicate file move logic. Writing the placard inside the moved folder rather than only into `<workspace>/logs/` keeps the explanation co-located with the card, so the protocol pane shows it without the operator having to dig through a separate JSONL file. Together with ADR-0028 the doctrine becomes: every code path that loses sight of a `3-progress` folder routes to `3a-failed-pickup`, never to `7-archive`.

**Implementation pointers.** [`backend/Services/Runner/StaleProgressArchiver.cs`](../../../backend/Services/Runner/StaleProgressArchiver.cs) (`MoveToFailedPickup` replaces the prior `ArchiveOrphan` / `ArchiveEmpty`; writes `failed-pickup-reason.md`; new decision kinds `moved-to-failed-pickup` / `move-to-failed-pickup-failed`); [`backend/Services/Jobs/JobStateMachine.cs::MoveFolderToFailedPickup`](../../../backend/Services/Jobs/JobStateMachine.cs) (synthesizes a placeholder `job.json` for empty stale folders so the kanban can render the card); [`backend/Endpoints/Jobs/JobCrudEndpoints.cs`](../../../backend/Endpoints/Jobs/JobCrudEndpoints.cs) (`/api/jobs/grouped` exposes `FailedPickup`); [`docs/app/schemas/orphan-recovery.schema.json`](../../schemas/orphan-recovery.schema.json) (renamed kinds + `failedPickupSlug` / `failureKind` fields, `targetState` enum updated); [`backend.Tests/Runner/StaleProgressArchiverTests.cs`](../../../../backend.Tests/Runner/StaleProgressArchiverTests.cs) (`Sweep_StaleFolderWithoutSentinel_IsMovedToFailedPickupNotSilentlyArchived` / `Sweep_EmptyStaleFolder_IsMovedToFailedPickupNotSilentlyArchived` pin the loud-not-archived contract: nothing lands in `7-archive` on these paths); [`frontend/src/app/models/job.model.ts::GroupedJobs.failedPickup`](../../../frontend/src/app/models/job.model.ts); [`frontend/src/app/components/job-column.ts`](../../../frontend/src/app/components/job-column.ts) (`isFailedPickup()` + `.column--failed-pickup` amber outline + `.column__amber-dot` + collapse-button suppression while non-empty); [`frontend/src/app/app.ts`](../../../../frontend/src/app/app.ts) (`failedPickupCount` computed + `scrollToFailedPickupLane` + `.failed-pickup-banner` styles + lane insertion in `focusGroups` / `laneGroups`); [`frontend/e2e/failed-pickup-lane.spec.ts`](../../../frontend/e2e/failed-pickup-lane.spec.ts) (hide-when-empty + non-empty cases asserting amber outline, dot, collapse-suppressed, banner visible-with-count, click-through scroll).

**Status.** Superseded by ADR-0051. The loud-not-silent instinct holds for *debris* (a no-`job.json` folder is archived to `7-archive` with a reason placard, never deleted blind), but the boot sweep no longer dead-letters real tasks: a stale `3-progress` folder with `job.json` is requeued to `2-ready`, and the `3a-failed-pickup` lane plus its banner are removed from the board.

---

## ADR-0030 - Watchdog tuning + loud-failure routing for repeat-killed jobs (2026-05-06)

**Decision.** Three coordinated changes that close the most common live-hang patterns observed across May 2026 plus a UX cleanup:

1. **`SessionInitializing` budget widened from `(30 s, 60 s)` to `(60 s, 120 s)`.** Pattern analysis of 12+ recent live hangs showed `SessionInitializing` was the dominant kill phase, with kills landing at 31-33 s under the old budget. Anthropic's API legitimately takes 30-60 s to handshake under load — particularly when a `rate_limit_event allowed_warning` is in flight — and the old budget read that legitimate slowness as a hung agent. Locked in `PhaseAwareWatchdogTests.SessionInitializing_BudgetIs60And120` so a future tightening cannot ship silently.
2. **`CliRunEvent.Unknown` counts as an activity signal.** Previously, an unclassified frame did not reset the silence clock, so a future stream-json frame variant that the adapter does not yet understand would punish the run with an artificial silence. Counting `Unknown` as activity is the defensive choice; the unknown-sample is captured downstream for diagnosis. Locked in `RunPhaseTransitionsTests.IsActivitySignal_TrueForExpectedKinds`.
3. **Loud-failure routing on N consecutive same-job kills.** When the same job fails `AutoFailureHaltThreshold` runs in a row (today: 3), the runner now moves the job from `3-progress` into `5-human-review` *and* pauses auto-mode. Before this change the job stayed wedged in `3-progress` while auto-mode flipped to `manual` — the user had to manually move the job out before the queue could resume. The chat-note text differentiates the two cases: same-job-repeated says "moved to human review", mixed-offenders says "paused, investigate".

A side-channel heartbeat helper (`backend/Services/Cli/ClaudeSessionHeartbeat.cs`) is shipped but not yet wired into the run lifecycle. Claude writes one JSONL frame per protocol event into `~/.claude/projects/<encoded-cwd>/<session-uuid>.jsonl`; that file does not suffer from Node's stdout pipe block-buffering. Watching its mtime would resurrect the silence clock when the stdout pipe is buffer-stuck. Lifecycle integration (subscribing on `SessionStarted`, disposing on `ProcessExited` / `Killed`) is the first follow-up item — see Open follow-ups below.

A structured per-job tool-call log (`logs/tool-calls.jsonl`) is appended on every `ToolStarted` / `ToolCompleted` event, so a post-mortem of a watchdog kill can answer "what was the last tool the agent started, with what arguments, did the result come back?" without re-grepping the free-text `cli-output.log`.

**Context.** ADR-0011 / ADR-0014 / ADR-0015 closed the spawn-boundary class of failures (`.CMD` shim, `claude-code#771` stdin handling, WSL-vs-Windows). ADR-0013 introduced the typed-event adapter contract and the phase-aware watchdog. The "bang series" of commits between `4759157` and `545ff5f` wired all four CLIs to that contract. After all of that landed, live hangs persisted with a different shape: claude-code emits `system/init` plus 1-2 assistant text frames, then goes silent for 184 s, then is killed by the `OutputDelta` budget — *or* even earlier, killed in `SessionInitializing` at 31-33 s before any frame at all. The session file at `~/.claude/projects/<encoded-cwd>/<session-uuid>.jsonl` continues to grow during these silences (when one exists), which is the empirical evidence for the pipe-buffer hypothesis. The 12+ logs surveyed for this ADR all show kills clustered in `SessionInitializing` (32-33 s) and `OutputDelta`/`TurnInProgress` (61-65 s); none in `ToolExecuting` (180/600 s budget). Anthropic's `rate_limit_event allowed_warning` immediately precedes most hangs, suggesting API-side backpressure under load.

**Non-goals.**
- Building our own Anthropic API client. ADR-0012 still holds: the subscription-installed CLI is the execution engine, not a raw model API.
- Driving claude over a PTY. ADR-0011 caveat: claude `-p` exits with code 1 when it detects `stdin = TTY`. PTY remains usable for Codex / Gemini / Copilot interactive paths but is the dead end for headless claude.
- Increasing the `OutputDelta` budget further. The watcher sample `repository-hygiene-accepted-task-commits` lived 1307 s with multiple sub-budget pauses; increasing the per-pause budget would mask broken runs without helping the legitimate-hang-during-API-stall case. The right knob there is the rate-limit-aware budget bump (next ADR).
- Wiring the heartbeat helper inside this ADR. The helper is shipped as a unit-tested utility; its lifecycle integration in `CliExecutionServiceBase` requires a small per-jobKey state machine that is best done in a dedicated commit with its own integration test. Tracked as a follow-up.

**Reasoning style.** Tune budgets to match the empirical phase distribution, not the theoretical floor. The pattern analysis (`docs/research/wsl2-vs-windows-decision-2026-05.md` (retired 2026-07-19; see [operations/setup/linux-runner-host.md](../../../operations/setup/linux-runner-host.md)) sets the philosophy; the May 6 hang survey extends it) is the load-bearing input — without it the budgets read as guesses. Ship one defensive class change (`Unknown` as activity) so an adapter-coverage gap in any future CLI does not punish the run. Surface repeat-killed jobs loudly because invisible failure is the worst failure mode.

**Implementation pointers.** [`backend/Services/Runner/PhaseAwareWatchdog.cs`](../../../backend/Services/Runner/PhaseAwareWatchdog.cs) (`SessionInitializing` budget, comments cite this ADR); [`backend/Services/Cli/RunPhaseTransitions.cs`](../../../backend/Services/Cli/RunPhaseTransitions.cs) (`IsActivitySignal` adds `Unknown`); [`backend/Services/Runner/ProjectRunner.cs`](../../../backend/Services/Runner/ProjectRunner.cs) (`AppendToolCallLog`, `JobKeyToFolderPath`, `sameJobRepeated` branch in finalization); [`backend/Services/Cli/ClaudeSessionHeartbeat.cs`](../../../backend/Services/Cli/ClaudeSessionHeartbeat.cs) (helper shipped, wiring deferred); [`backend.Tests/Runner/PhaseAwareWatchdogTests.cs`](../../../backend.Tests/Runner/PhaseAwareWatchdogTests.cs::SessionInitializing_BudgetIs60And120); [`backend.Tests/Cross/RunPhaseTransitionsTests.cs`](../../../../backend.Tests/Cross/RunPhaseTransitionsTests.cs); [`backend.Tests/Agents/ClaudeSessionHeartbeatTests.cs`](../../../../backend.Tests/Agents/ClaudeSessionHeartbeatTests.cs).

**Open follow-ups.**
- Wire `ClaudeSessionHeartbeat` into `ClaudeCliService.MapLineToRunEvents`: capture `cwd` per `jobKey` at `BuildStartInfo`, instantiate the watcher on `SessionStarted`, dispose on `ProcessExited` / `Killed`. Acceptance: a synthetic test where stdout is buffer-stuck for 90 s but the session file gets appended every 10 s should NOT trigger the watchdog kill.
- Rate-limit-aware budget multiplier: when `RateLimitObserved.status == "allowed_warning"` was seen in the last 60 s, double the `HungSeconds` for `OutputDelta` and `TurnInProgress`. Acceptance: a synthetic test where a rate-limit warning fires followed by 200 s of silence should NOT kill (currently 180 s does).
- Codex parity smoke: confirm the same per-phase budget table applies sensibly to `CodexEventAdapter`-driven runs. The adapter already exists; a `RUN_CLI_INTEGRATION=1` codex spawn under the new budgets should pass without regression.

**Status.** Accepted as the May-2026 hang-survey response. The two follow-ups above are the next iteration; both are tractable in isolation.

---

## ADR-0031 - Update Service end-to-end pipeline with verification, snapshots, and rollback (2026-05-08)

**Decision.** The Update Service grows from a 4-step shell (`pause → pull → restart → resume`) into a 9-phase pipeline with structured artefacts at every stage. The block-modal stays mounted across the entire pipeline; phase transitions are explicit and FE-visible. A new `verifying-after-restart` phase (phase 6) replaces the single `/healthz=200` check with a six-step matrix; ANY failure flips the run to `phase=failed` with a typed `verificationFailures` array. A `rolling-back` phase exists as an explicit branch when verification fails. Each run writes a per-run folder under `<workspace>/logs/update-service-runs/<run-id>/` containing pre/post snapshots, captured stdout/stderr, a JSONL verification stream, and a human-readable `summary.md`. The legacy `<workspace>/logs/stable-updates.jsonl` row keeps its old shape with new optional fields appended; old consumers stay green.

The 9 phases: `preparing` (snapshot pre-state) → `pausing-runners` → `pulling` (`git fetch && git pull --ff-only`) → `building` (`npm install` only when `frontend/package-lock.json` changed in the pulled diff) → `restarting` (`stop-stable.sh` + `start-stable.sh DETACH=1`) → `verifying-after-restart` (six checks, all must pass) → `resuming` (restore each project's pre mode) → `done` (write post-snapshot + summary, append history) → `idle`. Failure of any phase routes to `failed`, with rollback as opt-in (env `ATP_UPDATE_AUTO_ROLLBACK=1`) or operator-triggered (`POST /update/rollback { runId }`).

The verification matrix:

| Step | Pass criterion |
|---|---|
| `healthz-stable` | 5× `GET /healthz` with 3 s spacing, all 200 + body `"ok"` |
| `runner-status` | 200 + every project from the pre-snapshot present |
| `jobs-grouped` | 200 + JSON parses |
| `clients` | 200 + at least 1 client (the `local-default` invariant) |
| `cli-quota` | 200; degraded payload acceptable |
| `db-touch` | `POST /api/_internal/probe` round-trips its sentinel; the endpoint has its own gate (`UpdateService:ProbeEnabled`, open by default where the Stable update contract is installed) and returns 404 otherwise |

The bar is intentionally strict: 5 of 6 still flips to `failed`. Soft-passing this would defeat the whole point - the live evidence on 2026-05-06 was a `phase=done` reported while a hosted service had just crashed seconds later. Loud failure beats silent success.

The block-modal stays mounted while `phase ∈ {preparing, pausing-runners, pulling, building, restarting, verifying-after-restart, resuming, rolling-back}` - everything except `idle`, `done`, `failed`. After `done`, the block-modal dismisses on a 1 s hold; a green completion strip lingers for `DoneLingerSeconds` (default 60 s, driven by `lastRunFinishedAt`) so a previously-idle FE that started polling at 30 s cadence still observes the success. When `lastRunHeadAfter !== lastRunHeadBefore` the strip surfaces a "Reload" button - the explicit cure for the broken-HMR symptom seen on 2026-05-06, where HMR-swapped Angular components had orphaned click handlers and the user had no in-app signal that a hard reload was required.

**Context.** Phase 1+2 of the Update Service shipped in commits `46f3b8f`, `2e89ee1`, `ca2aa06`. The 4-step shell returned `phase=done` after a single `/healthz=200`. On 2026-05-06 the user observed that stable backend printed `/healthz=200` once, the orchestrator marked `status=ok`, and a hosted service crashed seconds later - the user found the backend dead while the Update Service confidently claimed success. Separately, an update that completed in 165 s flipped `done` faster than the FE's 30 s idle poll, so the block-modal sometimes never mounted during a real run, leaving HMR-swapped Angular components broken with no clear signal that a hard reload was required. ADR-0021 (stable does not restart itself) and ADR-0030 (watchdog tuning + loud-failure routing) frame why this layer matters: there is no other process watching the Update Service, so its self-proof has to be inside the run itself.

**Non-goals.**

- Watchdog process. The pipeline runs in the existing UpdateService process; spawning a watchdog adds a third lifecycle layer with its own supervision needs.
- Automatic rollback by default. Rollback hides bugs - if verification failed once, the most informative state is the failed state, not a silently-restored one. Auto-rollback is opt-in via env flag; manual rollback is the default expectation.
- Partial verification (5 of 6 passes still soft-fails). The whole point of the strict bar is that any single sentinel breakage means the run lied; covering it up with "mostly ok" reproduces the original failure mode.
- Mid-pipeline cancellation by the operator. The block-modal has no cancel button. Stop / start / rollback are explicit operator actions taken AFTER a run finishes (or fails); during a run the orchestrator owns the lifecycle.
- Per-job dependency analysis (e.g. compute which projects need restarting based on file diff). The pipeline restarts the whole stable backend; this matches ADR-0021's "external watcher restarts at quiet boundaries".
- New SignalR push for phase transitions. The FE already polls `/update/status` every 2 s during a run; adding a push channel would duplicate the surface. The existing `IsRunning` poll cadence covers all phase transitions.

**Reasoning style.** Operationalise the AGENTS.md "Regression-proofing: data, then five-whys, then test-then-fix" workflow at the pipeline layer. Every successful update writes the full run folder; every failed update writes the partial run folder up to the failure point. A future drift between dev and stable is observable in `O(seconds)` from `<workspace>/logs/update-service-runs/` rather than reconstructed from chat. The verification matrix mirrors the load-bearing surface of the main backend: if the matrix passes, the user-visible app works; if it fails, we know which surface failed and can fix the right thing instead of restarting and hoping.

**Implementation pointers.** [`update-service/UpdateOrchestrator.cs`](../../../../update-service/UpdateOrchestrator.cs) (9-phase pipeline, rollback, summary writer); [`update-service/UpdateVerifier.cs`](../../../../update-service/UpdateVerifier.cs) (six-check matrix, pure `EvaluateChecks` exposed for tests); [`update-service/RunFolder.cs`](../../../../update-service/RunFolder.cs) (per-run artefact writer, separate `verification.jsonl` + `rollback-verification.jsonl` streams); [`update-service/Models.cs`](../../../../update-service/Models.cs) (typed contract: `UpdateStatus`, `UpdateRunSnapshot`, `VerificationCheck`, `VerificationFailure`, `RollbackResult`); [`update-service/Program.cs`](../../../../update-service/Program.cs) (`POST /update/rollback`); [`backend/Features/Diagnostics/InternalProbeEndpoints.cs`](../../../../backend/Features/Diagnostics/InternalProbeEndpoints.cs) and [`InternalProbeGate.cs`](../../../../backend/Features/Diagnostics/InternalProbeGate.cs) (`/api/_internal/probe` and its gate); [`frontend/src/app/features/update/components/update-block-modal/update-block-modal.component.ts`](../../../../frontend/src/app/features/update/components/update-block-modal/update-block-modal.component.ts) (phase labels); [`frontend/src/app/features/update/components/update-banner/update-banner.component.ts`](../../../frontend/src/app/features/update/components/update-banner/update-banner.component.ts) (60 s green linger, hard-reload affordance, manual rollback button + delayed-rollback run-id picker driven by `/update/history`); [`frontend/e2e/update-pipeline-ux.spec.ts`](../../../frontend/e2e/update-pipeline-ux.spec.ts) (mocked phase-label / done-toast / failed-banner-picker contract); [`docs/app/schemas/update-run-snapshot.schema.json`](../../schemas/update-run-snapshot.schema.json); [`docs/app/schemas/update-run-verification.schema.json`](../../schemas/update-run-verification.schema.json).

**Revision (2026-05-15).** Two reissue items from the 2026-05-11 human review landed under this ADR rather than as a separate decision: (a) the rollback path now re-runs phases 5+6+7 - stop+reset+start, the full strict 6-check verification matrix, and the per-project mode resume - so a rollback that brings the backend up but leaves a sentinel surface broken is reported as `rollback.status=failed` with its own `verificationFailures`; rows go to `rollback-verification.jsonl` to keep the forward and rollback streams separable. (b) The failed banner now exposes a small "Other runs…" picker that lists recent failed runs from `/update/history`, so a delayed manual rollback survives a page reload or a subsequent run that overwrote `currentRunId`. The two remaining reissue items (full `WebApplicationFactory<Program>`-driven integration suite, plus a `@billable` live phase-label probe) are filed as a follow-up task: see `update-service-integration-tests-and-live-probe` (queued in `2-ready`).

**Revision (2026-07-11).** Update status no longer treats the static `VERSION` file or the stable checkout HEAD as proof of what is running. The loaded backend exposes `/api/system/version`, derived from its assembly commit metadata and deployed assembly timestamp, with optional `ATP_DEPLOY_SHA` and `ATP_DEPLOYED_AT` overrides for packaged deployments. The Update Service publishes that runtime identity separately from `origin/main` and `origin/develop`, including commit timestamps and ahead/behind counts relative to the running commit. The Update Center renders all three identities and their delta. This makes every rebuilt merge produce a distinct display version while preserving the static version only as a compatibility fallback before the runtime probe succeeds.

**Revision (2026-07-12).** Assembly timestamps and moving branch heads are no longer release identity. Stable consumes an immutable tagged `build-manifest.json` containing Agent Studio plus exact CAR and CAC provenance and integrity. The release gate compares running, installed, candidate, and latest-approved identities and classifies same-version, upgrade, downgrade, or divergence, including offline comparison from cached immutable metadata. Dirty, untagged, tag/version-mismatched, package-mismatched, and same-version/different-artifact candidates are refused. Restart verification must compare the complete runtime identity with the intended manifest, while rollback retains the prior manifest and artifact. Pre-contract installations surface explicitly as dirty `untagged` legacy builds. The operational contract is [`docs/operations/stable-release-contract.md`](../../operations/stable-release-contract.md).

**Revision (2026-09-17).** The verification matrix is part of the preflight, not only of the post-restart phase. Every phase-6 step declares what it needs from the running instance, and `GET /update/preflight` probes those preconditions before an update is allowed. A step whose endpoint answers 401/403/404 is a durable configuration failure that a restart reproduces, so it refuses the run with an actionable error; every other unmet precondition is reported without refusing, because the update may be the repair and phase 6 owns its own retry budgets. The `db-touch` sentinel no longer depends on a DevTools flag: it has its own gate (`UpdateService:ProbeEnabled`) that is open by default wherever the Stable update contract is installed, while the DevTools SSE stream keeps its separate flag and stays closed on Stable. Driver: run `0649a4e0` (17.09.2026, v0.6.0 to v0.7.0) failed `db-touch` with http=404 on a default Stable after the stack had already been stopped, restored, rebuilt and restarted, and the failure then drove the rollback path underneath the already-running new backend.

**Revision (2026-09-13).** Dependency identity and restore paths are project-owned. The generator and Update Service read the `release.identity` and `release.restore` rules from `.agent-studio/project.yml` at the tagged candidate commit instead of assuming product-wide lock-file paths. A rule uses either a committed lock file or an exact version plus registry integrity. A missing rule is a hard preflight failure. Agent Studio selects lock-file identity for CAR and CAC, restores its backend with NuGet locked mode, and removes the Angular optimizer cache after the npm restore.

**Status.** Accepted.

---

## ADR-0032 - Contract-bounded agents and loop guards (2026-05-07)

**Decision.** When an LLM is invoked to interpret evidence on behalf of the orchestrator (failure analysis, drift classification, evidence summarization), the call sits between a typed input contract and a typed output contract. The rule engine, not the agent, decides the next action by mapping `(category, confidence)` from the output contract through a deterministic table. Cost and progress are bounded by an explicit two-sided guard: a Pre-Guard refuses the call when budget is exhausted; a Post-Guard refuses the action when the same slug plus category has cycled more than N times. Every loop class is registered in [`docs/system/contracts/loop-inventory.md`](../../contracts/loop-inventory.md) and verified by CI tests.

**Context.** ADR-0002 established that prompt instructions are not load-bearing; sentinels are. ADR-0017 added a supervisor that advises but does not act. The next layer up needed an answer too: when we deliberately invoke an LLM to interpret a failure, and we will because some signals are too rich for sentinels, we need the same discipline. The 2026-05-06 incident proved the cost of the gap: a single broken `claude.exe` quietly drained 22 jobs from the `2-ready` lane through `3a-failed-pickup` in 13 minutes because the runner had no diagnosis layer at all. "No diagnosis" is operationally worse than "diagnosis with hard guardrails", but only if the diagnosis cannot itself become the failure mode.

**Non-goals.**

- Letting the agent's `proposedAction` become the executed action without policy mapping. The agent classifies; the code decides.
- Free-form shell execution as part of self-heal. Self-heal commands are an allow-list keyed by stable string ids; arbitrary commands are rejected.
- An "agent supervisor" that watches another agent for loops. Loop guards are deterministic counters in code, not LLM judgment about whether things are looping.
- Hiding contract artifacts in memory. Both the input and the output contract are written to `<run-folder>/contracts/<step>-input.json` and `<step>-output.json`.
- Using ADR-grade weight for every place a rule engine talks to an LLM. The contract pattern applies wherever the LLM's answer can drive automation; one-shot UI hints (e.g. inline summarize) stay out.
- A recurrent "diagnose the diagnosis" agent. If the first diagnosis hits the Post-Guard, the next step is human review, not another LLM call.

**Reasoning style.** Every agent invocation is treated as a structured RPC: input schema in, output schema out, deterministic dispatch on the output's typed fields. The agent's role is interpretation, not control. When a new loop is opened (any new place where work can re-enter itself), the developer adds an inventory entry, a budget constant, and a breaker test in the same commit. CI enforces the trio. A weekly `[Trait("Category","Weekly")]` architecture test uses an LLM to scan recent diffs against the inventory and proposes new candidate loops; the proposal is itself a contract output, reviewed by a human, never auto-applied.

**Implementation pointers.** [AGENTS.md](../../../../AGENTS.md) "Contract-bounded agents and loop guards"; [docs/system/contracts/agent-contract-pattern.md](../../contracts/agent-contract-pattern.md) (foundational doc with diagram, schemas, worked example); [docs/system/contracts/loop-inventory.md](../../contracts/loop-inventory.md) (registry + per-entry test pointer); first worked example follows ADR-0028 dead-letter at `3a-failed-pickup` (diagnostic agent reads `pickup-failure-context.json`, writes `pickup-failure-diagnosis.json`); marketing positioning in `agent-studio-marketing/06-website-planung/deterministische-guardrails-um-agenten.md`.

**Status.** Accepted.

---

## ADR-0033 - Optimise for runtime, not initial bundle size (2026-05-09)

**Decision.** The frontend perf budget targets runtime cost (steady-state CPU, memory, render time, scroll smoothness, click-to-paint) and explicitly does not target initial JavaScript bundle size. Initial-bundle limits in `angular.json` are raised to a generous ceiling (5 MB) so the budget is a sanity check against accidental boot-time bloat, not an active compression pressure. Lazy-loading remains a fine pattern when it improves a specific runtime path (open the Git pane → load diff2html), but it is never required just to keep the initial bundle small.

**Context.** Cycle 7 of the perf overhaul started installing `@angular/cdk/scrolling` for kanban virtualization. The pre-Cycle-7 `angular.json` had a 1.05 MB initial-bundle hard limit and the bundle was already 1.36 MB (warning, then error). This forced bundle-shrinking work that distracts from the actual perf goal: the app loads once per session and then runs for hours. Initial JS size is paid for once at app start; render cost, change-detection cost, polling cost, and DOM size are paid for every tick the user has the tab open. Optimising the wrong axis is worse than not optimising.

The product context reinforces it: agent-orchestrator is an always-on workbench (Stable + Dev each loaded as a PWA, often kept open all day), not a public web property where time-to-interactive on a cold visit is the dominant metric. There is no SEO ranking pressure, no ad-funnel conversion gate, no LCP target tied to revenue. The user will always pay the boot cost once, and load-pitting / preload of common surfaces can soak it without affecting the perceived runtime.

**Non-goals.**

- A bundle budget tight enough to refuse a runtime-helping dependency (e.g. `@angular/cdk` for virtual scrolling, ag-grid for a dense data table, monaco for an editor). Adding these is fine when they shave runtime; we do not gate them on KB.
- Code-splitting the kanban shell for first-paint optics. The board is the home screen; loading it lazily would only add a transition flicker.
- Tree-shake-driven refactors of legacy code purely to reduce import surface. We refactor when a runtime hot path needs it.
- Service-worker pre-caching as a substitute for actual runtime perf work. Pre-caching makes a slow boot feel less slow on the second visit; it does not make the running app smoother.
- Aggressive `import()` on routes the user always opens. Lazy-loading the per-tab/per-panel surfaces that the user uses every minute trades steady-state perf for one cold-load latency, the wrong direction.

**Reasoning style.** Optimise for the metric the user pays for during the time they are using the app, not the metric they pay for once. Two questions to apply:

1. *Per session, how often does the cost fire?* Boot = 1×. Polling tick / scroll frame / change detection = 100,000×. The 100,000× metric wins.
2. *Does the optimisation help the steady state?* If it only helps the first few seconds and never again, defer it.

This frames bundle bloat as a cost to monitor (we still want to notice if a dep adds 5 MB unintentionally) but not to optimise against unless a runtime path needs the same dep removed.

**Implementation pointers.** [`frontend/angular.json`](../../../../frontend/angular.json) production budgets (`initial maximumError` raised to 5 MB, `maximumWarning` to 3 MB); [`docs/quality/frontend/performance.md`](../../../quality/frontend/performance.md) (frontend playbook anchored to the same axis: visibility-aware polling, bounded buffers, OnPush, virtualization). The Cycle 7 stress measurement infrastructure ([`frontend/e2e/perf-stress.spec.ts`](../../../frontend/e2e/perf-stress.spec.ts)) measures the runtime axis directly: initial-render is one of seven metrics, the other six (DOM count, JS heap, scroll FPS, longtask budget over idle window, click-to-visible, network bytes) are all steady-state.

**Status.** Accepted.

---

## ADR-0034 - Component-size budget + service-extraction doctrine (2026-05-09)

**Decision.** Single-file Angular component files target ≤ 600 LOC, hard cap "must split" at 2000 LOC. Long-lived state (filters, selected job, viewport mode, draft buffers, polling state) lives in injectable services with signal exposure, NOT in the root component. New feature work that would add fields to a mega-component instead lands in (or extracts) a sibling service. Service files target ≤ 600 LOC; types-only files (interfaces) are exempt. The full audit and ranked extraction plan lives in [docs/quality/frontend/audits/architecture-review-2026-05-09.md](../../../quality/frontend/audits/architecture-review-2026-05-09.md).

**Context.** Cycle 7 of the perf overhaul (commits beginning at `c38fb54`) found that the components struggling under load were the same ones that had grown past the point one human can hold in their head. `app.ts` at 4734 LOC owns 170 fields/methods and 32 signals; `job-detail.ts` at 2449 LOC has been gradually split but still owns ~30 layout-state fields. The runtime fixes (OnPush, virtual scroll, memoization) bought 60 FPS at 2000 chat lines, but every future feature that lands in those files compounds the maintainability tax that gave us the perf problem in the first place. ADR-0033 fixed the bundle-budget axis; this ADR fixes the source-file-size axis.

The user's explicit request on 2026-05-09: *"Komponenten-Größe noch mal im Blick behalten, damit die ganze Software noch ein bisschen wartbar wird."*

**Non-goals.**

- A lint rule that fails CI on file size. The cap is a review bar, not a wall; a 700-LOC component that genuinely is one cohesive widget is fine.
- A state-management library (NgRx, signals-store, etc.). The code already uses signals + injectable services well; a library would be net negative until we have multiple bounded contexts that need to share derived state.
- Module boundaries via `nx` or library projects. Today the app is one Angular project; the size justifies splits but not a multi-project workspace, which would slow iteration without a corresponding payoff.
- A "rewrite" PR that splits everything at once. The plan is one PR per Tier 1 service extraction so each lands with a clear before/after diff.
- Co-locating template, style, and spec into a `*.component.{ts,html,scss,spec.ts}` quartet. Inline templates and inline styles are fine; they help OnPush + signals work without extra `markForCheck` paperwork.

**Reasoning style.** Two questions to apply when sizing a component:

1. *Can a new contributor find the state for any feature in this file's directory without grepping?* If they have to search a 4000-line file to find where a filter is stored, the file is too big.
2. *Is a feature change one PR with a small diff, or a rewrite of a god-component?* If the same five files always show up in every PR, the abstraction is wrong.

Polling, bounded buffers, and visibility-aware timers are already enforced by [`docs/quality/frontend/performance.md`](../../../quality/frontend/performance.md) (the frontend perf playbook); this ADR adds the structural pair to that doctrine. Together: tiny components doing one thing, polling that pauses when invisible, services owning the state that survives across views.

**Implementation pointers.** [`docs/quality/frontend/audits/architecture-review-2026-05-09.md`](../../../quality/frontend/audits/architecture-review-2026-05-09.md) (the audit + ranked extraction plan with per-file Tier 1/2/3 targets); [`docs/quality/frontend/performance.md`](../../../quality/frontend/performance.md) (perf rules that pair with this ADR); the existing per-job-detail polling services (`cli-output-poll.service`, `git-pane.service`, `claude-session-poll.service`, `run-timeline-poll.service`, `session-events-poll.service`, `screenshots-poll.service`, `hygiene-strip` polling) are the reference shape for service extraction.

**Status.** Accepted.

---

## ADR-0035 - Orchestrator chat uses canonical scope sessions with visible memory (2026-05-17)

**Decision.** The persistent Orchestrator Chat is the user-facing surface for the existing canonical orchestrator session of its scope: the global orchestrator for board-level chat and the project orchestrator for project-level chat. It is backed by a durable event log and an inspectable memory snapshot. Forks are explicit, short-lived research or recovery branches that report back to the canonical session; they do not become peer orchestrators.

**Context.** The user wants an optional always-available orchestrator chat that feels alive across days, can explain what happened in the software, understands the application it controls, and can eventually steer the app. The central ambiguity was whether the chat should be a separate instance, whether each app needs two orchestrators, and whether "keeping it alive" means pinging a model. Existing ADRs already established per-project long-lived sessions (ADR-0007) and a global orchestrator above them (ADR-0009). This decision connects those sessions to the chat surface and adds the missing memory contract.

**Non-goals.**
- A second peer project orchestrator just for chat. The chat talks to the canonical project orchestrator so there is one owner of project memory and decisions.
- A permanently running model process. Continuity comes from session id, event log, and memory snapshot; the CLI process may start and exit per interaction.
- Blind keep-alive pings. Local freshness checks are fine; LLM calls should happen for user questions, auto-mode decisions, or meaningful memory refreshes.
- Hidden memory. The memory snapshot must be visible, refreshable, and rebuildable from local evidence.
- Free-form UI automation. The orchestrator can control the app only through typed actions validated by normal backend policy.
- Forks that silently replace the canonical session. Forks produce evidence or proposals that the canonical orchestrator may absorb.

**Reasoning style.** Treat user trust as a context observability problem. The user does not need a model process that never sleeps; they need to know which orchestrator they are talking to, what it remembers, where that memory came from, what it decided, and which app action it is proposing. Use deterministic memory assembly first, then model judgment only where compression or reconciliation adds value.

**Implementation pointers.** [docs/concepts/orchestrator-chat.md](../../../concepts/orchestrator-chat.md) for product shape, memory model, first slice, and open questions; [README.md](../../../../README.md) "Persistent orchestrator chat"; [ROADMAP.md](../../../../ROADMAP.md) "Persistent Orchestrator Chat"; [docs/quality/design-principles.md](../../../quality/design-principles.md) "The orchestrator has visible memory"; existing session primitives in [backend/Services/Runner/OrchestratorSession.cs](../../../backend/Services/Runner/OrchestratorSession.cs), [backend/Services/Runner/GlobalOrchestratorSession.cs](../../../backend/Services/Runner/GlobalOrchestratorSession.cs), and [backend/Services/Runner/OrchestratorLog.cs](../../../backend/Services/Runner/OrchestratorLog.cs).

**Status.** Accepted.

---

## ADR-0036 - Session mechanics render as timeline events, not primary chat objects (2026-05-17)

**Decision.** The Orchestrator Chat UI treats CLI session continuity mechanics as compact, expandable timeline events attached to the conversation, while the primary chat object remains the canonical Global or Project conversation.

**Context.** The current chat panel can expose many rows such as "You steered; Orchestrator responded". Those rows are valuable audit evidence, but when shown as the main surface they make the product feel like a session registry instead of a continuous project conversation. The user wants a durable chat on the project with strong search and context. Session chains, recoveries, steering handoffs, and auto-loop decisions should be visible, but visually subordinate.

**Non-goals.**
- Hiding session evidence. Every event remains expandable and traceable to raw logs or event records.
- Treating each technical session or recovery as a separate top-level conversation.
- Moving continuity evidence out of the product into backend logs only.
- Collapsing real semantic content. User requests, orchestrator answers, agent replies, warnings, and action proposals remain messages.
- Building a separate "session view" before the conversation-first surface exists. A technical view may come later, but it is not the primary entry point.

**Reasoning style.** Separate meaning from transport. The user cares about the project story: intent, decisions, evidence, search hits, and next actions. Session ids, recovery markers, and steering labels are still important, but they explain how continuity was maintained. They should behave like audit annotations that can be expanded when needed, not like the main narrative.

**Implementation pointers.** [docs/concepts/orchestrator-chat-redesign-handoff.md](../../../concepts/orchestrator-chat-redesign-handoff.md) "Session Events Become Bubbles"; [docs/concepts/orchestrator-chat.md](../../../concepts/orchestrator-chat.md) "Session Events Versus Conversation"; existing session-event polling in [frontend/src/app/components/job-detail/session-events-poll.service.ts](../../../frontend/src/app/components/job-detail/session-events-poll.service.ts); existing protocol pane chat and session chip in [frontend/src/app/components/job-detail/protocol-pane/protocol-pane.component.ts](../../../frontend/src/app/components/job-detail/protocol-pane/protocol-pane.component.ts).

**Status.** Accepted.

---

## ADR-0042 - Workspace + project identity registry; WatchPaths demoted to bootstrap (2026-05-24)

**Decision.** Workspaces and projects become first-class records with sequential identifiers (`PROJ-001`, `PROJ-002`, ...) persisted under `<TaskRepository>/.metadata/{workspaces.json,projects.json}`. Workspaces are pure metadata (no folder per workspace); projects are records that reference a `StorageLocation` on disk. The legacy `WatchPaths` block in `appsettings.Local.json` is downgraded to a **bootstrap discovery source**: at boot, any entry under `WatchPaths` is auto-registered in the project registry if no record points at the same `StorageLocation` yet; once a registry record exists, that record is the source of truth and `WatchPaths` is ignored for that project on subsequent boots. New per-project task keys (the F33 counter formerly stored in sidecar `.task-counter.json` files) move onto the project record as `NextTaskKeySeq`, monotonic and per-project.

**Context.** The product was addressed end-to-end by `watchPath` strings: the URL query param `?watchPath=...`, the in-memory job index, drag-and-drop targets, settings dialogs. That coupling meant renaming or moving a project's folder broke addressing, two projects could not share a display name, and there was no place to hang per-project metadata (color, default CLI, default model, archived flag, sort order, workspace membership). It also forced operators to edit a gitignored config file to add or rename a project. The registry separates identity (PROJ-NNN, immutable) from naming (DisplayName, editable) and from storage (StorageLocation, editable). Workspaces give the UI a grouping primitive without committing the filesystem to nested folders that would re-create the renaming problem one level up.

**Non-goals.**
- A folder-per-workspace layout on disk. Workspaces are metadata; mapping a project to a different workspace is a JSON edit, never a `Directory.Move`.
- Multi-user workspace sharing, workspace templates, or cross-workspace search. These remain out of scope.
- Hot-reloading `appsettings.Local.json` `WatchPaths` changes into the registry. The bootstrap pass only adds; it never removes records when a `WatchPaths` entry disappears.
- A worktree per project or per workspace.
- Migrating every consumer to the new identifiers in a single change. The cutover is staged so that today's WatchPath-keyed endpoints keep working until each consumer is moved.

**Reasoning style.** Identity is immutable; naming and grouping are mutable. Every load-bearing reference (jobKey, runner pin, persisted client state) should resolve through the immutable id, while user-facing surfaces render the current display name. Bootstrap-from-config is acceptable as long as the registry, not the config, is the long-lived source. When a config edit and a registry record diverge, the registry wins and a structured log warns the operator.

**Implementation pointers.** [backend/Services/Registry/WorkspaceRegistry.cs](../../../backend/Services/Registry/WorkspaceRegistry.cs); [backend/Services/Registry/ProjectRegistry.cs](../../../backend/Services/Registry/ProjectRegistry.cs); [backend/Services/Registry/RegistryBootstrap.cs](../../../backend/Services/Registry/RegistryBootstrap.cs); [backend/Services/Registry/ShortCodeGenerator.cs](../../../backend/Services/Registry/ShortCodeGenerator.cs); [backend/Services/Jobs/JobKeyResolver.cs](../../../backend/Services/Jobs/JobKeyResolver.cs); [backend/Models/RegistryModels.cs](../../../backend/Models/RegistryModels.cs); [backend/Endpoints/RegistryEndpoints.cs](../../../backend/Endpoints/RegistryEndpoints.cs); boot wiring in [backend/Program.cs](../../../backend/Program.cs) (`RegistryBootstrap.Run`); the registry tests in [backend.Tests/Projects/WorkspaceRegistryTests.cs](../../../../backend.Tests/Projects/WorkspaceRegistryTests.cs), [backend.Tests/Projects/ProjectRegistryTests.cs](../../../../backend.Tests/Projects/ProjectRegistryTests.cs), [backend.Tests/Projects/RegistryBootstrapTests.cs](../../../../backend.Tests/Projects/RegistryBootstrapTests.cs), [backend.Tests/JobKeyResolverTests.cs](../../../backend.Tests/JobKeyResolverTests.cs), [backend.Tests/Projects/ShortCodeGeneratorTests.cs](../../../../backend.Tests/Projects/ShortCodeGeneratorTests.cs).

**Current state (2026-05-24).** F45a (read surface + boot-time auto-discovery) shipped first via the crash-recovery commit. F47 (this ADR) ships F45b on top: workspace + project mutation endpoints (`POST /api/workspaces`, `PUT /api/workspaces/{id}`, `DELETE /api/workspaces/{id}`, `PUT /api/projects/{PROJ-NNN}/displayName | /shortCode | /color | /workspace | /archived`), the matching registry mutation methods + tests, the interactive Settings-panel "Workspaces" section in the studio shell (create / rename / color / reorder / delete with confirmation), the Project-Hub "Manage Project" actions (rename, short-code, color, workspace move, archive), and the WatchPaths-divergence warning in `RegistryBootstrap` so an operator who hand-edits `appsettings.Local.json` after the registry exists sees the conflict in the backend log. F45c (per-project task-key floor backfill, jobKey-format migration, optional folder restructure under `projects/PROJ-NNN/jobs/<shard>/<slug>/`) and F46 (frontend explorer tree migration off `WatchPathEntry` and onto the registry types) remain queued; the rest of the consumers (jobKey resolution, `?watchPath=` query param) keeps working unchanged during the cutover.

**Amendment (2026-07-28).** Legacy WatchPaths bootstrap eligibility is
tightened from "any unmatched entry on every boot" to "only when
`projects.json` was absent at the registry's initial load." An existing empty
file remains authoritative. An existing file that cannot be deserialized now
aborts startup through `ProjectRegistryLoadException` and
`project-registry-load-failed` instead of exposing an empty list. Before a
registry persist reduces the project count, the previous file is copied to
`projects.json.quarantine-<UTC timestamp>` and the count change is logged as
`project-registry-shrink-quarantined`. This amendment makes the registry's
source-of-truth role fail-closed after the 2026-07-28 legacy-reseed incident.

**Amendment (2026-08-26).** Initial WatchPaths discovery now treats a repeated
display name on a different storage path as a bootstrap collision. The first
discovered project remains authoritative; the later entry is skipped with a
`registry-bootstrap-watchpath-name-collision` warning that names both storage
paths. This closes the PROJ-017 incident, where a second Quality Studio
WatchPaths entry could become an unconfigured, taskless registry project even
though PROJ-016 already owned that operator-facing identity.

**Status.** Accepted; F45a + F45b implemented and fail-closed persistence
amended 2026-07-28, with bootstrap name-collision protection added 2026-08-26.
F45c (folder restructure / jobKey migration) and F46
(frontend explorer tree on registry) tracked separately.

---

## ADR-0043 - Regression Radar: deterministic spec-change classification per task (2026-05-27)

**Decision.** Every task's spec-file changes are classified as intended, at-risk, or drift using deterministic git-diff heuristics. The radar is an on-demand read surface in the task detail Overview tab, not a per-poll kanban overlay.

**Context.** Agents routinely modify test files during task execution. Some changes are legitimate (new specs, assertions updated alongside implementation changes), while others are suspicious (assertion values changed without corresponding implementation changes, specs deleted without replacement). The operator wants a regression indicator that makes spec changes visible per task and distinguishes intentional from potentially regressive changes.

**Non-goals.**
- LLM-based classification. The heuristic is deterministic: file status (A/D/M/R), companion-file co-change detection, and replacement-file matching. Prompt-parsing for scope matching is deferred to a follow-up.
- Per-card kanban indicator in V1. Computing the radar requires a git diff per job; running this for every card on every 5s poll cycle would be O(N) git processes per poll. The V1 surface is the task detail Overview tab, fetched on-demand when the user opens the detail view. A board-card indicator needs a cached summary (stored on the job or computed async) and is tracked separately.
- Spec-coverage manifest and CI gate. Enforcing mandatory spec coverage via a manifest file is a separate policy decision with its own bootstrapping cost. This ADR covers the visibility and classification surface only.
- Operator override persistence. The V1 classification is read-only. An override flow (at-risk to intended with justification) requires a new mutation endpoint and per-job storage; tracked as a follow-up.

**Reasoning style.** Observability first, enforcement later. Show the operator what changed before gating on what must exist. The same progression as the drift-control family: report surface first, then scored dimensions, then gates.

**Implementation pointers.** [backend/Services/RegressionRadar/RegressionRadarService.cs](../../../backend/Services/RegressionRadar/RegressionRadarService.cs) (classification engine); [backend/Services/RegressionRadar/RegressionRadarModels.cs](../../../backend/Services/RegressionRadar/RegressionRadarModels.cs) (typed result); [backend/Endpoints/Jobs/JobRegressionRadarEndpoints.cs](../../../backend/Endpoints/Jobs/JobRegressionRadarEndpoints.cs) (`GET /api/jobs/{id}/regression-radar`); [frontend/src/app/features/regression-radar/](../../../../frontend/src/app/features/regression-radar) (Angular feature module + component); [backend.Tests/Pipeline/RegressionRadarServiceTests.cs](../../../../backend.Tests/Pipeline/RegressionRadarServiceTests.cs) (unit tests for classification heuristics).

**Status.** Accepted; V1 (read-only radar in Overview tab) implemented. Board-card indicator, operator overrides, spec-coverage manifest, and CI gate tracked as follow-ups.

## ADR-0044 - Runner role and pickup lock: stable is the orchestrator, dev is the observed test-subject (2026-05-28)

**Decision.** Each backend boots with a process-wide pickup role (`Runner:Role` config, default inferred from `Environment:IsDev`). `orchestrator` runs the 5 s auto-pickup tick and is the production seat; `test-subject` skips the pickup branch of `ProjectRunner.TickAsync` so explicit `/api/jobs/{id}/start` calls are the only path a job can reach the CLI. Stable is `orchestrator`; dev is `test-subject`. A disk-backed `.pickup-lock.json` on the job folder (pid + hostname + role + backend name) is the cross-process belt-and-braces that survives a misconfigured role: a foreign live owner causes `RunCliAsync` to refuse the spawn with `ProjectBusy`. Operator-initiated `manual` / `paused` mode changes that arrive while tasks are active are *deferred*: the live mode stays at its `auto-*` value so those tasks are not interrupted, but auto-pickup admission closes immediately. The runner snapshots the active task set when the request arrives and applies the pending mode only after the last task in that snapshot finishes. It never refills a freed slot while the manual-side change is pending. `PUT /api/runner/{project}/mode` returns the typed `SetRunnerModeResponse`; runner status also exposes the remaining snapshot count and, when one task remains, its title so the lane pill can describe the drain concisely.

**Context.** The dev and stable checkouts under `agent-taskboard-devspace/` point at the same `agent-taskboard-workspace`. With dev's backend running and its runner on `auto-continuous`, both backends' pickup ticks saw the same `3-progress` folder and both decided to start it. Real-world consequences observed on 2026-05-28: duplicate CLI spawns racing on the same job folder, watchdog circuit-breakers cascading because the second spawn produced no usable output, mode-switch requests on dev returning 200 while the active job continued to run (the operator could not tell whether the flip had taken), and stable picking the same task immediately when finally flipped to auto. AGENTS.md "Dev backend lifecycle: Playwright-only" already named the policy ("dev offline by default; only Playwright fixtures bring it up"), but the rule lived in documentation only - no code path enforced it and no `start-dev.sh` warning surfaced it. The role concept replaces the documentation-only contract with a structural one: a `test-subject` backend that comes up for any reason (Playwright fixture, manual debugging, a `start-dev.sh` that the operator confirmed via env-flag) cannot accidentally race the orchestrator on a shared workspace because the pickup branch is unreachable.

**Non-goals.**
- Distributed lock services / external coordinators. The `.pickup-lock.json` file is the simplest primitive that works for the dev/stable same-host race this ADR solved. ADR-0052 and the runner lease contracts extend the execution model, but they do not turn this lock into Redis, ZooKeeper, or a global scheduler.
- Transparent multi-machine pickup with the old pid lock. The lock checks `Environment.MachineName` and refuses to verify a remote pid; any remote-runner topology must go through the explicit lease/runner contract, not by pretending a local pid proves cross-host ownership.
- Auto-failover. When stable is down, the dev backend does NOT promote to orchestrator. The role is a static config decision: an outage of stable is an operator intervention, not a runtime re-election.
- Killing in-flight tasks on a manual / paused request. The deferred-on-active semantics are deliberate: the operator's intent is "drain the tasks that are active now, then become manual", not "kill what is currently running". `POST /api/jobs/{id}/stop` is the explicit kill path; `PUT /api/runner/{project}/mode` to manual closes future auto-pick admission immediately.
- Surfacing the role anywhere except the runner status DTO. No new env probe endpoint, no new banner; the existing project tile mode-pill is the surface and grows a "TEST SUBJECT" variant for the dev backend.

**Reasoning style.** Structural enforcement first, advisory hardening second. The dev shell-script gate (`ATP_ALLOW_DEV_BACKEND=1`) and the boot-time warning log are about operator awareness; the role gate in `TickAsync` and the on-disk lock in `RunCliAsync` are what actually prevent the race. When both layers disagree (role says orchestrator, lock says foreign), the lock wins - it is the late-stage check closest to the spawn.

**Implementation pointers.** [backend/Services/Runner/RunnerRole.cs](../../../backend/Services/Runner/RunnerRole.cs) (enum + config resolver); [backend/Services/Runner/PickupLockFile.cs](../../../backend/Services/Runner/PickupLockFile.cs) (lock primitive with stale-detection); [backend/Services/Runner/ProjectRunner.cs](../../../backend/Services/Runner/ProjectRunner.cs) (`TickAsync` role gate, `RequestModeChange` deferred semantics, lock acquire / release in `RunCliAsync`); [backend/Services/TaskRunnerService.cs](../../../backend/Services/TaskRunnerService.cs) (config resolution + `RequestModeChange` typed entry point); [backend/Endpoints/RunnerEndpoints.cs](../../../backend/Endpoints/RunnerEndpoints.cs) (`PUT /api/runner/{project}/mode` typed response); [start-dev.sh](../../../../../start-dev.sh) (operator env-flag gate); [scripts/supervisor/dev-lifecycle.sh](../../../../scripts/supervisor/dev-lifecycle.sh) (Playwright fixture bypass); [backend.Tests/RunnerRoleAndModeTests.cs](../../../backend.Tests/RunnerRoleAndModeTests.cs) (test coverage).

**Status.** Accepted; role gate + deferred mode-switch + pickup lock implemented in this commit. Frontend pill rendering for the new `Role` / `PendingMode` fields, an e2e `runner-architecture.spec.ts` that drives dev + stable end-to-end through the lock conflict, and a `BackendName` mismatch warning on the status endpoint are tracked as follow-ups.

## ADR-0045 - Task processing as a first-class pipeline of pre-, core-, and post-steps (2026-05-29)

**Decision.** Task processing is modelled as an explicit `TaskPipeline` of three sections (`pre`, `core`, `post`) where each section holds typed `PipelineStep` records (kind, run-mode, depends-on, model override, idempotency, stub-slot flag). Phase 1 ships exactly one pipeline - `standard-task-pipeline` - derived from today's `3-progress -> 4-auto-review` flow: empty `pre`, single `core-agent-run` step, and a `post` section with the four aspect runs (`aspect-requirement-fit`, `aspect-code-quality`, `aspect-documentation-impact`, `aspect-tests-and-evidence`) executing in parallel, then a deterministic `post-git-commit-attribution` stub slot reserved for the follow-up task, and an `post-orchestrator-decision` step that consumes aspect verdicts. Each run is persisted as `pipeline-execution.json` in the job folder with per-step status, model, duration, and token counts. The wall-clock cost of the aspect block drops from sum-of-aspects to max-of-aspects.

**Context.** Today's `AspectRunnerService.RunAsync` ran the four aspects in a sequential `foreach`, so the wall-clock cost was `sum(perAspect)` even though each call is fully independent. The aspects already wrote their own `aspect-{id}.md` files, but there was no first-class concept that named the *pipeline* the orchestrator is executing - no place to attach per-step model overrides, no place for token aggregation per step, no place to slot in a future `git-commit-attribution` tool-step. The operator framing on 2026-05-28 was explicit: pre- and post-processing should be first-class, every step should be visible on the Overview with its own model + token usage, the pipeline should support per-step model selection in project settings, and parallel steps should actually run in parallel. Treating "the four aspects" as an unstructured implementation detail of `ReviewDecisionOrchestrator.ProcessDoneAsync` blocked all of that.

**Non-goals.**
- YAML-loaded pipeline definitions in Phase 1. The catalogue is a code constant (`PipelineCatalogue.Standard`). External YAML buys nothing while there is exactly one pipeline and would have to be co-versioned with the in-memory model.
- Cross-task pipeline sharing. Each task instantiates the pipeline; no global pipeline lifetime, no fan-in across tasks.
- Pipeline versioning / migration in Phase 1. The schema field exists on `TaskPipeline` but the runtime ignores it; migrations land when a v2 pipeline ships.
- Distributed step execution. Steps run in-process within one backend, bounded by a `SemaphoreSlim` cap matched to the catalogue's aspect count.
- Per-step failure rollback. A failed step stays failed; a re-run replaces the execution record. The orchestrator's existing reissue / accept / escalate flow is the recovery path.
- Pre-step implementations in Phase 1. The `pre` slot exists on every pipeline but the standard pipeline ships it empty; future tasks plug `requirement-clarification` / `context-retrieval` / `wiki-guidance upkeep` here without changing the contract.
- Frontend Settings panel + Overview pipeline-view in this commit. Phase 1 is the load-bearing backend foundation; the UI surfaces are tracked as follow-up tasks since they consume the new `GET /api/jobs/{id}/pipeline` surface.

**Reasoning style.** Make the implicit explicit, then make the new explicit thing parallel. The aspect runs were already a de-facto pipeline; naming it as one is the structural change that unlocks per-step model selection, token aggregation, and visual rendering. The parallel-execution win is concrete and measurable in the same commit (timing-overlap assertion in `PipelineExecutionParallelTests`), so the abstraction pays for itself the day it ships rather than waiting for the UI consumer to catch up. The stub-slot pattern for `post-git-commit-attribution` keeps the boundary between this task and the follow-up task explicit on disk: the pipeline view will render the slot as "Planned" until the follow-up's tool implementation lands.

**Implementation pointers.** [backend/Models/PipelineModels.cs](../../../backend/Models/PipelineModels.cs) (`TaskPipeline`, `PipelineStep`, `StepKind`, `StepRunMode`, `PipelineExecutionRecord`, `PipelineStepExecution`); [backend/Services/Pipeline/PipelineCatalogue.cs](../../../backend/Services/Pipeline/PipelineCatalogue.cs) (the `standard-task-pipeline` definition and the aspect-id alignment with `AspectRunnerService.Catalogue`); [backend/Services/Pipeline/PipelineExecutionLog.cs](../../../backend/Services/Pipeline/PipelineExecutionLog.cs) (per-job append-mostly writer for `pipeline-execution.json` with atomic-replace semantics); [backend/Services/Runner/AspectRunnerService.cs](../../../backend/Services/Runner/AspectRunnerService.cs) (parallel fan-out via `Task.WhenAll` + `SemaphoreSlim`, per-step recording into the pipeline log, deterministic input-order verdicts); [backend/Services/Runner/ReviewDecisionOrchestrator.cs](../../../backend/Services/Runner/ReviewDecisionOrchestrator.cs) (`Begin` / `Complete` brackets around the aspect run in `ProcessDoneAsync`); [backend/Endpoints/Jobs/JobPipelineEndpoints.cs](../../../backend/Endpoints/Jobs/JobPipelineEndpoints.cs) (`GET /api/jobs/{id}/pipeline?watchPath=...` returns spec + execution); [backend.Tests/Pipeline/PipelineExecutionParallelTests.cs](../../../../backend.Tests/Pipeline/PipelineExecutionParallelTests.cs) (timing-overlap proof + deterministic verdict order + per-step record contents); [backend.Tests/Pipeline/PipelineCatalogueTests.cs](../../../../backend.Tests/Pipeline/PipelineCatalogueTests.cs) (catalogue shape + aspect-id one-to-one with `AspectRunnerService.Catalogue`).

**Status.** Accepted; Phase 1 (backend foundation) implemented in this commit. Follow-ups: (1) the `git-commit-attribution` post-step body, tracked as the operator's separately-filed `git-commit-attribution-as-post-processing-step` task; (2) the Project Settings Pipeline panel for per-step model overrides (depends on F47 surface); (3) the Overview tab Pipeline view that consumes the new endpoint; (4) the four Playwright specs the original prompt enumerated (`pipeline-visible-in-overview`, `pipeline-parallel-post-steps`, `pipeline-per-step-model-override`, `pipeline-token-aggregation`) - the timing-overlap unit test pins the parallel-execution invariant today, but the e2e specs land with the UI.

## ADR-0046 - Optimistic-UI as the default mutation pattern + client-side catalogs (2026-05-29)

**Decision.** Frontend mutations on durable user-owned fields are **optimistic by default**: the local signal updates synchronously before the HTTP call leaves the browser, the call runs fire-and-forget, and a server error rolls the signal back and surfaces a toast. Long-lived reference data (per-CLI model catalogs, tag registry, client identities, workspace + project registry) lives in process-wide `*Store` services that pre-hydrate at app boot and are read synchronously from a signal, so opening a picker is a render, not a round-trip. The first cache to ride this contract end-to-end is `CliCatalogStore`; the others migrate opportunistically as their consumers are touched. A small list of mutations stays synchronous-with-spinner: deletes (irreversible, the operator should see the confirmation land), bulk back-fills, and `start` / `continue` (each one is a billable side effect with no useful optimistic mid-state).

**Context.** The operator reported the chat-composer model picker felt sluggish on 2026-05-28 ("riesen Latenz in der Modell-Auswahl ... ich moechte, dass das Ding rasant schnell ist"). Profiling showed two costs stacked on top of each other on every interaction: (a) every picker open re-fetched the per-CLI catalog from `/api/cli/{type}/models`, and (b) the Done click sequenced two PUTs (`/cli-type`, `/model`) before the UI re-rendered. Earlier work on the kanban board had already proven the pattern: `JobService.applyOptimisticReorder` / `applyOptimisticMove` make drag-and-drop instant and reconcile with the next silent poll. Generalising that into a stated default - and adding a peer doctrine for reference-data caches - turns a one-off optimisation into a contract every future mutation site can rely on.

**Non-goals.**
- **Optimistic deletes.** Destructive mutations stay synchronous because an instant "gone from the lane" frame would mislead the operator if the backend then refuses the call.
- **Per-field optimistic concurrency tokens / Last-Write-Wins arbitration.** Last writer wins on disk; the silent-poll reconciliation heals divergence within one tick. We deliberately do **not** ship version vectors or CAS tokens on the wire.
- **Service-Worker / IndexedDB persistence of catalogs.** TTL is in-memory only. A page reload re-runs `hydrateAll`. Persisting catalogs across reloads is a separate, larger investment and would create staleness incidents that the cheap re-fetch avoids.
- **SignalR push-driven cache invalidation in this ADR.** The store exposes `invalidateAll` / `invalidate(cliType)` so a future `CatalogChanged` hub event can wire in without a contract change, but the wiring itself is owned by the separately-tracked SignalR feature task. Until then, TTL (1 h) plus the existing "Refresh catalog" menu row covers staleness.
- **Optimistic surface for mutations that are sequential by design** (e.g. `start` / `continue` against a runner that is already running). The spinner is the truthful UI there.

**Reasoning style.** Treat the local signal as the **authoritative draft** and the server as the **eventual confirmer**, not the other way round. This means every mutation site needs three concrete pieces - the optimistic write, the revert closure capturing the pre-mutation snapshot, and the toast that explains the rollback in operator terms - all visible at the call site, not buried behind a generic wrapper. The pattern is *contract*, not *framework*: future mutation sites copy the three pieces rather than abstracting them, because the meaning of "previous state" varies per call (single field vs. multi-signal commit vs. drag-snapshot) and a leaky abstraction would force every caller to re-learn the bypass. Caches follow the same logic on the read side: a `Store` exposes a `signal` + a `hasFresh` + an `ensure` (use cache or fetch), so consumers always have a synchronous path for the steady state and an async path for the cold first frame.

**Implementation pointers.** [frontend/src/app/services/cli-catalog.store.ts](../../../../frontend/src/app/services/cli-catalog.store.ts) (the catalog cache itself: `hydrateAll`, `ensure`, `refresh`, `invalidate`, 1 h TTL, in-flight dedupe via `ReplaySubject`). [frontend/src/app/app.ts](../../../../frontend/src/app/app.ts) calls `cliCatalogStore.hydrateAll()` in `ngOnInit`. [frontend/src/app/features/job-detail/components/chat-model-badge/chat-model-badge.component.ts](../../../frontend/src/app/features/job-detail/components/chat-model-badge/chat-model-badge.component.ts) reads the cache on `openPicker` and on `onCliPillClick` so the picker is a synchronous render after boot. [frontend/src/app/features/job-detail/task-detail.ts](../../../frontend/src/app/features/job-detail/task-detail.ts) `onAgentConfigCommit` shows the canonical revert closure: snapshot previous `cliTypeDraft` / `modelDraft` / `availableModels` before the mutation, restore them in the error path, surface a toast via `showError`. [frontend/src/app/features/shell/components/status-bar/status-bar.ts](../../../../frontend/src/app/features/shell/components/status-bar/status-bar.ts) `loadModels` and [frontend/src/app/features/board/state/create-task-form.service.ts](../../../../frontend/src/app/features/board/state/create-task-form.service.ts) `loadCreateModels` are the other two cache consumers. The earlier-shipped kanban version of the same pattern lives in `JobService.applyOptimisticReorder` / `applyOptimisticMove` / `revertOptimisticReorder` / `revertOptimisticMove` in [frontend/src/app/services/task.service.ts](../../../../frontend/src/app/services/task.service.ts).

**Status.** Accepted. The model picker round-trip is removed for the steady state (boot-hydrated cache) and the model+CLI commit reverts cleanly on backend rejection. Follow-ups (not blocking this ADR): port `TagRegistryStore` / `ClientService` onto the same `hasFresh` / `ensure` shape so they share the contract; add the analogous `workspace-catalog.store.ts` once the F45c workspace rename surface lands; wire `CatalogChanged` SignalR events to `invalidate(cliType)` when the SignalR push task ships; audit `setJobTitle`, `setJobTags`, `setJobTaskType` for the same revert-on-error closure shape.

## ADR-0048 - Workspaces are virtual groupings; projects are the disk reality (2026-05-29)

**Decision.** A workspace is a *metadata-only* grouping over projects. Its single physical artefact is one record in `<TaskRepository>/.metadata/workspaces.json`. Workspace `displayName`, `color`, and `sortOrder` are mutable; `id` is the immutable join key (`ws-default`, `ws-frontend`, ...). Projects are the disk reality: each project has a `StorageLocation` pointing at a real folder on disk, and that folder is the unit of file-system identity. Consequently the workspace registry's mutations (`Create`, `Rename`, `SetColor`, `Reorder`, `Delete`) and the project registry's `SetWorkspace` mutation **never touch the filesystem outside `.metadata/`**. Deleting a non-default workspace is **blocked while any project is still assigned** (`F66` amendment, 2026-06-04): the operator must move every project out first, and only an empty non-default workspace can be deleted; a populated delete is rejected with `409 Conflict` and a "move all N projects out" message. The UI surfaces this contract end-to-end: workspace rename is an inline click-to-edit input in the Settings panel (no folder dialog, no migration prompt), and reassigning a project between workspaces is a drag-and-drop from one workspace row to another, transformed into `PUT /api/projects/{projId}` with the new `workspaceId`.

**Context.** The operator filed `human-decision-needed-feature-workspace-management-rework-virtual-rename-dnd` on 2026-05-28 with two complaints: (a) the recently-created `ws-test` workspace did not appear in the Settings panel list; (b) workspace rename "did not work". Static-code investigation showed that the `GET /api/workspaces` endpoint already returned every workspace including empty ones (LEFT-JOIN semantics in `RegistryEndpoints.BuildWorkspaceListing`), and that `PUT /api/workspaces/{id}` already routed cleanly through `WorkspaceRegistry.Rename` which mutates only `workspaces.json` — i.e. the file-system invariant was already in place but undocumented and underdefended. Without an explicit "workspaces are virtual" ADR a future contributor could mistake the implicit `WatchPaths` 1:1 mapping (legacy auto-discovery seeds one project per watch-path folder) for an ongoing workspace↔folder bond and silently reintroduce a `Directory.Move` on rename. The operator's drag-and-drop ask makes the contract load-bearing: reassigning a project between workspaces must never move its folder on disk, otherwise the F33 task-counter sidecars and the F45-era `<TaskRepository>/projects/<id>/` skeleton would diverge from the registry's reported state. F47 had already shipped the per-row Settings UI for workspace and project management (rename, color, reorder, delete via `window.prompt`); this ADR locks the virtuality invariant in code via tests and surfaces the operator's preferred UX (inline edit + DnD). It originally converted the delete-refuses-when-projects-attached behaviour into auto-rehoming; that half was reversed by the 2026-06-04 F66 amendment (see Status), which restores the block-with-409 so a workspace can only be deleted once the operator has moved every project out - the disabled delete button names the reason in its tooltip.

**Non-goals.**
- **Per-workspace permissions or multi-tenancy.** A workspace is a single-user grouping; ACLs and shared workspaces are out of scope.
- **Cross-workspace board view.** The board renders one project at a time (or "all projects"); a multi-workspace cross-cut view is a separately-filed UX question.
- **Workspace export / import as backup bundles.** Out of scope; the file-based `workspaces.json` + `projects.json` already roundtrip through any normal backup of `.metadata/`.
- **SignalR live push of workspace mutations across tabs.** The Settings panel already re-fetches on every re-open via the `loadRegistryWorkspacesFx` effect, and the existing `WorkspaceManagerService.registryChanged` counter triggers a reload after mutations. Cross-tab push is a separate follow-up that the existing counter is designed to receive.
- **Restructuring the Explorer tree into workspace section headers.** The Settings panel already renders a workspace-grouped tree (workspace row → nested project rows); this ADR puts the DnD surface there. Restructuring the Explorer tree is a larger UI change tracked separately.

**Reasoning style.** Make the invariant testable, not just stated. Three filesystem-isolation tests (`Rename_OnlyMutatesWorkspacesJson_NoDirectoryCreated`, `Rename_DoesNotMoveProjectStorageLocations`, `ProjectSetWorkspace_OnlyMutatesProjectsJson_NoDirectoryMove`) snapshot the on-disk tree before and after a mutation and assert byte-for-byte equality of everything outside `.metadata/`, plus byte-level inequality of the targeted JSON file. A regression that introduces a `Directory.Move` or `Directory.CreateDirectory` in the rename or reassign paths breaks one of these tests instead of silently corrupting the relationship between the registry and disk. Where ADR-0042 introduced the workspace ↔ project identity registry, this ADR fences off the file-system half of that contract so the *grouping* abstraction stays cheap to manipulate. The delete semantics were revisited twice: the original F66 cut replaced the populated-delete 409 with an in-memory rehome onto `ws-default`, but the 2026-06-04 amendment reverses that and restores the block-with-409 - silently rehoming a project (and thus changing which workspace its work lands under) on a delete is a surprising side effect, so the operator must perform the move deliberately first. The same fs-isolation tests still hold; only the populated-delete branch changed from "rehome and return moved ids" to "throw `InvalidOperationException` -> 409".

**Implementation pointers.** [backend/Services/Registry/WorkspaceRegistry.cs](../../../backend/Services/Registry/WorkspaceRegistry.cs) `Delete` throws `InvalidOperationException` while any project is still assigned (logged as `workspace-registry-delete-blocked`) and otherwise removes the workspace record and returns a `WorkspaceDeleteResult { DeletedId }`. [backend/Services/Registry/ProjectRegistry.cs](../../../backend/Services/Registry/ProjectRegistry.cs) `SetWorkspace` (the single move path, used by the operator before a delete) goes through `MutateLocked` which only writes `projects.json` - the old `SetWorkspaceUnchecked` rehome helper was removed with the auto-rehome behaviour. [backend/Endpoints/RegistryEndpoints.cs](../../../backend/Endpoints/RegistryEndpoints.cs) maps the `DELETE /api/workspaces/{id}` `InvalidOperationException` to `409 Conflict`; `BuildWorkspaceListing` is the LEFT-JOIN projection extracted from the `MapGet("/api/workspaces", ...)` handler so the "empty workspace still appears" invariant has a direct unit test. [backend.Tests/Projects/WorkspaceManagementF66Tests.cs](../../../../backend.Tests/Projects/WorkspaceManagementF66Tests.cs) is the F66 test class: the empty-workspace listing test, the two rename-fs-isolation tests, the reassign-fs-isolation test, `Delete_BlocksWhileProjectsAssigned_LeavesEverythingInPlace`, and `Delete_SucceedsOnceWorkspaceIsEmpty`. Frontend gating lives in [frontend/src/app/features/studio-shell/studio-shell.component.ts](../../../../frontend/src/app/features/studio-shell/studio-shell.component.ts) (`canDeleteWorkspace` / `workspaceDeleteTooltip`); the delete button is wrapped in an enabled tooltip host so the reason stays readable while the button is disabled. [frontend/src/app/features/shell/state/workspace-settings.service.ts](../../../../frontend/src/app/features/shell/state/workspace-settings.service.ts) owns the inline-rename + DnD state (per ADR-0034 the studio-shell delegates rather than absorbing the surface area). [frontend/src/app/features/studio-shell/studio-shell.component.html](../../../../frontend/src/app/features/studio-shell/studio-shell.component.html) binds the workspace row's `(dragover)` / `(drop)` to `wsSettings.onWorkspaceDragOver` / `wsSettings.onWorkspaceDrop`, the project row's `(dragstart)` / `(dragend)` to `wsSettings.onProjectDragStart` / `wsSettings.onProjectDragEnd`, and renders an `<input>` in place of the rename button while `wsSettings.isRenaming(ws.id)` is true. [frontend/src/app/features/studio-shell/studio-shell.component.scss](../../../../frontend/src/app/features/studio-shell/studio-shell.component.scss) adds the `--input` / `--drop-target` / `--dragging` modifiers with `--studio-accent` outlines so the affordances meet WCAG-AA contrast on both Light and Dark themes.

**Status.** Accepted; delete semantics amended 2026-06-04. The workspace virtuality contract is locked in by `WorkspaceManagementF66Tests`; the Settings panel inline rename + DnD replace the F47 `window.prompt` flow for workspace name and project workspace reassignment. **Amendment (2026-06-04):** the auto-rehome-on-delete half of this ADR is reversed - deleting a non-default workspace is now blocked (`409 Conflict`) while it still holds projects, the operator must move every project out first, and the disabled delete button names the reason in its tooltip. The `RehomedProjectIds` field and the `SetWorkspaceUnchecked` rehome helper are removed; the fs-isolation invariant is unaffected. Follow-ups (not blocking this ADR): (1) restructure the Explorer tree to render workspace section headers + nested project rows so DnD is also available there; (2) wire a `WorkspaceChanged` SignalR event into `WorkspaceManagerService.registryChanged` for cross-tab live updates; (3) port project rename / shortcode / color in the Settings panel onto the same inline-edit pattern; (4) write the three Playwright E2E specs the prompt enumerated (`workspace-create-and-list-immediate`, `workspace-rename-roundtrip`, `project-drag-and-drop-between-workspaces`) - the backend invariants they assert are pinned today by F66 unit + integration tests; the e2e specs land with the next Playwright touch. **Amendment (2026-06-08):** the "rename lives only in the Settings panel" framing is relaxed - workspace rename is now *also* surfaced directly at the workspace node in the Explorer tree (realising the rename half of follow-up (1), the Explorer-tree restructuring that has since shipped as F46). The `ExplorerWorkspaceTreeComponent` workspace header offers two equivalent affordances - double-click for inline click-to-edit and a right-click text-only "Rename" context menu (no menu icons, per the `[[no-menu-icons]]` convention) - both of which open the same inline `<input>` and emit `renameWorkspace { id, displayName }`, which the studio-shell turns into the identical registry-only `PUT /api/workspaces/{id}` the Settings panel already uses. The virtuality invariant is unchanged: this is a new *entry point* to the existing metadata-only rename, not a new mutation, so no folder is created or moved and `WorkspaceManagementF66Tests` still fences the fs-isolation contract. Synthetic groups (`__all__` / `__unassigned__`) skip the menu and inline edit. Surfaced in `frontend/src/app/features/studio-shell/components/explorer-workspace-tree/explorer-workspace-tree.component.{ts,html}`; covered by the component spec's "right-click opens a text-only Rename menu that starts the inline rename" / synthetic-group no-op cases and the `frontend/e2e/workspace/workspace-rename.spec.ts` double-click + right-click (no-icons) + Escape-cancel specs. This makes rename discoverable at the node the operator is already looking at; the Settings panel remains the canonical home for the full rename / color / reorder / delete set.

## ADR-0049 - Self-contained tasks and a unified timeline.jsonl ledger (2026-05-29)

**Decision.** Every task carries a single append-only `logs/timeline.jsonl` ledger that records its full lifetime: prompt creation, every CLI run, every pre- and post-step from the ADR-0045 pipeline, every orchestrator decision and escalation, every quality-loop reissue, every lane transition, and any retroactive consolidation events. The ledger is the union projection over the existing producers (`session-events.jsonl`, `pipeline-execution.json`, the typed `[orchestrator]`/`[supervisor]` chat lines, the `JobTransitionService` lane move) - they remain the source of truth for their own domains, and the timeline writer mirrors a typed event each time one of them fires. Events use a closed `kind` enum (`prompt_created`, `agent_run_started`, `agent_run_finished`, `pre_step_started`, `pre_step_finished`, `post_step_started`, `post_step_finished`, `orchestrator_escalated`, `orchestrator_steered`, `quality_loop_reopened`, `human_review_decided`, `lane_changed`, `merged_in`), every row carries `ts` / `runId?` / `actor` (`agent` / `orchestrator` / `quality-loop` / `human:<email>` / `system`) / `payloadRef?` (relative path to the produced artefact such as `status.md`, `aspect-*.md`, the decision note) / `summary` (one-line human-readable). Coupled to the data model is a hard policy change: when the orchestrator cannot decide unattended on a 4-auto-review task it now emits one `orchestrator_escalated` event on the original task's timeline and moves the original card to `5e-escalated`, **instead of** spawning a sibling `human-decision-needed-<slug>` card under `1-preparation`. The card the operator sees never moves to a wrapper; it stays the original, gains a banner, and the timeline is the explanation.

**Context.** ASS-30 was the textbook example of the anti-pattern this ADR ends: ASS-182 shipped the protocol header / executive summary schema cleanly, but because the orchestrator hit a NEEDS_INPUT it could not resolve unattended, `ReviewDecisionOrchestrator.CreateHumanDecisionIntakeAsync` filed a fresh `human-decision-needed-protocol-header-schema-and-executive-summary-schema` card with its own slug, prompt, status.md, and session. Three agent runs on the wrapper re-discovered what the original card already documented; the operator now had two cards to reason about, with the run history scattered across both folders. The deeper root cause is that today's per-job state is fragmented across at least four distinct on-disk surfaces (`session-events.jsonl` for CLI starts, `pipeline-execution.json` for ADR-0045 steps, `cli-output.log` `[orchestrator]`/`[supervisor]` lines for typed decisions, `job.json` lane field + `JobTransitionService` events for moves) and there is no projection that lets a reader say "show me everything that ever happened to ASS-182, in order". The frontend protocol pane stitches some of this together visually, but there is no machine-readable ledger and therefore no place for the orchestrator to *append the wrapper history into the parent* when the consolidation API in the sibling task lands. Naming the ledger up front - with `merged_in` already in the closed enum - is what lets that follow-up be a write-side feature instead of a schema renegotiation.

**Non-goals.**
- **Inventing a new source of truth.** `session-events.jsonl`, `pipeline-execution.json`, and the `[orchestrator]`/`[supervisor]` chat lines all stay where they are and keep their existing readers; the timeline is a derived ledger that *also* receives writes, not a replacement.
- **Rewriting the existing `RunTimeline` (`RunTimelineBuilder`).** That type aggregates per-CLI-run rows for the protocol-pane run cards; it stays scoped to runs. The timeline ledger is the broader event log around it, and the FE Timeline tab is a peer surface, not a replacement for the run cards.
- **A free-form `kind` field.** New event kinds are added by extending the closed enum + a writer + a reader test in the same commit. No `kind: "custom"`, no `extras` bag for ad-hoc producers - that ends the discipline the ledger exists to enforce.
- **Bulk-rewriting wrapper cards already on the board.** This ADR adds the producers + replaces the orchestrator-escalation spawn going forward. The retroactive fold of pre-existing `human-decision-needed-*` cards into their parents is the sibling consolidation/merge API (Part 1 of `api-consolidationmerge-api--completed-lane-audit--agent-claimed-done-but-isnt-re-evaluation`); the schema already supports it via the `merged_in` event.
- **A feature flag for the wrapper-card replacement.** The follow-up-card pattern is the bug, not an alternative behaviour worth keeping a runtime switch over. The replacement ships at the call site (`ReviewDecisionOrchestrator.CreateHumanDecisionIntakeAsync` is deleted, the escalation path emits the event + flips the lane).
- **An LLM-driven quality-loop check in this ADR.** The `quality_loop_reopened` event kind exists in the enum so when ASS-46 / ASS-38 / the sibling completed-lane audit produce per-aspect reopen verdicts they can attach to the original card's timeline. The detection logic that *produces* those events is owned by those tasks; this ADR locks the ledger shape so they have somewhere to land.

**Reasoning style.** Make the ledger the single grep target across producers that already exist, then enforce the no-new-card rule at the one call site that violates it. The implementation cost is small (one writer, one endpoint, a thin event-emit at four producer sites, one lane move in `ReviewDecisionOrchestrator`); the leverage is large because every future "what happened to this card?" question is answered by `cat logs/timeline.jsonl` instead of stitching four files together. The closed `kind` enum is the policy lever: if you cannot express your event as one of these kinds, you are inventing a new producer kind and the right move is to add it to the enum + writer + a regression test, not to dump a free-form string. The replacement at `CreateHumanDecisionIntakeAsync` is the load-bearing change for operator experience - everything else in this ADR is the infrastructure that makes that change observable. Pair it with the `5e-escalated` lane so unresolved system decisions land in the visible operator-decision lane instead of a wrapper card.

**Implementation pointers.** `src/AgentTaskboard.Shared/Models/TimelineEvent.cs` (the closed `TimelineEventKinds` constants + the `TimelineEvent` record + `TimelineActors`). `backend/Services/Tasks/TimelineLog.cs` (per-job append-mostly JSONL writer at `logs/timeline.jsonl`, plus `ReadAll` for the endpoint). Producers: `backend/Services/Runner/ProjectRunner.cs` mirrors `agent_run_started` / `agent_run_finished` next to the existing `AppendSessionEvent` calls; `backend/Services/Runner/AspectRunnerService.cs` mirrors `post_step_started` / `post_step_finished` for each aspect step; `backend/Services/Tasks/TaskMutationService.cs` mirrors `prompt_created` on create mutations; `backend/Services/Runner/ReviewDecisionOrchestrator.cs` emits `orchestrator_escalated` on the escalation path; `JobTransitionService` emits `lane_changed` on every successful move; the reissue path emits `quality_loop_reopened`. `backend/Endpoints/Tasks/TaskRunnerEndpoints.cs` exposes `GET /api/tasks/{jobId}/timeline?watchPath=...` returning the deserialised list. Wrapper-card removal: `ReviewDecisionOrchestrator.CreateHumanDecisionIntakeAsync` is gone; escalation acts on the original card, writes the timeline event, moves it to `5e-escalated`, then writes the `[supervisor]` escalation note. `backend.Tests/Tasks/TimelineLogTests.cs` and `backend.Tests/Tasks/ReviewDecisionOrchestrator_NoWrapperCardTests.cs` lock the schema + the policy: the latter sets up an unresolvable NEEDS_INPUT, runs the orchestrator, asserts no new card exists in `1-preparation` AND the original card now sits in `5e-escalated` AND its `timeline.jsonl` has exactly one `orchestrator_escalated` row. Frontend: a Timeline tab in `frontend/src/app/features/task-detail/components/prompt-pane/` renders the ledger, with an events strip projection in the Overview pane.

**Status.** Accepted; escalation lane amended. The no-wrapper-card rule and the timeline ledger stand. The escalation target lane changed twice after the first draft: first away from the retired `1b-needs-human-review` lane, then to `5e-escalated` once system escalations received their own lane and verdict/status funnel. The original card is still the card the operator sees; no `human-decision-needed-*` wrapper is spawned. `ReviewDecisionOrchestrator_NoWrapperCardTests` asserts that the original card lands in `5e-escalated` and carries one `orchestrator_escalated` timeline row. Phase 1 lands the schema + the writer + four producers (`prompt_created`, `agent_run_started`, `agent_run_finished`, `orchestrator_escalated`) + the lane-flip replacement for `CreateHumanDecisionIntakeAsync` + the GET endpoint + the Timeline tab + the Overview strip. Follow-ups (not blocking this ADR): (1) wire `pre_step_started` / `post_step_started` / `*_finished` producers into `AspectRunnerService` and the eventual pre-step bodies once ADR-0045's pre slot has real steps; (2) wire `quality_loop_reopened` into the auto-review reissue path in `RunOutcomePolicy` once the per-aspect verdicts of ASS-38 land; (3) wire `lane_changed` into every `JobTransitionService.OnJobMoved` subscriber so the ledger covers external folder moves too; (4) the consolidation/merge API in the sibling task is what produces `merged_in` events at scale - this ADR only locks the kind so that PR can land without a schema renegotiation; (5) retroactive backfill of existing wrapper cards (`human-decision-needed-*`) into their parents is owned by the sibling task's merge endpoint.

## ADR-0050 - Commit-Attribution-Regel: deterministic commit-to-task binding (2026-05-29)

**Decision.** Each task owns a deterministic, side-effect-free attribution of git commits to itself, filling the ADR-0045 `post-git-commit-attribution` stub slot. After the agent run, on the `3-progress -> 4-auto-review` transition, `JobTransitionService.RunCommitAttribution` collects the candidate commits in the task's session SHA-window (the `HeadShaBefore..HeadShaAfter` ranges from `session-events.jsonl`, plus the just-stamped platform auto-commit), enriches each with its full message body + merge flag (`GitService.GetCommitMeta`), and feeds them to the pure `CommitAttributionService.Attribute`. The engine applies a fixed rule order - (0) platform-stamped auto-commit -> attributed at confidence 1.0; (1) authored before the window start -> `outside-task-window`; (2) merge commit -> `merge-commit`; (3) `chore(submodules): bump` / `update-stable` -> `update-stable-bump`; (4) `chore(crash-recovery): rescue orphan changes for <other-task>` -> `crash-recovery-of-other-task` (a recovery of *this* task falls through as real work); (5) touches nothing under the dev checkout -> `other`; otherwise attributed `automatic` with a confidence score driven mainly by authorship (agent marker / `Co-Authored-By` -> 0.9, else 0.6, nudged by branch + working-dir agreement). The result persists through `JobMutationService.SetCommitAttributionOnFolder` as `commits[]` (each with `attribution` + `confidence`) and `excludedCommits[]` (each with `reason`); both write via the mutation service so the API-only job-folder rule (ADR-0024) holds. Operators can override from the git pane: `Exclude` a wrongly-attributed commit, `Include` a wrongly-excluded one, or `+ Add commit` to attach a recent commit the rule never saw - each routes through `POST /jobs/{id}/commits/{sha}/{exclude|include}` and the optimistic-UI pattern of ADR-0046.

**Context.** The operator observed mis-attribution on the Task-commit panel: a task surfaced commits that were nothing to do with it (a sibling task's crash-recovery commit, an `update-stable` submodule bump, a release-stream merge) while the task's real work commit went unattributed. The 2026-05-26 reproducer was sharper still - an agent run that produced *nothing* still got a SHA stamped on it, because the `progress -> auto-review` auto-commit swept pre-existing dirty working-tree changes (left by an earlier context) into a fresh commit and stamped it on the job. The root cause is that "what commits belong to this task" had no first-class, testable definition: the kanban aggregate (`JobCommitsAggregator`) unioned the run-range commits with the stamped commit and showed the lot. Without a deterministic rule the same task could show different commits across two scans, which makes the post-step non-idempotent and the panel untrustworthy. ADR-0045 had already reserved the `post-git-commit-attribution` slot for exactly this; this ADR fills it.

**Non-goals.**
- **An LLM in the default path.** Attribution is deterministic: same input, same output, no tokens, no clock, no network. An optional LLM fallback for low-confidence (< 0.6) cases is left as a toggleable follow-up; it never runs by default and never gates the deterministic result.
- **Bulk re-attribution of historical tasks.** This ADR attributes going forward (on the transition + on operator override). Backfilling every task already on the board is out of scope.
- **Cross-repo / submodule-internal commits.** Attribution is scoped to the project's own checkout; commits inside submodules or sibling repos are not chased.
- **Diff-based refinement and squash-merge detection.** Phase 2. Today the working-dir check is path-prefix membership, not diff-content overlap; squashed history is not reconstructed.
- **Multi-branch attribution.** Today the world is single-branch (`main`); the branch-check degrades gracefully (a null branch simply skips the check) so the rule is ready for multi-branch without committing to it now.

**Reasoning style.** Make the rule pure and the wiring thin. `CommitAttributionService` is a static, dependency-free engine: it takes an `AttributionInput` (candidates + the task's window / branch / working-dir / platform-stamp signals) and returns an `AttributionResult` (attributed + excluded), so every rule and confidence edge case is unit-pinned without a real repo (`CommitAttributionServiceTests`: no commits, only-own-crash-recovery, before-window, concurrent tasks via author or file-path overlap). The production wiring builds candidates from `GitService`'s deterministic SHA-range lookup and persists via `JobMutationService` - the engine never touches git, the filesystem, or an LLM. Every optional signal degrades gracefully (a missing window / branch / working-dir skips that check rather than excluding everything), which keeps legacy job folders that pre-date session-events working: with no first-activity timestamp the pre-flight mtime guard in `IsWorkingTreeAttributableToTask` simply defers to the auto-commit's own clean-tree short-circuit. Determinism is the load-bearing property: it is what makes the post-step idempotent (re-running the transition yields the same `commits[]`/`excludedCommits[]`) and the panel trustworthy.

**Implementation pointers.** [backend/Services/Tasks/CommitAttributionService.cs](../../../backend/Services/Tasks/CommitAttributionService.cs) is the pure engine (`AttributionCandidate` / `AttributionInput` / `AttributionResult`, the rule order, the confidence function, the crash-recovery target match). [backend/Services/Tasks/TaskTransitionService.cs](../../../backend/Services/Tasks/TaskTransitionService.cs) `RunCommitAttribution` is the wiring: session events -> `RunTimelineBuilder` -> `TaskCommitsAggregator.Aggregate` -> `GitService.GetCommitMeta` enrichment -> `CommitAttributionService.Attribute` -> `TaskMutationService.SetCommitAttributionOnFolder`, plus the structured `commit-attribution jobId=... attributed=... excluded=...` log. [backend/Services/GitService.cs](../../../backend/Services/GitService.cs) adds `GetCommitMeta` (body + merge flag in one `git show -s` call). [backend/Services/Tasks/TaskMutationService.cs](../../../backend/Services/Tasks/TaskMutationService.cs) owns `SetCommitAttributionOnFolder` and drops any stale `excludedCommits` array on rewrite via `TaskJsonFile.RemoveField`; [backend/Services/Tasks/TaskCommitsAggregator.cs](../../../backend/Services/Tasks/TaskCommitsAggregator.cs) builds the aggregate purely from attributed commits (no `excludedCommits` subtraction). [src/AgentTaskboard.Shared/Models/TaskModels.cs](../../../src/AgentTaskboard.Shared/Models/TaskModels.cs) holds `TaskCommitInfo.Attribution`/`Confidence`, the internal-only `TaskExcludedCommitInfo`, and the `CommitAttributionKinds` (`automatic` / `legacy`) / `CommitExclusionReasons` slug constants. **Removed with the operator override (Amendment 2026-06-05):** the `POST /{jobId}/commits/{sha}/exclude` + `/include` and `GET /{jobId}/git/recent-commits` endpoints (`TaskGitEndpoints` no longer exposes them), `GitService.GetRecentCommits` (the old "+ Add commit" source), `TaskMutationService.ExcludeCommit` / `IncludeCommit`, the `excludedCommits[]` field on `TaskInfo`, and the `ManualExclude` / `ManualIncludeAfterExclude` attribution kinds. Frontend: [git-pane.service.ts](../../../../frontend/src/app/features/task-detail/services/git-pane.service.ts) and the [git-pane component](../../../../frontend/src/app/features/task-detail/components/git-pane/git-pane) now render a read-only commit chain with the confidence badge (design tokens, WCAG-AA on Light + Dark) only - the excluded-list service methods, the "(N excluded)" expander, the `[[no-menu-icons]]` exclude / include controls, and the "+ Add commit" picker are gone. Tests: `CommitAttributionServiceTests` (rule + confidence edge cases), `TaskTransitionAutoCommitAttributionTests` (the 2026-05-26 pre-existing-dirty-change reproducer), and `TaskFolderAccessIsolationTest` (no direct FS write - all mutations via `TaskMutationService`); the operator-override `CommitAttributionMutationTests` (exclude/include round-trip) was removed, and [frontend/e2e/task-detail/git-pane-no-exclude-control.spec.ts](../../../../frontend/e2e/task-detail/git-pane-no-exclude-control.spec.ts) now asserts the override controls are absent.

**Status.** Accepted; operator-override removed. The deterministic engine, the post-step wiring, the data model, and the backend unit/architecture tests stand. **Amendment (2026-06-05):** the operator-override surface was retired entirely - the git-pane `Exclude` / `Include` / `+ Add commit` controls, the `POST /commits/{sha}/{exclude|include}` and `GET /git/recent-commits` endpoints, the `excludedCommits[]` field on `TaskInfo`, the `ManualExclude` / `ManualIncludeAfterExclude` slugs, and the two override Playwright specs are all gone. Attribution is now fully automatic. The rule engine's internal exclusion verdict (`AttributionResult.Excluded`) still shapes the persisted `commits[]` chain and is logged, but is no longer persisted onto `TaskInfo` or surfaced in the UI; commits the engine does not attribute simply re-surface in the read-only commits panel. Follow-ups (not blocking this ADR): (1) the optional low-confidence LLM fallback behind a project toggle; (2) Phase-2 diff-based refinement + squash-merge detection; (3) bulk re-attribution of tasks already on the board.


---

## ADR-0051 - Eliminate the failed-pickup lane: a task never fails pickup (2026-05-31)

**Decision.** `3a-failed-pickup` is retired. The position behind ADR-0028 / ADR-0029 - "a pickup failure must be loud, so route it to a visible dead-letter lane" - is replaced by a stronger one: a task failing pickup is always a bug in the pickup path, not a state the operator should triage, so the bugs are fixed at the source and the lane that surfaced them is removed. Every code path that used to route a folder into `3a-failed-pickup` now routes by the folder's nature. A folder that carries a `job.json` is a real task and is never dead-lettered: an interrupted run is requeued to `2-ready` (retry the same task, no new card), and a task that genuinely cannot start after the bounded retry budget is escalated to `5e-escalated` (terminal: a person, not a dead-end lane). A folder with no `job.json` is not a runnable task; it is debris (a Windows file-handle race skeleton, an empty directory, a hand-made folder) and is cleaned up - deleted when the real job is provably elsewhere, otherwise archived to `7-archive` with its evidence intact. A broken CLI (spawn failure) is infrastructure, not a task fault: the task waits in `2-ready` with a clear status and the runner pauses (`manual`) so it does not spin, resuming when a human fixes the CLI. Existing on-disk `3a-failed-pickup` folders are drained on boot - real tasks back to `2-ready` (original slug recovered), debris to `7-archive` - so the lane reaches and stays empty, then is dropped from the board UI.

**Context.** ADR-0028 (live-loop dead-letter) and ADR-0029 (boot-sweep dead-letter + persistent banner) built `3a-failed-pickup` as a loud dead-letter lane: every folder the orchestrator lost sight of surfaced there rather than silently archiving to `7-archive`. The loud-not-silent instinct was right; the destination was wrong. In practice the lane became a construction site the operator could never make disappear - the user's framing on 2026-05-29 was unambiguous: "Failed-Pickup is a construction site that should disappear. It must not be possible that things fail pickup." Two concrete jobs (ASS-561, ASS-543) had sat in the lane with no actionable next step. The five-whys lands on a category error: the lane conflated three distinct situations - an interrupted real task (should retry), a genuinely stuck real task (should escalate to a human), and non-task debris (should be cleaned up) - into one "you failed pickup" verdict that fit none of them. ADR-0028's own non-goal already admitted the lane was a stop-loss the operator had to drain by hand ("the operator inspects `3a-failed-pickup/...` and either deletes the folder or rebuilds the task"). This ADR removes the hand-draining by removing the lane.

**Non-goals.**
- **Going back to silent `7-archive` for real tasks.** The loud-not-silent doctrine of ADR-0028/0029 still holds for *debris*: a no-`job.json` folder is archived with a `debris-<date>` slug and an `archive-reason.md` placard, never deleted without a provable downstream twin. What changed is that a *real task* (has `job.json`) is never archived as a failure - it is retried or escalated, both of which keep a card the operator can act on.
- **An unbounded retry loop.** Removing the dead-letter lane raises "what stops a task that truly cannot run from looping `2-ready -> 3-progress -> fail -> 2-ready` forever?" Three bounded escalations terminate every loop (see Reasoning).
- **A feature flag / compat shim for the old lane.** `TaskStates.FailedPickup` stays defined during the drain era so the boot drain and the `restore-from-failed-pickup` endpoint can still address historical folders, but no live path writes to it. Once a deployment has booted clean, the constant and the UI lane are dead code to be removed.
- **Pausing the runner on a system escalation.** A spawn failure pauses the runner (the task cannot make progress against an unavailable CLI, so spinning is pure waste). A task-shaped or zombie escalation does **not** pause: the folder leaves the loop into `5e-escalated`, so there is no spin, and one stuck task must not stall the whole project queue. This asymmetry is deliberate.
- **Auto-merging slug collisions.** Collision-safe destination slugs (`-debris-<date>`, `-pickup-failed-<date>` on the legacy restore path) are minted with a numeric suffix; no folder is overwritten.

**Reasoning style.** Classify the folder, then route by nature - the same lens ADR-0020 (crash recovery) uses for in-flight work: an interrupted run is retried, never abandoned. The loud-not-silent rule of ADR-0028/0029 is preserved for the only case it was ever really for (debris that would otherwise vanish into `7-archive` unexplained); for real tasks the louder-and-more-actionable surface is the live lane the card already sits in plus a chat note, not a separate failure lane. The three loop terminators are the bounded escalations that make removing the dead-letter lane safe: (1) the cross-slug infra circuit breaker (`CrossSlugInfraCircuitBreaker`) flips the runner to `manual` when a CLI fails to spawn across distinct tasks; (2) the spawn-failure budget pause - a single task burning its silent budget against an unspawnable CLI pauses the runner directly, so even one broken task cannot loop; (3) the system escalation - a task whose CLI does spawn but never emits output, or a session-less zombie past its resume budget, moves to `5e-escalated`, which is terminal. The net effect is the same safety the dead-letter lane gave (a runaway never drains the queue) without the construction-site lane.

**Implementation pointers.** [`docs/app/help/lane-guides/failed-pickup-elimination.md`](../../../app/help/lane-guides/failed-pickup-elimination.md) enumerates all ten source paths and their new routing. [`backend/Services/Runner/StaleProgressArchiver.cs`](../../../backend/Services/Runner/StaleProgressArchiver.cs): boot sweep reroutes orphan-with-`job.json` to `2-ready` (`RequeueOrphanToReadyAsync`), debris to `7-archive` (`ArchiveDebrisFolder` / `ArchiveAsDebris`), sentinel to `4-auto-review` (unchanged); the new `DrainFailedPickupLaneAsync` drains historical lane contents on boot (real task via `TaskStateMachine.RestoreFromFailedPickup`, debris via `ArchiveAsDebris`). [`backend/Services/Runner/ProjectRunner.cs`](../../../backend/Services/Runner/ProjectRunner.cs): `RerouteOverBudgetFolder` (was `DeadLetterUnrecoverableFolder`) sends spawn-failure to `2-ready` + pauses the runner, task-shaped / zombie to `5e-escalated` without pausing; `HandleStaleProgressOrphan` (was `MoveProgressOrphanToFailedPickup`) archives a no-`job.json` orphan to `7-archive` via the typed layer. [`backend/Services/TaskAccess/ITaskAccess.cs`](../../../backend/Services/TaskAccess/ITaskAccess.cs) + [`TaskAccessService.cs`](../../../backend/Services/TaskAccess/TaskAccessService.cs): new `ArchiveOrphanFolder(watchPath, sourceLane, sourceSlug, destinationSlug, reasonMarkdown?)`. [`backend/Endpoints/ProjectSnapshotEndpoints.cs`](../../../backend/Endpoints/ProjectSnapshotEndpoints.cs): `queue-health/repair` archives no-`job.json` debris to `7-archive`. [`backend/Services/Runner/PickupFailureLog.cs`](../../../backend/Services/Runner/PickupFailureLog.cs): new `PickupFailureKinds.RequeuedReady` / `EscalatedHumanReview`. [`backend/Program.cs`](../../../backend/Program.cs): boot calls `SweepAsync` then `DrainFailedPickupLaneAsync`. Frontend: the `failed-pickup` lane, its amber banner, and the lane chrome are removed across `frontend/src/app`. Tests: kill-mid-run -> `2-ready` and CLI-unavailable -> `2-ready` integration coverage in `PickupLoopStrictIterationTests` / `StaleProgressArchiverTests`.

**Status.** Accepted. Supersedes ADR-0028 and ADR-0029.

## ADR-0052 - Intra-project parallelism is now an opt-in, orchestrator-gated capability (2026-05-31)

**Decision.** The hard non-goal "sequential pipeline per project; parallelism only across projects; no worktrees; no branch-per-task" is reversed. Bounded **intra-project parallelism** becomes an **opt-in, orchestrator-gated** capability: a per-project `maxParallelism` (default **1** = the prior sequential behaviour) lets N tasks of one project run concurrently, each isolated in its own **git worktree** on a short-lived **`task/<id>` branch** off the project's integration branch (configurable, default `develop`; `main` stays released). Whether the second/third/Nth task may run in parallel is **decided by the orchestrator**, not assumed: an `exclusive?` + predicted-scope check runs as a **preparation step** (a too-big / cross-cutting task is flagged `exclusive` and runs alone - the exception), and a cheap live conflict comparison at pick time yields `parallel-ok` / `serialize` / `exclusive`, with the rationale recorded as a first-class **Timeline** event (ADR-0049). **All git handling moves into pre/post pipeline steps** (ADR-0045): the run agent only edits files and is told so by a prompt contract ("this is your branch/worktree; do not commit/merge - the pipeline does that after you finish"); **commit (incl. the commit message) and merge/conflict-resolution are themselves dedicated LLM-agent steps**, not main-agent tool use. Integration is a post-step with a `direct-merge` (rebase->FF, serialised by a merge-queue) or `pull-request` (push + open PR) strategy, so solo and PR-workflow teams are both served. The intake/prep guardrails that hard-blocked such cards (`IntakeRunner.CheckBlocked`, `OrchestratorPrepRules.HasOutOfScopeToken`) are removed.

**Context.** The original non-goal (AGENTS.md "Product Goal & Non-Goals", framed alongside ADR-0001's cross-project parallelism axis) existed to keep the product minimal and avoid intra-project bookkeeping. The operator has decided that per-project throughput is now wanted - **provided** a smart orchestrator gates it, since not every task is safely parallelisable. Crucially, the non-goal was enforced **in code** by guards that hard-block any card mentioning "worktree" / "parallel coding" / "branch-per-task"; that made the change un-delegatable to a task (the guard would block the very concept card proposing it). The reversal therefore had to be a deliberate ADR-level decision taken up front, with the guards lifted as part of it.

**Reasoning style.** Reverse the boundary, but keep the safety the boundary stood in for. Three mechanisms replace "just forbid it": (1) the orchestrator parallelisability gate (exclusive + scope as a prep step, live conflict check at pick) so only genuinely disjoint work runs concurrently; (2) worktree isolation + short branches + a merge-queue so two agents never share a working tree or race a ref and merges stay small; (3) git owned by deterministic/agent pipeline steps, never by the main run agent, so a task cannot leave the repo in a half-committed state. `maxParallelism=1` default means nothing changes unless a project opts in. Crash-safe pickup is a prerequisite (N concurrent runs widen the crash surface).

**Status.** Accepted; amends the "Product Goal & Non-Goals" section of AGENTS.md and the parallelism hard-boundary statements in ROADMAP.md (both updated in lockstep). Full design lives in [docs/concepts/parallel-task-execution.md](../../../concepts/parallel-task-execution.md) (sharpened from the concept card `konzept-parallele-task-verarbeitung--worktrees-branch-modell-develop-git-als-prepost-agent-steps-mergepr`, ASS-589); the worktree/branch coding-parallelism slices remain pending and gated on the crash-safe-pickup task.

**Amendment (2026-06-04) - the ReadOnly fast-path now has its first production consumer.** `ParallelSlotPolicy`'s `ReadOnlyTask` admission (a read-only task has no file scope, so it is admitted as soon as a slot is free, never serialised against the coding seat) is now used by the auto-review lane: `ReviewDecisionOrchestrator` runs its multi-aspect quality pass as a bounded **read-only review pool**, so several tasks can sit in `4-auto-review` concurrently (`ReviewDecisionOrchestrator:MaxParallelReviews`, default 4). This is **not** gated on crash-safe pickup, because aspect reviews touch no working tree (no worktree, branch, commit, or merge) - they only read evidence and write `aspect-*.md` into their own job folder. The coding-side worktree parallelism (the §8 slices) keeps its prerequisite; only the read-only review path is live. The orchestrator's single aggregated ruling after the pool is recorded as the `post-orchestrator-decision` step (`StepKind.Orchestrator`), so the parallel aspects and the one final verdict render as separate rows in the Overview pipeline (see [docs/app/help/lane-guides/lane-4-auto-review.md](../../../app/help/lane-guides/lane-4-auto-review.md)).

**Amendment (2026-06-05) - the read-only *task mode* pipeline shipped (planning / research).** The `mode` field's read-only kinds (`planning` / `research`, the Slice-1 foundation from [docs/concepts/planning-research-task-kinds-2026-05.md](../../../concepts/planning-research-task-kinds-2026-05.md)) now behave differently in the runner, docking onto this ADR's slot model and ADR-0045's pipeline steps without waiting on the coding-side worktree slices. Three mechanics landed, all keyed off the single predicate `TaskModes.IsReadOnly(mode)`:
- **Git steps omitted.** `PipelineCatalogue.ForMode(mode)` selects a `read-only-task-pipeline` variant that filters every git step (`PipelineCatalogue.GitStepIds`, today the `post-git-commit-attribution` slot) out of the standard pipeline, so a read-only run is `render prompt -> run agent -> produce report -> status.md` with no worktree / commit / merge / teardown. The variant is derived from the standard definition (not hand-listed), so it tracks the standard pipeline as it grows. The git side effects that live *outside* the catalogue (auto-commit, immediate push, commit-attribution, completed-push) are gated on the same predicate in `TaskTransitionService.MoveAsync`.
- **Always `parallel-ok`.** `ParallelSlotPolicy.Decide` short-circuits a `TaskParallelism.ReadOnlyTask` candidate to `Admit` *before* the scope loop (a read-only run writes no files, so there is nothing to prove disjoint). The exclusive-running and free-slot checks still precede the short-circuit, so a read-only task still counts against `maxParallelism` and the quota budget and still waits behind a running exclusive task - it is not "free."
- **Containment, not trust.** Because the git steps are skipped, a planning/research agent that wrote files leaves a dirty tree with no commit step to capture it. `ProjectRunner.ReportReadOnlyContainmentIfDirty` (called at run-finish) reports a non-empty working-tree diff as a hard `read_only_containment_violation` timeline event (ADR-0049) plus an `[orchestrator]` chat note and a logged warning. It does **not** auto-revert - the operator owns the stray changes.

Implementation pointers: [src/AgentTaskboard.Shared/Models/TaskModes.cs](../../../src/AgentTaskboard.Shared/Models/TaskModes.cs) (`IsReadOnly`), [backend/Services/Pipeline/PipelineCatalogue.cs](../../../backend/Services/Pipeline/PipelineCatalogue.cs) (`ForMode` / `GitStepIds` / `BuildReadOnlyPipeline`), [backend/Services/Runner/ParallelSlotPolicy.cs](../../../backend/Services/Runner/ParallelSlotPolicy.cs) (`ReadOnlyTask` + the short-circuit), [backend/Services/Tasks/TaskTransitionService.cs](../../../backend/Services/Tasks/TaskTransitionService.cs) (`isReadOnly` git-side-effect gate), [backend/Services/Runner/ProjectRunner.cs](../../../backend/Services/Runner/ProjectRunner.cs) (`ReportReadOnlyContainmentIfDirty`), and `read_only_containment_violation` in [src/AgentTaskboard.Shared/Models/TimelineEvent.cs](../../../src/AgentTaskboard.Shared/Models/TimelineEvent.cs). Tests: `PipelineCatalogueTests` (read-only omits git steps, `ForMode` selection), `ParallelSlotPolicyTests` (read-only short-circuit, still quota- and exclusive-bounded), `TaskTransitionAutoCommitAttributionTests.MoveProgressToAutoReview_ReadOnlyMode_SkipsAutoCommit_LeavesTreeDirty`, `TimelineLogTests.Append_ReadOnlyContainmentViolation_RoundTrips`. Still pending from the research note: the create-modal kind selector + web-access toggle, per-kind prompt scaffolds, and promote-planning-result-to-coding-task.

**Amendment (2026-07-24) - pipeline configuration is task-type-aware.** The
project pipeline is no longer one flat override map selected only by card mode.
`ProjectSettings.PipelineStepsByType` and `PipelineStepOrderByType` isolate the
extensible `task`, `bug`, `feature`, and `planning` chains. Existing flat
settings migrate into `task`, `bug`, and `feature`, preserving every coding
card's behavior, but are not copied into `planning`. `PipelineTypes.Resolve`
maps chores and generic work to `task`, preserves `bug` / `feature`, and maps
the report-only modes (`planning` / `research`) to the lightweight `planning`
chain. Concept retains its dedicated document-first catalogue.
`PipelineTypeSettings.ForTask` is the runtime projection used before
enablement, order, model, prompt, condition, or gate resolution. Project Hub ->
Pipeline exposes the type first, writes overrides with the selected type, keeps
On/Off in each step row, and marks framework-specific catalogue entries.
Implementation: `backend/Shared/Models/PipelineTypes.cs`,
`backend/Features/Pipeline/PipelineTypeSettings.cs`,
`backend/Features/Pipeline/PipelineCatalogue.cs`,
`backend/Features/Projects/ProjectSettingsService.cs`, and
`frontend/src/app/features/project-detail/components/project-pipeline-panel/`.
Coverage: `PipelineTypeSettingsTests`, `ProjectSettingsServiceTests`,
`PipelineCatalogueTests`, the pipeline panel component spec, and
`frontend/e2e/project/pipeline-step-config.spec.ts`.

**Amendment (2026-07-11) - unknown coding scope is optimistic under worktree isolation.** Slot admission serializes only when both the candidate and a running task declare overlapping scopes. An unknown scope on either side is admitted while a slot is free. This is safe because ADR-0057 requires every coding run to use its own worktree; an unexpected overlap cannot corrupt a shared checkout and is resolved or surfaced by the serialized integration path. The rule lives entirely in `ParallelSlotPolicy`, so candidate/running order cannot change the result or hide a later declared conflict.

---

## ADR-0053 - Task-mutation events push via the jobs hub; the poll is a heartbeat fallback (2026-06-02)

**Decision.** Board updates are **push-first** over a single SignalR hub mapped at `/hubs/jobs` (`TaskHub`). Every task mutation publishes a fine-grained event through `TaskChangeNotifier`, and `TaskHubBroadcaster` fans it out to all connected clients as a typed client method: `jobCreated` / `jobUpdated` (full `TaskInfo`), `jobMoved` (`{id,fromState,toState}`), `jobDeleted` (`{id,watchPath}`), `jobsReordered` (`{projectName,lane}`), and a coarse `jobsBulkChanged` (no payload) for boot sweeps / backfills / bulk reorders. The frontend `JobsHubClient` owns one connection with `withAutomaticReconnect([0,2000,5000,10000,30000])` plus a cold-retry that survives an initial-connect failure or an exhausted back-off. `TaskService` applies create/update/delete as **idempotent local deltas** (keyed by `watchPath::id`) and collapses move/reorder/bulk into a single debounced silent re-pull; the 2 s grouped poll is demoted to a **30 s heartbeat** and the `reconnected` hook does a full re-pull so anything emitted while the socket was down converges on reconnect. Push is primary; the heartbeat is the safety net, never the main path.

**Context.** The board previously converged only on a 2 s poll of `/api/tasks/grouped`: every mutation invalidated a snapshot cache and the UI waited up to 2 s (cross-tab, worst case the full interval) to reflect it, while N open tabs each hammered the grouped endpoint twice a second regardless of whether anything changed. The product is increasingly multi-surface (kanban + studio shell + companion app, ADR-0018) and increasingly real-time (running cues, auto-loop pills, orchestrator activity), so "the board is up to ~2 s stale and the server is polled even when idle" stopped being acceptable. SignalR is the right transport here - not raw WebSockets, not SSE, not long-poll - because the app is already an ASP.NET Core backend with an Angular client, the hub gives a typed server->client method contract on top of an automatic WS/SSE/long-poll transport fallback, ships first-class auto-reconnect, and lets us add a per-conversation group later (`SubscribeToConversation`) without a second channel. The cost is one dependency already in the .NET BCL and `@microsoft/signalr` on the client.

**Non-goals.**
- **Making push the only path.** The heartbeat poll + `reconnected` re-pull stay. A dropped socket, a backend that booted after the client, or a missed frame must still converge; the poll is the floor under correctness, not a transitional crutch to delete later.
- **Per-user / per-tab channels for board events.** Board mutations fan out to `Clients.All`; everyone watching the board sees the same events. Per-conversation groups exist for the detail pane, but board-level events are deliberately broadcast, not addressed.
- **Event sourcing or a replay log.** The events are courtesy nudges, not a durable stream - the disk write already happened by the time they fire, a thrown subscriber is swallowed, and an unresolvable `jobCreated` degrades to `jobsBulkChanged` (a re-pull) rather than dropping. The source of truth stays the task folders on disk (ADR-0024), read back by the scanner.
- **Cross-project aggregation events.** No "project X now has N ready" roll-ups over the hub; the frontend derives those from the grouped payload it already re-pulls.
- **Optimistic UI double-applies.** Own mutations are still applied optimistically (ADR-0046); the hub echo is reconciled against the in-flight optimistic state (idempotent upsert keyed by `watchPath::id`, optimistic-target guard on the silent refresh) so a local drag is not clobbered by its own echo.

**Reasoning style.** Push for latency, poll for correctness - the same "loud + recoverable" instinct as the crash-recovery and dead-letter ADRs, applied to the read path: the fast path makes the board feel live, the slow path guarantees it cannot stay wrong. Keep the broadcaster dumb and the notifier the single publish choke point so every mutation site emits through one place; resolve the canonical `TaskInfo` at fan-out time and fall back to a re-pull when a row cannot be resolved, so a race between the event and the disk write never drops an update. Demote rather than delete the poll, and slow it (2 s -> 30 s) only as far as the push path covers - running cues that the board poll used to carry are kept responsive by `cliStarted` / `cliFinished` / `runnerStatusChanged` push events rather than by a fast poll.

**Implementation pointers.** [backend/Hubs/TaskHub.cs](../../../backend/Hubs/TaskHub.cs) (hub + per-conversation group methods); [backend/Hubs/TaskHubBroadcaster.cs](../../../backend/Hubs/TaskHubBroadcaster.cs) (notifier/move-source -> `Clients.All` fan-out, `TaskInfo` resolution + `jobsBulkChanged` fallback); [backend/Services/Tasks/TaskChangeNotifier.cs](../../../backend/Services/Tasks/TaskChangeNotifier.cs) (typed events + `Publish*`, throwing-subscriber swallow); wiring (`AddSignalR`, broadcaster singleton, `AttachMoveSource`, `MapHub<TaskHub>("/hubs/jobs")`) in [backend/Program.cs](../../../backend/Program.cs); [backend.Tests/Tasks/JobsHubTests.cs](../../../../backend.Tests/Tasks/JobsHubTests.cs) (notifier contract + broadcaster fan-out via a hand-rolled `IHubContext` fake - no mocking library per repo policy). Frontend: [frontend/src/app/services/jobs-hub-client.service.ts](../../../../frontend/src/app/services/jobs-hub-client.service.ts) (single connection, reconnect + cold-retry, `connected` signal); push wiring + local deltas + debounced silent refresh + 30 s heartbeat in [frontend/src/app/services/task.service.ts](../../../../frontend/src/app/services/task.service.ts); proxy `/hubs` -> backend with `ws:true` in `frontend/proxy.conf.json`. E2E: [frontend/e2e/board/signalr-jobs-hub.spec.ts](../../../../frontend/e2e/board/signalr-jobs-hub.spec.ts) (cross-tab create + move inside an `<8 s` window that beats the 30 s heartbeat, plus offline->online reconnect convergence).

**Status.** Accepted. Builds on ADR-0046 (optimistic-UI default) and ADR-0024 (disk is the source of truth); the hub is the push read-path, not a new write-path or store.

---

## ADR-0054 - Intelligente Abbruch-Bewertung: an LLM abort-review step decides rerun-vs-escalate on non-clean run ends (2026-06-04)

**Decision.** A non-clean CLI run end (watchdog timeout, non-zero exit, unexpected stop) no longer takes the fixed terminal path straight to human review. Instead an opt-in **abort-review** pipeline step (`PostAbortReviewStepService`, `StepKind.Orchestrator`, `PipelineCatalogue.AbortReviewStep`, `PostAbortReviewStepId = "post-abort-review"`) runs an LLM pass that examines *what actually happened* - abort reason + phase (`PromptConsumed` / `ToolExecuting`), the cli-output tail, `logs/tool-calls.jsonl` liveness, git state (commits / diff / clean), the task goal/prompt, and session-transcript usage - and emits a structured verdict (`legitimer_abbruch`, `empfehlung` ∈ `rerun | staerkeres-reissue | human-review | accept`, `begruendung`, `confidence`) via a `[[ABORT_REVIEW: ...]]` sentinel. A **pure decider** (`PostAbortReviewDecider.Decide`) turns that verdict plus the remaining per-job rerun budget into a concrete `PostAbortAction`: re-issue the same intent, re-issue with stronger framing, accept-and-continue (into auto-review), or escalate to human. `RunOutcomePolicy`'s `NotifyUserAndStop` for an issue that would route to human review is intercepted in `ProjectRunner.OnCliFinishedAsync` and handed to this step; on rerun the run is re-spawned via the existing `RunCliAsync(..., RunIntent.UserContinue, ContinueModes.Continue)` reissue seam.

**Context.** The orchestrator previously treated every silence-watchdog trip or non-zero exit identically: terminate and ask a human. That is correct for a genuine dead end but wrong for the common false positive - a legitimate long-running op (`ng serve` / build / test-server wait / poll-loop) tripping the silence watchdog while the run is still alive and making progress. Those aborts are not failures; bluntly stopping them wastes a human turn and strands recoverable work. The feature (ASS-665 / ASS-676 / ASS-675 under Epic ASS-566) asks the orchestrator to *look before it terminates* and keep the pipeline alive when the abort was not legitimate, while still bounding the automated retries so a confidently-wrong model cannot spin forever.

**Reasoning style.** ADR-0032 to the letter: **the agent classifies, the rule engine decides.** The LLM only emits an opinion (`empfehlung` + `begruendung` + `confidence`); code owns the escalate-vs-rerun call. Three safety mechanisms keep the new live path from regressing the old loud-and-recoverable behaviour: (1) **fail closed** - a null / unparseable verdict (CLI failure, dropped sentinel) escalates to human exactly as today, never silently waves the run through; (2) a **bounded per-job rerun budget** (`PostAbortReviewDecider.DefaultRerunBudget`, default 2) - `rerun` / `staerkeres-reissue` past the budget collapse to escalate, registered in `docs/system/contracts/loop-inventory.md` as `abort-review.rerun-per-job` and enforced by `AbortReviewRerunBreakerTest`; `accept` bypasses the budget (it consumes no rerun); (3) **default-OFF** - `AbortReviewStep.DefaultEnabled = false`, and the interception is skipped entirely when the injected `PostAbortReviewStepService` is null or the per-project step is disabled, so behaviour is byte-identical to current unless a project opts in. On escalate / step-crash the code returns control to the existing battle-tested human-review escalation path rather than reimplementing it.

**Implementation pointers.** [backend/Services/Runner/PostAbortReview.cs](../../../backend/Services/Runner/PostAbortReview.cs) (recommendation/action enums, `PostAbortReviewVerdict`, tolerant sentinel+line parser `PostAbortReviewVerdictParsing`, pure `PostAbortReviewDecider`); [backend/Services/Runner/PostAbortReviewStepService.cs](../../../backend/Services/Runner/PostAbortReviewStepService.cs) (CodeReviewStepService-shaped LLM step: `RuntimePromptService` render, contract I/O under the job folder's `contracts/`, `AdHocClaudeInvoker` parse/record); interception + reissue + in-memory budget tracking in [backend/Services/Runner/ProjectRunner.cs](../../../backend/Services/Runner/ProjectRunner.cs) (`TryRunAbortReviewAsync`, `RecordAbortReviewStep`); DI forwarding in [backend/Services/TaskRunnerService.cs](../../../backend/Services/TaskRunnerService.cs); registration in [backend/Program.cs](../../../backend/Program.cs). Tests: [backend.Tests/Runner/PostAbortReviewStepServiceTests.cs](../../../../backend.Tests/Runner/PostAbortReviewStepServiceTests.cs) and [backend.Tests/Guards/Architecture/AbortReviewRerunBreakerTest.cs](../../../../backend.Tests/Guards/Architecture/AbortReviewRerunBreakerTest.cs).

**Status.** Accepted; backend vertical shipped behind a default-OFF per-project step gate, fully unit-tested. Deferred (explicitly out of this slice): the frontend pipeline-card rendering of the verdict + reasoning (the step is recorded via `PipelineExecutionLog.RecordStep` and so renders as a generic Overview row, but a bespoke card like the auto-review aspects is not built), a live `@billable` prompt probe, and the sister-task config UI for budget / model / enable.

**Update (2026-07-05).** `AbortReviewStep.DefaultEnabled` flipped from `false` to `true` at the operator's direction - the step is now opt-out per project instead of opt-in. The two other safety mechanisms above (fail-closed on an unparseable verdict, the bounded per-job rerun budget) are unchanged and are what make an always-on default acceptable; the per-project `PipelineSteps` override (already wired end-to-end, see `PUT /api/projects/{projectName}/pipeline-step`) still lets a project turn it off. `PipelineCatalogueTests` and `PipelineStepConditionTests` were updated to pin the new default; `frontend/e2e/project/pipeline-step-config.spec.ts` was updated to assert the toggle starts checked.

---

## ADR-0055 - Thinking and reasoning levels are model-catalog capabilities (2026-06-05)

**Decision.** Thinking / reasoning depth is a capability of a concrete `(cliType, model)` pair, not a hardcoded UI rule. `CliModelInfo` now carries `thinkingLevels[]` plus `defaultThinkingLevel`; an empty list means no selector and no CLI flag. Defaults and overrides travel with the model triple everywhere the taskboard already carries agent choice: global client defaults, project defaults, per-pipeline-step defaults, per-task overrides, continue/start overrides, code review requests, and the runner execution envelope. The resolver normalizes invalid or foreign combinations to the selected model's default level and omits flags entirely when the CLI or model has no level support.

**CLI audit.** Local help output was checked on 2026-06-05 before wiring flags. `claude --help` exposes `--effort <level>` with `low`, `medium`, `high`, `xhigh`, and `max`; the Claude runner and Claude one-shot path therefore append `--effort <normalized-level>` for supported Claude models. `codex exec --help` and `codex --help` expose the generic `-c, --config <key=value>` override mechanism; the Codex runner uses `-c model_reasoning_effort="<normalized-level>"`. The Codex help does not enumerate that specific config key, so the verified CLI mechanism is config pass-through rather than a dedicated first-class flag. Gemini and Copilot have no shared level mechanism in this release, so their model catalog entries expose no selector and the runner emits no reasoning flag.

**Reasoning style.** The default hierarchy stays the same shape as model selection: global client default, then project default, then step default, with the most specific configured level winning. If no level is configured, the selected model's catalogue default is materialized. That keeps the UI purely data-driven while making the process start deterministic: unsupported or stale values are normalized before persistence and again before invocation, so a legacy `max` on Sonnet becomes `high`, Haiku produces no level, and a foreign Codex model id produces no reasoning config.

**Implementation pointers.** Capability data lives in [src/AgentTaskboard.Shared/Models/CliThinkingLevels.cs](../../../src/AgentTaskboard.Shared/Models/CliThinkingLevels.cs). CLI argv translation lives in [src/AgentTaskboard.Shared/Models/CliReasoningFlags.cs](../../../src/AgentTaskboard.Shared/Models/CliReasoningFlags.cs). The main run path applies it in `ClaudeCliService` and `CodexCliService`; Claude one-shot calls apply it in [backend/Services/Cli/OneShot/ClaudeOneShot.cs](../../../backend/Services/Cli/OneShot/ClaudeOneShot.cs) for aspect, drift, code review, and abort-review steps. The pure default resolver is [backend/Services/Pipeline/PipelineStepConfigResolver.cs](../../../backend/Services/Pipeline/PipelineStepConfigResolver.cs). The selector is [frontend/src/app/components/cli-model-selector/cli-model-selector.component.ts](../../../../frontend/src/app/components/cli-model-selector/cli-model-selector.component.ts) and renders the level row only when `thinkingLevels` is non-empty.

**Status.** Accepted. This ADR complements ADR-0045's step model routing and ADR-0054's one-shot abort-review step by ensuring model depth follows the same catalogue-driven contract all the way to the CLI invocation.

## ADR-0056 - The dev backend runs against its own slim demo TaskRepository (2026-06-10)

**Decision.** The dev checkout points `TaskRepository` at a **separate, slim demo datastore** (`...\agent-taskboard-workspace-demo`) instead of the production workspace (`...\agent-taskboard-workspace`). The demo store is generated by a versioned, idempotent seed script - [scripts/seed-demo-workspace.mjs](../../../../scripts/seed-demo-workspace.mjs) - that writes a handful of tasks per lane across two demo projects (`Demo App`, `Demo Platform`), a few of them carrying run / token history (`logs/timeline.jsonl`, `logs/session-events.jsonl`, `pipeline-execution.json`, `task.json.lastUsage`, root `adhoc-usage.jsonl`) so the statistics views have data. Re-running the script **resets** the store to a clean, deterministic stand (fixed base timestamps -> byte-identical output) by removing and rewriting only the paths it owns (`projects/`, `.metadata/`, and the workspace-root `adhoc-usage.jsonl` / `project-settings.json` / `tags.json` / `README.md`). Stable is unchanged: it keeps pointing at the production workspace.

**2026-08-09 pinned-capture amendment.** Documentation and marketing captures now treat the versioned snapshot at [scripts/presentation-capture/pinned-seed.json](../../../../scripts/presentation-capture/pinned-seed.json) as their only data source and name outputs with `--pinned`. The snapshot may be refreshed from a real board and task through the explicit [sanitizing export](../../../../scripts/presentation-capture/export-pinned-seed.mjs), which rewrites names, paths, repository references, project keys, task keys, and timestamps before a reviewed snapshot update. Capture itself never reads the source workspace. This replaces the earlier synthetic-only non-goal for documentation data; task-run evidence keeps its independent `--real`, `--mocked`, and `--composite` provenance labels.

**2026-08-17 demo-content amendment.** The same seed also writes the **project knowledge** of both demo projects: one Wiki tree per project (`projects/<key>/docs/**`, the docs folder being the Wiki by convention) and a six-document Dossier gallery under `projects/demo-app/docs/dossiers/<id>/{index.html,workbench.json}` that covers the full lifecycle vocabulary in both projections, plus the canonical card edge `task.json.references.workbenches`. Five documents store the v2 `lifecycleState` values `in-progress`, `decided` (twice), `documented`, and `done`; the sixth is deliberately a v1 document storing `status: decision-pending`, which is what supplies the remaining `review-requested` state. The gallery therefore renders as all five of `in-progress`, `review-requested`, `decided`, `documented`, `done` and, through the v1 status projection, as all five of `active`, `decision-pending`, `decided`, `documented`, `archived`, so both catalogue vocabularies are exercised by one seed. That content comes from a second committed input, [scripts/presentation-capture/pinned-demo-content.json](../../../../scripts/presentation-capture/pinned-demo-content.json), which is **authored rather than exported**: the knowledge content of a publicly browsable instance must not be derived from a real workspace at all, so the sanitizing export keeps owning the task snapshot only. Determinism, the production guard, and the idempotent reset are unchanged; [scripts/seed-demo-workspace.test.mjs](../../../../scripts/seed-demo-workspace.test.mjs) proves byte-identical generation, lane and lifecycle coverage, and that nothing under `projects/` carries a source identity.

**2026-11-11 owner-day amendment.** The generator now commits each demo project's Wiki and Dossiers before first boot and seeds the project registry with `DEMO` and `PLAT` short codes and counters above the generated keys. It writes `tags.json` as the backend's list of tag entries. Pinned visitor content and repository commit ids remain reproducible; absolute registry paths and Git index metadata depend on the destination. The opt-in `--owner-day` variant moves lifecycle timestamps into the current day and adds simulated refusal and red batch evidence plus a concept card linked to the open retention decisions. The fixed snapshot remains the default for presentation capture.

**Context.** Both the dev and stable checkouts under `agent-taskboard-devspace/` pointed `TaskRepository` at the same `agent-taskboard-workspace` (~1300 tasks: agent-taskboard ~815 incl. ~748 archive + Runbook ~516). Two costs stacked up: (a) a dev backend brought up for debugging loaded the entire heavy production bestand (~650 MB resident, slow start), and (b) two backends sharing one workspace race on the same job folders. ADR-0044 solved the race structurally by making dev a `test-subject` whose pickup branch is unreachable, but the shared workspace was still the *reason* the role gate had to exist. Giving dev its own store removes the shared-workspace coupling at the source: dev starts slim (target: two-digit MB) against reproducible demo data, and it can run in parallel with stable because there is no longer a common folder for the two pickup ticks to collide on.

**Relationship to ADR-0044.** ADR-0044's role gate and `.pickup-lock.json` are **not repealed** - they remain the structural defense for any backend that still shares a workspace (and the belt-and-braces if a demo store is ever pointed at production by mistake). What this ADR relaxes is the *operational* consequence: "dev offline by default" was a workaround for the shared-workspace race, and a dev backend on its own demo store no longer races stable, so dev may be brought up in parallel for development and testing. Dev stays `Runner:Role = test-subject` regardless: the demo cards are seeded with `RunnerMode: manual` and `AutoCommit: false` so a dev backend never auto-runs demo work even when it is up.

**Non-goals.**
- Committing `appsettings.Local.json`. The per-checkout local override stays gitignored (ADR-0042 / existing contract); this ADR ships the seed script + the `appsettings.Local.json.example` guidance, and the operator points dev's local override at the demo root.
- A live or automatic migration of real tasks into the demo store. A reviewed, sanitized pinned-snapshot update is allowed by the 2026-08-09 amendment, but capture never follows source data live.
- Seeding `.metadata/workspaces.json` from the script. The backend still creates the default workspace on first boot. The 2026-11-11 amendment seeds `projects.json` so card and Dossier keys agree with the project short codes.
- Auto-failover or promoting dev to orchestrator. Unchanged from ADR-0044: role is a static config decision.
- A second seeded store for stable, or any production-data fixture. Stable owns the production workspace and only that.

**Reasoning style.** Cut the coupling at the data layer rather than papering over it at the runtime layer. ADR-0044 made the *race* survivable; this ADR removes the *shared resource* that made the race possible, which is the cheaper long-term invariant. The seed is deterministic-by-construction (fixed `BASE` timestamp, no clock reads) so "(re-)seed" and "reset to a clean stand" are the same operation - idempotency is a property of the data, not a cleanup step bolted on after. A production guard in the script (`reject any --root that ends in agent-taskboard-workspace`) makes the dangerous mistake - seeding over production - structurally impossible rather than merely discouraged.

**Implementation pointers.** [scripts/seed-demo-workspace.mjs](../../../../scripts/seed-demo-workspace.mjs) (the idempotent seed: fixture definition, per-task writers matching the on-disk `projects/<key>/tasks/<bucket>/<KEY>/{task.json,prompt.md,logs/,pipeline-execution.json}` layout, workspace-root statistics files, the production guard, and the `--root` / `ATP_DEMO_ROOT` override). [backend/appsettings.Local.json.example](../../../../backend/appsettings.Local.json.example) documents the dev-vs-stable `TaskRepository` + `WatchPaths` choice and the one-time seed command. Default demo root: `C:\Projects\agent-taskboard-workspace-demo`. Verified idempotent on 2026-06-10 by seeding two fresh roots and a re-seed and diffing byte-for-byte (`diff -r` clean).

**Status.** Accepted. Seed script + example guidance ship in this change; the dev operator points `appsettings.Local.json` at the demo root and runs `node scripts/seed-demo-workspace.mjs` once. ADR-0044's role gate + pickup lock remain in force; this ADR relaxes only the "dev offline by default" operational rule for a dev backend on its own demo store.

---

## ADR-0057 - Always-Worktree-Garantie: every coding run is worktree-isolated, including single-slot resume/reissue, with a main-checkout guard (2026-06-22)

**Decision.** A **coding** run **always** executes inside its own isolated `task/<id>` worktree - **every** time, independent of slot count and independent of run intent. This holds at `maxParallelism == 1` (the sequential, single-slot default) exactly as it does at `> 1`, and it holds for a fresh pickup, a reissue, a resume, and a crash-recovery continuation alike. The shared **main checkout** (the project root, on the resolved integration branch, commonly `develop` or the repository default branch such as `main`) is **read-only reference + the integration target only**; a coding agent's working directory must never be pointed at it. Two invariants enforce this: (1) **no silent fallback** - if worktree prepare/reuse fails, the run is **deferred/serialised**, never run in the main checkout; (2) a **main-checkout guard** - if a coding run nonetheless resolves to the main-checkout path, the runner **refuses to start it and escalates**, rather than letting it dirty the shared tree. The worktree is **per-task, not per-run**: a resume/reissue **reuses** the existing `task/<id>` worktree+branch. Read-only modes (`planning` / `research`) and epic-planning runs mutate nothing and so legitimately run **in-place** in the main checkout; a non-git workspace has no worktree machinery and also falls back to in-place.

**Context.** [ADR-0052](#adr-0052---intra-project-parallelism-is-now-an-opt-in-orchestrator-gated-capability-2026-05-31) introduced worktree isolation, but framed it around the **parallelism** axis: worktrees were the mechanism that let a *second/third/Nth* slot run concurrently without two agents sharing a working tree. That framing left a real gap at `maxParallelism == 1`: the **primary/single slot** - and specifically **resume and reissue** runs on it - still executed in the main checkout, because "you're the only slot, so there's nothing to isolate against" looked safe. It was not. Bug **ASS-1732** ("Resume-/Reissue-Runs (Primary-Slot) laufen im Main-Checkout statt im Task-Worktree") showed a single-slot resume editing the shared `develop` checkout directly, cross-contaminating it with one task's in-flight work and other tasks' dirty state. The fix (commit `904c1f0e`) reframed the invariant from "isolate *because* of parallelism" to "isolate *because* a coding run mutates the source tree" - which is true for **one** slot just as much as for **N**. This ADR records that reframing, which ADR-0052 does not cover, plus the **main-checkout guard** that backstops it.

**Non-goals.**
- Isolating read-only runs. `planning` / `research` (per ADR-0052's read-only task mode) and epic-planning runs write nothing, so forcing a worktree on them buys nothing and is explicitly skipped (`WorktreeRunPolicy.RequiresWorktree` returns `false` for them). They run in the main checkout and never trip the guard.
- Falling back to the main checkout when worktree setup fails. The whole point of ASS-1732 is that "couldn't make a worktree, so just run in the shared tree" is the bug. On a failed prepare/reuse the run is **deferred and serialised**; it is never silently down-graded to the main checkout.
- Resuming a CLI session across working directories. A recorded session is keyed by the cwd it was born in; a freshly-cut worktree means any prior session lived elsewhere (the old main checkout), so the resume is refused and the run starts a fresh session. Only a **reused** worktree may resume.
- Cutting a new worktree per run. The worktree is per-task; resume/reissue/crash-recovery reuse the same `task/<id>` worktree+branch, and teardown is deferred to the terminal accept/escalate point (not per-run) so a follow-up can reuse it.
- A new policy knob. This is not configurable: there is no "allow coding runs in the main checkout" switch. The behaviour is an invariant, not a setting.

**Reasoning style.** Separate "must this run be isolated?" from "may another slot be admitted?". ADR-0052's `ParallelSlotPolicy` answers admission; this ADR's `WorktreeRunPolicy` answers isolation + working-directory legality, and the two are deliberately kept as independent pure functions so each can be unit-tested without a runner. Tie the isolation requirement to the **property that makes it necessary** (a coding run mutates the source tree), not to the *occasion* that first surfaced it (parallelism) - that reframing is what closes the single-slot gap. Then make the invariant **loud and fail-closed**, matching the "deterministic guard, not prompt trust" instinct of ADR-0002: a coding run that somehow resolves to the main checkout is an invariant breach, so the runner refuses + escalates (with a `worktree-containment` chat note and timeline/pipeline-step record) rather than allowing a "probably fine" shared-tree edit. A post-run **containment check** (compare the main checkout's porcelain status before vs after) catches any leak that slipped past the pre-run guard and skips integration if the shared tree was touched.

**Implementation pointers.** Pure policy: [backend/Features/Runner/WorktreeRunPolicy.cs](../../../../backend/Features/Runner/WorktreeRunPolicy.cs) (`RequiresWorktree` - coding always, read-only / epic-planning never; `IsMainCheckoutViolation` - the guard condition; `CanResumeSession` - cwd-keyed session-resume gate; `PathsEqual` normalisation). Branch basis resolution lives in [backend/Features/Git/GitService.cs](../../../../backend/Features/Git/GitService.cs) (`ResolveIntegrationBranch`): use the configured project branch when it exists, otherwise fall back to the repository default branch so main-only repositories do not fail on `develop`. Runner wiring in [backend/Features/Runner/ProjectRunner.cs](../../../../backend/Features/Runner/ProjectRunner.cs): the always-worktree pickup path (`WorktreeRunPolicy.RequiresWorktree` + `Worktree.PrepareOrReuse`, ~L1825-1895), the **no-fallback** serialise-on-failure branch (~L1858-1890), the **main-checkout guard** that refuses + escalates (`IsMainCheckoutViolation`, ~L1909-1930), the per-run containment snapshot (`MainCheckoutStatusBefore`, ~L1939), the fresh-session decision for a freshly-cut worktree (`CanResumeSession`, ~L2089-2096), post-run containment + integration (`IntegrateWorktreeRunAsync` / `MainCheckoutChangedDuringWorktreeRun` / `RecordWorktreeContainment`), and the prompt-side `BuildWorktreeContainmentNotice` that tells the agent its worktree is the only legal cwd. Tests: [backend.Tests/Runner/WorktreeRunPolicyTests.cs](../../../../backend.Tests/Runner/WorktreeRunPolicyTests.cs) pins the pure-logic matrix (coding-vs-read-only requires-worktree, the main-checkout guard across fresh/reissue/resume/recovery, and the session-resume gate); [backend.Tests/Projects/WorktreeIsolationTests.cs](../../../../backend.Tests/Projects/WorktreeIsolationTests.cs), [backend.Tests/Runner/WorktreeTaskLifecycleTests.cs](../../../../backend.Tests/Runner/WorktreeTaskLifecycleTests.cs), [backend.Tests/Projects/GitWorktreePrimitivesTests.cs](../../../../backend.Tests/Projects/GitWorktreePrimitivesTests.cs), and [backend.Tests/Projects/GitServiceWorktreeRunCommitTests.cs](../../../../backend.Tests/Projects/GitServiceWorktreeRunCommitTests.cs) cover the prepare/reuse/teardown lifecycle, isolation, branch-basis fallback, and worktree-run commit primitives.

**Status.** Accepted. Sharpens [ADR-0052](#adr-0052---intra-project-parallelism-is-now-an-opt-in-orchestrator-gated-capability-2026-05-31): worktree isolation is not a parallelism-only mechanism but the invariant for **all** coding runs, single-slot resume/reissue included, backed by a fail-closed main-checkout guard. ADR-0052 remains the home of the parallel-admission / merge-queue / read-only-mode design; this ADR is the always-isolate guarantee that sits underneath it.
---

## ADR-0058 - `/api/jobs` compatibility alias removed; route is `/api/tasks` only (2026-06-22)

> Note: originally landed as a second "ADR-0057" via an unresolved merge of two
> parallel branches; renumbered to ADR-0058 on 2026-07-07 when the conflict
> markers were cleaned up. Numbering stays monotonic; no content changed.

**Decision.** The HTTP surface exposes the task domain under a single canonical prefix, `/api/tasks`. The `/api/jobs` group in [backend/Host/EndpointMapping.cs](../../../../backend/Host/EndpointMapping.cs) - which re-mounted `MapTaskCrudEndpoints` + `MapTaskMergeEndpoints` on a second prefix purely for backward compatibility - is deleted, and every consumer (e2e specs, `tools/perf-report/*.mjs`, backend integration tests, the `job-api` skill (since renamed to `task-api`), and the active docs) now calls `/api/tasks`. The request DTO `CreateJobRequest` is renamed to `CreateTaskRequest` so the last "Job" noun in the create path matches the domain.

**Context.** The domain has been called **Task** internally for a long time; "Job" survived only in this route alias and the create DTO. The alias was dead weight: it doubled the route table for the CRUD + merge handlers, invited drift (a new `/api/tasks` route would silently not exist under `/api/jobs`), and kept teaching every new consumer that two equivalent prefixes exist. The IST-Stand analysis found no operator scripts (`.sh`/`.ps1`) depending on `/api/jobs`, so a grace-period 308 redirect was unnecessary - a clean removal is cheaper than a deprecation shim nobody needs.

**Non-goals.**
- Encapsulating `watchPath` behind `shortCode`/`projectId` (the API still accepts the raw `watchPath` query param). That is the larger Phase 2 of the same cleanup epic, tracked as a separate slice; it is a contract change and gets its own ADR when it lands.
- Any behavior change to lanes, pipeline, or the runner. This is a pure identification/naming refactor: the handlers are byte-identical, only the prefix they mount under changed.
- A 308 redirect shim. Considered and rejected because no external script consumes the alias; reintroduce one only if a real external consumer appears.

**Reasoning style.** One public name per concept. When a compatibility alias has no remaining external consumer, deleting it is the load-bearing simplification - the cost of an unused second route is paid forever in cognitive overhead and drift risk, while removal is a one-time mechanical consumer sweep. Historical ADR entries above that mention `/api/jobs` are left intact per this file's "never silently delete history" rule; they describe the surface as it was when written.

**Implementation pointers.** [backend/Host/EndpointMapping.cs](../../../../backend/Host/EndpointMapping.cs) (the `var jobs = app.MapGroup("/api/jobs")` block removed); [backend/Shared/Models/TaskRequests.cs](../../../../backend/Shared/Models/TaskRequests.cs) (`CreateTaskRequest`); [backend/Features/Tasks/TaskMergeEndpoints.cs](../../../../backend/Features/Tasks/TaskMergeEndpoints.cs) (doc comment); [backend.Tests/Tasks/MergeEndpointsIntegrationTests.cs](../../../../backend.Tests/Tasks/MergeEndpointsIntegrationTests.cs) / [backend.Tests/Tasks/TaskBatchMoveTests.cs](../../../../backend.Tests/Tasks/TaskBatchMoveTests.cs) / [backend.Tests/Cross/TasksEndpointPerfTests.cs](../../../../backend.Tests/Cross/TasksEndpointPerfTests.cs) (now pin `/api/tasks`); [tools/perf-report/](../../../tools/perf-report) and the `frontend/e2e` specs (route strings + `page.route` regexes); [.agents/skills/task-api/SKILL.md](../../../../.agents/skills/task-api/SKILL.md).

**Status.** Accepted. Phase 1 of the "API aufräumen" epic; Phase 2 (`watchPath` encapsulation) remains open.

---

## ADR-0059 - Remote execution is a major goal: Linux runner hosts + a central task-server URL (2026-07-07)

**Decision.** Remote execution is promoted from explicit non-goal to a **major goal** of the platform. Target topology: coding-agent CLIs and Playwright run on one or more **remote Linux runner hosts** (SSH-provisioned), while tasks live behind a **task server reachable under one central URL**; the operator machine keeps only the browser seat and the Windows-native dev seat (ADR-0015 unchanged). The plan of record was `docs/research/remote-ready-kickoff-2026-07.md` (decisions D1–D7, phases 0–4; retired 2026-07-19, succeeded by [distributed-agent-studio-target-architecture.md](../../../concepts/distributed-agent-studio-target-architecture.md)); the architectural contracts it must satisfy are the Server/Runner split in `task-execution-and-log-architecture.md` (migration steps 4–6; now folded into the same successor) and the multi-system lease contract in [parallel-task-execution.md](../../../concepts/parallel-task-execution.md) §8.2C (one authoritative task server, fencing tokens, code distribution via git origin only).

**Context.** The single Windows machine carries backends, two ng-serve frontends, every CLI agent, every Playwright run, dev-server previews, and the operator's own interactive work — the resulting contention and start/babysit cost triggered the 2026-07 remote-ready kickoff. The groundwork already existed: the 2026-05 platform trilogy catalogued what gets easier on Linux, ADR-0044 explicitly deferred any remote topology to "the explicit lease/runner contract", and the concept docs specified the split without an implementation commitment. This ADR supplies that commitment.

**Non-goals.**
- Moving the dev seat off Windows. ADR-0015 stands; this is about where *execution* happens, not where development happens.
- Best-effort file sync between task stores. Rejected per §8.2C: one authoritative task server, no dual writers; local task folders are demoted to cache/projection when the split lands.
- Distributing code through the task store. Runners fetch `task/<id>` branches from git `origin` (ADR-0019/0050/0057 unchanged).
- Exposing anything publicly before auth lands. The central URL gets TLS + real authentication (kickoff D4) before any port is reachable beyond SSH; `X-Client-Id` alone is a registration boundary, not auth.
- Multi-tenant/team features. Remote execution serves the solo-first operator; team topologies remain out of scope.

**Reasoning style.** Land the reversal as a sequence of independently shippable phases, each leaving the single-machine setup fully working (kickoff phases 0–4: SSH host → Linux smoke → central URL with auth → runner split behind the lease contract → remote Playwright/previews). Reuse prepared seams instead of inventing new ones: `PROJ-NNN` identity (ADR-0042) replaces path-as-identity, the existing-but-unused lease and log-ingestion APIs become the runner protocol, the SPA's relative-URL discipline makes a reverse proxy sufficient. Where a written document contradicts the new goal (the security overview's "remote orchestration is an explicit non-goal"), rewrite the document rather than leaving drift.

**Implementation pointers.** Plan of record: `docs/research/remote-ready-kickoff-2026-07.md` (retired 2026-07-19, succeeded by [distributed-agent-studio-target-architecture.md](../../../concepts/distributed-agent-studio-target-architecture.md); the original was a ground-truth coupling survey with file-level citations, decision list D1–D7, phase plan, SSH-host first-contact checklist). Contracts: `docs/concepts/task-execution-and-log-architecture.md` (retired, folded into the successor), [docs/concepts/parallel-task-execution.md](../../../concepts/parallel-task-execution.md) §8.2C. Prepared seams: `ITaskScanner` (documented HTTP-client binding point), lease API ([backend/Features/Tasks/LeaseEndpoints.cs](../../../../backend/Features/Tasks/LeaseEndpoints.cs)), log ingestion ([backend/Features/Diagnostics/LogIngestionEndpoints.cs](../../../../backend/Features/Diagnostics/LogIngestionEndpoints.cs)), `PROJ-NNN` registry (ADR-0042), `proxy.dynamic.cjs` / `PW_BASE_URL` / `PW_BACKEND_URL` overrides.

**Status.** Accepted. Supersedes the "remote orchestration is an explicit non-goal" product statement in `docs/operations/security/overview.md` (rewrite tracked in the kickoff, §8). ADR-0015 (Windows-native dev seat), ADR-0044 (role + pickup lock on a shared local workspace), and the worktree guarantees (ADR-0052/0057) remain in force; phases 3+ of the kickoff replace `.pickup-lock.json` with the lease contract for remote runners only.

---

## ADR-0060 - The Codex product default follows the installed CLI, not a hardcoded catalog (2026-07-10)

**Decision.** For `cliType: codex`, the default model and its reasoning level are **derived from the installed codex CLI**, not fixed in code. `CodexModelDiscovery` probes the local CLI (`codex debug models`), and every catalog it returns publishes a detected default into `ModelMetadataRegistry` (`SetDetectedCodexDefault`). `ModelMetadataRegistry.DefaultForCli("codex")` then returns the CLI-advertised flagship (`gpt-5.6-*`) when present, and the account-valid `gpt-5.5` baseline (AGT-1941) when it is not. The `gpt-5.6-*` family is **deliberately not** a static `ModelMetadataRegistry` entry: it surfaces in the catalog and becomes the default purely from live detection, and disappears again if the CLI stops advertising it. The default reasoning level is the **top of the CLI-derived thinking-level ladder** (`gpt-5.6` → `ultra`, `gpt-5.5` → `xhigh`, `gpt-5-codex` → `high`), extending ADR-0055's model-catalog-capability model to "biggest reasoning value the installed CLI supports for the model."

**Context.** The operator directive (2026-07-10) was that a new `gpt-5.6` model must become visible **when it is available on the CLI** (availability should follow the CLI, not a hardcode) and that `gpt-5.6` + the maximum reasoning value (`ultra`) become the default for GPT/Codex tasks. The prior state hardcoded `gpt-5.5` as the Codex default in the static registry (AGT-1941, after `gpt-5-codex` began returning 400 on ChatGPT accounts). Hardcoding `gpt-5.6` next would repeat the same drift: the catalog would lie whenever the installed CLI and the code disagree. Live verification on the operator machine (codex-cli 0.144.0) confirmed `gpt-5.6-sol` lists with `supported_reasoning_levels` including `xhigh` and `ultra`, and that `ultra` is accepted server-side (no AGT-1941-style 400), so detection, not a constant, is the correct source of truth.

**Non-goals.**
- Adding `gpt-5.6-*` to the static registry. It is detection-only; a static entry would reintroduce the exact code-vs-CLI drift this ADR removes.
- A per-surface model list. The New-Task dialog, Composer, Board, and server-side materialization all consume the one `ModelMetadataRegistry` / `/api/cli/codex/models` path, with no second list.
- A settings knob for "which Codex model is default." The default is derived; an explicit per-task/owner choice still wins and is normalized to the model's ladder (ADR-0055), but there is no separate "default model" setting to keep in sync.
- Owning the thinking-level ladder here. The ladder (`ultra` tier, `gpt-5.6-*` recognition) lives in the `CodingAgentRunner` package; this repo adopts 0.5.0 and reads `CliThinkingLevels`. On the older 0.3.1 ladder `gpt-5.6` was unknown and `xhigh` normalized down to `medium`.

**Reasoning style.** Derive from the environment, do not mirror it in a constant. When the installed tool already knows the answer (which models exist, which reasoning levels they accept), the product reads that answer through one published lever rather than maintaining a parallel list that silently drifts. Fail back to the last-known-good static baseline (`gpt-5.5`, AGT-1941), never to a guessed newer model, so an unqueryable CLI degrades to a safe, account-valid default instead of an empty or invalid one. Because a `null` detection clears the lever, the baseline can never be pinned to a stale detection.

**Implementation pointers.** Detection + publish: [backend/Features/Cli/Pty/CodexModelDiscovery.cs](../../../../backend/Features/Cli/Pty/CodexModelDiscovery.cs) (`ParseDebugModelsJson`, `PickDetectedDefault`, `Publish`, `FallbackCatalog`). The single default lever: [backend/Shared/Models/CliModels.cs](../../../../backend/Shared/Models/CliModels.cs) (`ModelMetadataRegistry.SetDetectedCodexDefault` / `DefaultForCli` / `DefaultThinkingLevelForCli` / `ResolveThinkingLevel`). Default sites that route through it: [backend/Features/Tasks/TaskMutationService.cs](../../../../backend/Features/Tasks/TaskMutationService.cs) (create / cli-type switch / backfill) and the invocation floor [backend/Features/Cli/Execution/BuiltInCliBehaviors.cs](../../../../backend/Features/Cli/Execution/BuiltInCliBehaviors.cs) (`DefaultCodexModel`). Boot warm-up: [backend/Host/Program.cs](../../../../backend/Host/Program.cs) (`codex-model-warmup-*`, gated by `CodexModels:WarmupOnBoot`). Package: `CodingAgentRunner` 0.5.0 in [backend/OrchestratorApi.csproj](../../../../backend/OrchestratorApi.csproj). UI: [frontend/src/app/features/cli/models/model-ids.ts](../../../../frontend/src/app/features/cli/models/model-ids.ts) (`gpt56Sol`, fixtures/initial-state only). Operational reference: [docs/system/cli/skills/cli-codex.md](../../cli/skills/cli-codex.md) § "Model handling". Tests: [backend.Tests/Agents/CodexDetectedDefaultTests.cs](../../../../backend.Tests/Agents/CodexDetectedDefaultTests.cs), [backend.Tests/Agents/CodexModelDiscoveryTests.cs](../../../../backend.Tests/Agents/CodexModelDiscoveryTests.cs), [backend.Tests/Agents/AgentDefaultsMaterializationTests.cs](../../../../backend.Tests/Agents/AgentDefaultsMaterializationTests.cs).

**Status.** Accepted. Extends [ADR-0055](#adr-0055---thinking-and-reasoning-levels-are-model-catalog-capabilities-2026-06-05) (thinking/reasoning as model-catalog capabilities) to a detection-driven default, and supersedes the AGT-1941 posture that `gpt-5.5` is a fixed constant: `gpt-5.5` is now the fallback baseline, not the ceiling.
---

## ADR-0061 - Orchestrator settings are a two-tier config: project override wins over workspace default wins over platform constant (2026-07-11)

**Decision.** The orchestrator's *workspace-shaped* knobs - the orchestrator model, its thinking/reasoning level ([ADR-0055](#adr-0055---thinking-and-reasoning-levels-are-model-catalog-capabilities-2026-06-05)), and the [ADR-0026](#adr-0026) prep autonomy level - resolve through a single deterministic chain: **project override → workspace default → platform constant default**. A new `WorkspaceSettings` record sits beside `WorkspaceRecord` (keyed by `WorkspaceRecord.Id`), exactly parallel to how `ProjectSettings` sits beside `ProjectRecord`, and holds the per-workspace defaults. One pure resolver, `OrchestratorSettingsResolver`, owns the precedence; an injectable `OrchestratorDefaultsProvider` wraps it for runtime consumers that hold only a project name, looking up the project's owning workspace through the registry ([ADR-0042](#adr-0042---workspace--project-identity-registry-watchpaths-demoted-to-bootstrap-2026-05-24)). The remaining process-wide supervisor/orchestrator flags from the retired standalone modal are **deliberately not** made workspace-shaped and stay a single platform-global value (see Non-goals).

**Context.** The standalone "Orchestrator settings" modal (`OrchestratorSettingsModalComponent` → `OrchestratorLogicPanelComponent`) exposed 10 flags as **one flat global config** with no project or workspace scoping: writes went to a single `appsettings.Local.json` next to whichever backend was running and triggered a whole-process `IConfiguration.Reload()`. Meanwhile the model / thinking-level / autonomy knobs were already resolved **per project** at their read sites, but had no tier above the project - so an operator could not say "every project in this workspace defaults to Opus" without editing each project. The registry ([ADR-0042](#adr-0042---workspace--project-identity-registry-watchpaths-demoted-to-bootstrap-2026-05-24)) had made `WorkspaceRecord` a first-class grouping entity, but it carried **zero settings fields** - nothing in the codebase persisted a value "per workspace." A near-identical precedence resolver already existed for pipeline steps (`PipelineStepConfigResolver`: step → project → globalDefault → catalogue default), but every call site passed its `globalDefault` as `null` - a dead extension point whose *shape* was right but whose middle tier was never wired. This ADR fills that gap with a real workspace tier for the three genuinely workspace-shaped knobs.

**Non-goals.**
- **Moving all 10 modal flags to the workspace tier.** Seven of them (`Supervisor:MetaCycleEnabled` / `SoftReasoningEnabled` / `HardCheckEnabled` / `ChatNoteEnabled` / `AutoInterventionEnabled` / `AutoInterventionRateLimit` / `AutoInterventionSeverityThreshold`, plus `ReviewDecisionOrchestrator:Enabled` / `IntervalSeconds` and `Orchestrator:PrepEnabled`) gate whole hosted-service loops for the backend **process** and are read at the top of each `ExecuteAsync`/tick, *before* any project or workspace scope exists. A per-workspace tier there would carry no product value and would force restructuring several `BackgroundService`s. They stay a single platform-global value edited through `OrchestratorConfigService` / `appsettings.Local.json`. Only model / thinking-level / autonomy are workspace-shaped.
- **A data migration or seed.** Because the seven+ flags stay in `appsettings.Local.json` untouched and the three workspace-shaped fields never had a prior *global* value, the new store starts empty and the resolver falls straight through to the platform constant - byte-for-byte identical to pre-migration behaviour until an operator sets a workspace default. Nothing already configured on an operator's machine is reset. No seed step was written *because* none is needed; writing one would have been the risk, not the safety.
- **Making usage caps or the default agent workspace-scoped.** `ClientDefaultsService` (default CLI/model/thinking) and `CliQuotaCapsService` (usage caps) remain single global singletons; this ADR scopes orchestrator settings only. Those two keep their read-only "Inherited" cards with the deep link.
- **A per-workspace override of the process-wide flags disguised as UI.** The new card exposes only the workspace-shaped fields; it does not surface the seven platform-global flags at a workspace scope.
- **`IntakeEnabled` as a workspace default.** It stays project-only; it is a per-project on/off, not a workspace-shaped default.
- **A tolerant-lookup that silently invents a workspace.** A project whose name does not map to a registry record (or whose workspace has no settings) resolves with a *null* workspace tier, i.e. project-override-then-platform-default - never a fabricated workspace default.

**Reasoning style.** One resolver, one precedence, tested as a pure function; wire it in behaviour-preservingly. Mirror the existing `PipelineStepConfigResolver` *shape* (a pure static that returns the winning value plus its source and every candidate tier) but insert the **real** workspace tier the pipeline resolver left as a dead `null`. Make the runtime wrapper (`OrchestratorDefaultsProvider`) *optional / tolerant* at every read site so a null provider or an unmapped project collapses to the old project-only chain - that is what lets the change ship without a feature flag and without touching a single existing test's expectations. Decide workspace-shapedness by the property that makes a knob scopable (is it read *within* a project/workspace context, or does it gate a process-wide loop before any scope exists?), not by "it was in the old modal, so move it." Say the split out loud (three knobs move, seven stay) rather than mechanically relocating all 10. Persist parallel to the sibling that already works: `WorkspaceSettingsService` copies `ProjectSettingsService`'s atomic tmp-write-then-move + LocalAppData-fallback persistence, keyed by workspace id, so there is one persistence idiom to reason about, not two.

**Implementation pointers.** Model: [backend/Shared/Models/WorkspaceSettings.cs](../../../../backend/Shared/Models/WorkspaceSettings.cs) (`WorkspaceSettings` record + versioned `WorkspaceSettingsFile` wrapper). Resolver + provider: [backend/Features/Registry/OrchestratorSettingsResolver.cs](../../../../backend/Features/Registry/OrchestratorSettingsResolver.cs) (`ResolveModel` / `ResolveModelOverride` / `ResolveThinkingLevelOverride` / `ResolveAutonomy`, each returning the source tier; `OrchestratorDefaultsProvider.WorkspaceForProject` resolves the owning workspace via [ProjectRegistry](../../../../backend/Features/Registry/ProjectRegistry.cs)). Persistence: [backend/Features/Registry/WorkspaceSettingsService.cs](../../../../backend/Features/Registry/WorkspaceSettingsService.cs) (`<TaskRepository>/.metadata/workspace-settings.json`). Endpoints: [backend/Features/Registry/WorkspaceSettingsEndpoints.cs](../../../../backend/Features/Registry/WorkspaceSettingsEndpoints.cs) (`GET /api/workspaces/{id}/settings`, `PUT .../orchestrator-model`, `PUT .../autonomy`; 404 on unknown id). Wiring: [backend/Host/Program.cs](../../../../backend/Host/Program.cs) (DI singletons) + [backend/Host/EndpointMapping.cs](../../../../backend/Host/EndpointMapping.cs) (route mapping). Read sites (all behaviour-preserving): [backend/Features/Runner/ProjectRunner.cs](../../../../backend/Features/Runner/ProjectRunner.cs) (orchestrator model override, both boot and per-run paths; optional provider), [backend/Features/Runner/IntakeHostedService.cs](../../../../backend/Features/Runner/IntakeHostedService.cs) + [backend/Features/Supervisor/OrchestratorPrepHostedService.cs](../../../../backend/Features/Supervisor/OrchestratorPrepHostedService.cs) (autonomy level), [backend/Features/Runner/TaskRunnerService.cs](../../../../backend/Features/Runner/TaskRunnerService.cs) (runner construction threads the provider). Tests: [backend.Tests/Projects/OrchestratorSettingsResolverTests.cs](../../../../backend.Tests/Projects/OrchestratorSettingsResolverTests.cs) (precedence, source reporting, blank-as-unset, "autonomy 0 is a real value not unset," clamping) and [backend.Tests/Projects/WorkspaceSettingsServiceTests.cs](../../../../backend.Tests/Projects/WorkspaceSettingsServiceTests.cs) (per-workspace scoping, persistence round-trip). Frontend: [frontend/src/app/services/workspace-orchestrator-settings.service.ts](../../../../frontend/src/app/services/workspace-orchestrator-settings.service.ts) + the editable "Orchestrator" card in `project-settings-panel.component.{ts,html,scss}` (model + autonomy, editable from a workspace context / read-only-with-deep-link from a project), covered by [frontend/e2e/project/project-settings-panel.spec.ts](../../../../frontend/e2e/project/project-settings-panel.spec.ts).

**Status.** Accepted. The two-tier resolver, the workspace store + endpoints, and the editable model/autonomy card are in and behaviour-preserving.

**Modal retirement (AGT-1812 follow-up, 2026-07-11).** The standalone `OrchestratorSettingsModalComponent` is now **retired**. Its content - `OrchestratorLogicPanelComponent`, which edits the seven+ process-global lifecycle flags kept platform-wide by this ADR - was relocated into the **Global** group of the one consolidated Settings view (AGT-2035) as a new `orchestrator` section (`WorkspaceOverlaysComponent`, deep-linkable at `#/workspace/settings/orchestrator`, panel test id `orchestrator-config-overlay`). Placing it under **Global** (not Workspace) is the deliberate UI counterpart of the scoping decision above: these flags are one instance-wide value, so they sit beside Appearance / Updates / Workspaces, not beside the per-workspace defaults. The current Studio-shell Admin → System entry, the legacy-shell header Dev-tools "Orchestrator config" item, and the orchestrator side-sheet ⚙ gear all route through `App.openOrchestratorSettings()`. That method selects `WorkspaceOverlaysService.openOrchestrator()` and, in Studio layout, opens the inline Workspace settings editor tab. The modal's bespoke `orchestratorSettingsOpen` localStorage flag was removed (the section is URL-hash addressable instead) and the stale key is cleared on boot. Retirement pointers: [workspace-overlays.service.ts](../../../../frontend/src/app/features/shell/state/workspace-overlays.service.ts), [workspace-overlays.component.ts](../../../../frontend/src/app/features/shell/components/workspace-overlays/workspace-overlays.component.ts)/`.html`, [app.ts](../../../../frontend/src/app/app.ts) (`openOrchestratorSettings`), covered by [frontend/e2e/orchestrator/orchestrator-config-panel.spec.ts](../../../../frontend/e2e/orchestrator/orchestrator-config-panel.spec.ts) and `orchestrator-side-sheet.spec.ts`.

Remaining loose ends tracked for follow-ups (not blocking this ADR): (1) `ResolveThinkingLevelOverride` is built and tested but not yet consumed at a runtime read site or exposed in the card - inert plumbing until a thinking-level control lands; (2) the card resolves the owning workspace client-side by matching against the workspace list rather than reusing the backend registry lookup - a fragility worth collapsing when a dedicated per-workspace settings surface is built.

---

## ADR-0062 - The in-app orchestrator read context (ORCH-1) is one shared, scoped, read-only digest builder (2026-07-11)

**Decision.** One backend service, `OrchestratorContextDigestService`, is the single builder of the orchestrator's application read context, and **both** chat entry points consume it: the visible side-sheet path (`OrchestratorChat`, `/api/runner/{contextKey}/orchestrator-chat`) and the canonical session-turn path (`OrchestratorTurnService`, `/api/orchestrator/sessions/{contextKey}/turns`). The builder folds the board pulse (lane counts plus the latest lane transitions), active runs and their lifecycle phase, cached CLI quota windows, [PUB-1](../../../concepts/publishing-workflows.md) publish-target status, backend and filesystem-watcher health, and recent decision-journal verdicts into one bounded text digest, scoped by the multichat context key ([ADR-0036](#adr-0036---session-mechanics-render-as-timeline-events-not-primary-chat-objects-2026-05-17), MC-2): `global` reads all registered projects, while `project:<id>` and `task:<project>/<task>` stay project-isolated (task scope adds exactly one focused task row). An unknown project or task **throws** (`KeyNotFoundException`, mapped to `404`) rather than falling back to a wider scope. `GET /api/orchestrator/context/{key}` is the cheap inspectable path (live facts plus cached quota); `POST .../refresh` is the only path that re-probes quota before rebuilding the same envelope. ORCH-1 grants **no mutation authority**.

**Context.** The operator vision recorded in [docs/concepts/orchestrator-in-app.md](../../../concepts/orchestrator-in-app.md) (concept v1, 2026-07-10) is that "the chat IS the orchestrator, which has the board - the whole application - in view and keeps it running, even though it lives inside the application." That requires the chat to see the same operational picture the operator uses. Two orchestrator entry points already existed (the side-sheet chat and the session-turn API); wiring context into each independently would let them drift into two different views of application state, and copying raw board data, logs, or quota samples into every prompt would be both a token cost and a cross-project information-leak risk on project/task scopes. The [Persistent Orchestrator Chat](../../../../ROADMAP.md) direction and its delivered Multichat slice (MC-2) had already established the `global|project|task` context key as the unit that selects what a turn may see; ORCH-1 reuses that key as the read-context scope boundary instead of inventing a second one.

**Non-goals.**
- **Any mutation or operational action.** Reconciliation, requeue, park/promote, post-processing restart, publish, and parallelism changes are the ORCH-2 "Hands" slice (journaled intervention tools). ORCH-1 is read-only; the digest service executes nothing.
- **Standing-orders policy and an outside anchor.** Persistent operational policy and the minimal out-of-host anchor for host-death recovery are the ORCH-3 "Anchor" slice. Host-death recovery stays outside the in-app chat.
- **A raw data dump.** The digest never copies raw logs, full decision prompts/responses, or raw quota samples into the prompt. Noisy sections have fixed row caps (`TransitionLimit` / `RunLimit` / `DecisionLimit` = 8, `QuotaWindowLimit` = 3), long text is truncated, and capped headings state the applied limit. Lane and publish summaries keep one compact row per in-scope project so global context never silently omits a project.
- **Quota probing on the hot path.** Normal `GET` reads and chat turns use the existing quota cache; only the explicit `POST .../refresh` awaits the quota probes. The expensive path is opt-in operator intent, not the default.
- **A second board poll.** The digest is an application-wide read surface built on demand, not the kanban poller. It deliberately scans with archive in scope (`ScanAllJobsWithArchive`) so a recent move to `7-archive` still shows in the board pulse and an archived task context can be reconstructed.
- **A cross-scope fallback.** An unknown project or task is a hard `404`, never a silent widen to a broader scope, so a project or task context can never leak facts from another project by mis-resolution.

**Reasoning style.** One builder, one scope contract, fail-closed. Put the read context behind a single service so the two entry points cannot diverge, and inject it as an **optional** dependency (`OrchestratorContextDigestService?`) at both consumers so an unwired or unavailable source degrades to the prior board-identical behaviour rather than breaking a turn. Make scoping a pure decision (`ScopeTasks` / `ValidateProjectScope`) that either returns the in-scope facts or throws, so "no cross-project leak" is enforced by construction, not by prompt wording. Keep the model-facing representation bounded by fixed caps and truncation rather than trusting the model to ignore a large dump, and keep every source independently degradable (a failed source reports its own freshness/degradation status instead of failing the whole digest). Reuse the already-delivered multichat context key as the scope unit instead of adding a parallel scoping concept.

**Implementation pointers.** Builder: [backend/Features/Orchestrator/OrchestratorContextDigestService.cs](../../../../backend/Features/Orchestrator/OrchestratorContextDigestService.cs) (`BuildAsync`, `ScopeTasks`, `ValidateProjectScope`, `RenderDigest`, the `TransitionLimit`/`RunLimit`/`DecisionLimit`/`QuotaWindowLimit` caps). Inspectable endpoints: [backend/Features/Orchestrator/OrchestratorContextEndpoints.cs](../../../../backend/Features/Orchestrator/OrchestratorContextEndpoints.cs) (`GET` + `POST .../refresh` per scope, `KeyNotFoundException` to `404`). Shared consumers: [backend/Features/Runner/OrchestratorChat.cs](../../../../backend/Features/Runner/OrchestratorChat.cs) (side-sheet turn) and [backend/Features/Orchestrator/OrchestratorTurnService.cs](../../../../backend/Features/Orchestrator/OrchestratorTurnService.cs) (session turn), both holding an optional `OrchestratorContextDigestService?`. Thread-safe watcher health projection: [backend/Features/Tasks/TaskWatcherService.cs](../../../../backend/Features/Tasks/TaskWatcherService.cs) (`GetHealthSnapshot` / `TaskWatcherHealthSnapshot`). Wiring: [backend/Host/Program.cs](../../../../backend/Host/Program.cs) (`AddSingleton<OrchestratorContextDigestService>`) and [backend/Host/EndpointMapping.cs](../../../../backend/Host/EndpointMapping.cs) (`MapOrchestratorContextEndpoints`). Frontend: [frontend/src/app/features/orchestrator/state/orchestrator-context-digest.service.ts](../../../../frontend/src/app/features/orchestrator/state/orchestrator-context-digest.service.ts) and the side-sheet Refresh action + real capture-time label in [frontend/src/app/features/orchestrator/components/orchestrator-side-sheet/orchestrator-side-sheet.component.ts](../../../../frontend/src/app/features/orchestrator/components/orchestrator-side-sheet/orchestrator-side-sheet.component.ts). Product/domain docs: [docs/concepts/orchestrator-chat.md](../../../concepts/orchestrator-chat.md#application-read-context-orch-1) and [docs/system/domains/runner.md](../../domains/runner.md). Tests: [backend.Tests/Orchestration/OrchestratorContextDigestServiceTests.cs](../../../../backend.Tests/Orchestration/OrchestratorContextDigestServiceTests.cs), [backend.Tests/Orchestration/OrchestratorContextEndpointsTests.cs](../../../../backend.Tests/Orchestration/OrchestratorContextEndpointsTests.cs), [frontend/src/app/features/orchestrator/components/orchestrator-side-sheet/orchestrator-side-sheet.digest.spec.ts](../../../../frontend/src/app/features/orchestrator/components/orchestrator-side-sheet/orchestrator-side-sheet.digest.spec.ts).

**Status.** Accepted. ORCH-1 "Sight" is implemented and shared across both chat paths; ORCH-2 "Hands" (journaled intervention tools) and ORCH-3 "Anchor" (standing-orders policy plus outside anchor) remain future slices gated in that order, per [docs/concepts/orchestrator-in-app.md](../../../concepts/orchestrator-in-app.md) and the [In-App Orchestrator](../../../../ROADMAP.md) roadmap theme.

---

## ADR-0063 - Task Server is the independently deployed durable control plane (2026-07-17)

**Decision.** Agent Studio, Task Server, and Agent Runner are separate runtime
products. Task Server is the only durable task and orchestration authority.
Studio is a client, optionally through a stateless BFF. Runner negotiates a
versioned API before registration or claim and owns execution only.

**Context.** The legacy Studio backend combined Angular-facing APIs, task-folder
persistence, orchestration, lease authority, host probes, repository worktrees,
and coding-agent process execution. Closing or upgrading that host could stop
work, and the in-memory run lease forgot its authority on restart. The canonical
[distributed target architecture](../../../concepts/distributed-agent-studio-target-architecture.md)
separates the human surface, durable control plane, and execution plane so
Studio can detach without stopping work and Runner never needs a second task
store.

**Non-goals.**

- No autonomous Runner-side task store or claims while Task Server is absent.
- No CLI processes, host probes, repository materialization, worktrees, or
  Angular view composition inside Task Server.
- No public network exposure before the security and identity slice is
  complete.
- No repository split requirement. Independent packages, versions, data roots,
  processes, and tests establish the boundary inside the monorepo.
- No lease-expiry-only takeover. Restarted or expired authority fails closed as
  `process-unknown` until positive containment proof is audited.

**Reasoning style.** Separate authority from execution and prove the separation
with process topology and durability tests. Public resources use stable server,
workspace, project, task, run, and Runner IDs. Legacy absolute paths are accepted
only by the migration workflow. Schema migration, backup, restore, maintenance,
drain, safe shutdown preparation, leases, fence counters, events, artifacts, and
audit move together because splitting them would recreate two sources of truth.
Compatibility changes are additive first and pinned by shared contract fixtures.

**Implementation pointers.** Shared v1 DTOs and compatibility fixtures:
[`contracts/TaskServer.Contracts/`](../../../../contracts/TaskServer.Contracts/) and
[`contracts/fixtures/`](../../../../contracts/fixtures/). Service process and
durable SQLite authority store: [`task-server/`](../../../../task-server/).
Stateless Studio proxy: [`studio-bff/`](../../../../studio-bff/). Runner protocol
negotiation and v1 adapter:
[`runner/TaskServerClient.cs`](../../../../runner/TaskServerClient.cs). Supervised
deployment and migration/backup recovery:
[`docs/operations/setup/task-server.md`](../../../operations/setup/task-server.md).
Acceptance suite: [`task-server.Tests/`](../../../../task-server.Tests/).

**Model Calls (AGT-4435).** Task Server owns a separate local SQLite WAL
database for response-level usage. The versioned Model Calls routes read this
database. The existing `studio_token_usage` table and ingest retain their
run-level grain. Admission and legacy usage reports keep their original inputs.
The historical import responds after commit and preserves dataset-scoped IDs
across replay and corrected usage. The live producer will use host-local
persistent outboxes with durable acknowledgement. See the
[Model Calls dossier](../../../model-call-ledger/index.html#recommendation).

**Status.** Accepted. The separated service boundary, versioned contracts,
durable authority store, local compatibility profile, Runner client, migration
rehearsal, backup/restore, and independent-process topology proof ship in
AGT-2192. Authenticated management recovery and the full cross-product golden
path remain owned by the follow-up delivery tasks named in the canonical target.

---

## ADR-0064 - Component ownership routing is registry metadata and precedes task creation (2026-07-12)

**Decision.** Navigation scope and implementation ownership are separate contracts. Before a routing-aware task is created, `ComponentRoutingService` resolves the observed surface and affected component against versioned mappings stored on `ProjectRecord`. A confident mapping selects the primary project, validates its short-code prefix, and adds consumer integration, package release, environment, and deployment acceptance criteria. Unknown, conflicting, low-confidence, or archived-owner results require a routing question. The initial registry mapping declares Coding Agent Chat as primary owner of Agent Studio chat rendering, footer, and message components, with Agent Studio as consumer and deployment host. Agent Studio backend/API remains AGT-owned.

**Context.** The in-app orchestrator previously knew only where the operator was navigating. Shared components can be visible in one product while their implementation, release artifact, and deployment chain belong to another repository. Treating the active project as owner created AGT tickets for CAC work and omitted package publication and Agent Studio integration.

**Non-goals.** Prompt prose is not an ownership registry. Filesystem paths and secrets do not enter model context. The resolver does not guess through a conflict. A project change does not preserve an invalid source prefix: it mints a destination key and migrates through hidden staging with rollback.

**Implementation pointers.** Registry models and audit: [backend/Shared/Models/RegistryModels.cs](../../../../backend/Shared/Models/RegistryModels.cs) and [backend/Features/Registry/ProjectRegistry.cs](../../../../backend/Features/Registry/ProjectRegistry.cs). Resolver and compact prompt block: [backend/Features/Registry/ComponentRoutingService.cs](../../../../backend/Features/Registry/ComponentRoutingService.cs). Task guard and delivery criteria: [backend/Features/Tasks/TaskCrudEndpoints.cs](../../../../backend/Features/Tasks/TaskCrudEndpoints.cs). Atomic re-key migration: [backend/Features/Tasks/TaskStateMachine.cs](../../../../backend/Features/Tasks/TaskStateMachine.cs). Project Hub editor and routing preview: [frontend/src/app/features/project-detail/components/ownership-mapping-panel/ownership-mapping-panel.component.ts](../../../../frontend/src/app/features/project-detail/components/ownership-mapping-panel/ownership-mapping-panel.component.ts) and [frontend/src/app/features/board/components/create-task-dialog/create-task-dialog.component.html](../../../../frontend/src/app/features/board/components/create-task-dialog/create-task-dialog.component.html).

**Status.** Accepted.

---

## ADR-0065 - Project chat follows project execution placement and exposes checkout identity (2026-07-23)

**Decision.** Side-sheet project and task chat turns use the project's existing
execution placement. When `remoteExecutionEnabled` and `executionRunner` assign
a remote Runner, that Runner claims the chat work and starts Codex in a
dedicated project-chat worktree from the same per-project git cache used by
card runs. Projects without remote assignment remain local. Every chat read and
send projects execution kind, actual hostname or `local`, repository path,
branch, and HEAD revision in the compact chat header.

**Context.** Running project chat on the Studio host gave the model a different
checkout and potentially a different revision than the cards it was discussing.
Execution location is decision-relevant context, not an implementation detail.
The distributed target also assigns repository materialization and CLI
processes to Agent Runner, while Studio remains a client and Task Server owns
durable authority.

**Non-goals.** Studio does not open SSH sessions into Runner hosts. Chat does
not use the task store as a code transport. The compatibility broker is not a
second durable authority and does not replace ADR-0063's Task Server permit
target. Remote chat is read-only and does not share a mutable coding worktree.

**Reasoning style.** Derive placement from the existing project assignment,
execute where the repository is materialized, and report observed checkout
identity rather than reconstructing or guessing it in Studio.

**Implementation pointers.** Route selection and API projection:
[`backend/Features/Runner/OrchestratorChat.cs`](../../../../backend/Features/Runner/OrchestratorChat.cs)
and
[`backend/Features/Runner/RunnerEndpoints.cs`](../../../../backend/Features/Runner/RunnerEndpoints.cs).
Claim fencing:
[`backend/Features/Runner/RemoteChatWorkBroker.cs`](../../../../backend/Features/Runner/RemoteChatWorkBroker.cs)
and
[`backend/Features/Tasks/LeaseEndpoints.cs`](../../../../backend/Features/Tasks/LeaseEndpoints.cs).
Host checkout and Codex process:
[`runner/RemoteProjectChatRunner.cs`](../../../../runner/RemoteProjectChatRunner.cs).
Visible context:
[`frontend/src/app/features/orchestrator/components/orchestrator-side-sheet/orchestrator-side-sheet.component.html`](../../../../frontend/src/app/features/orchestrator/components/orchestrator-side-sheet/orchestrator-side-sheet.component.html).

**Status.** Accepted. The in-process chat-work broker is the compatibility seam
to move into the independently hosted Task Server without changing the Runner
pull direction or the visible execution-context contract.

---

## ADR-0066 - Flow definitions stay server data; the Orchestrator Engine owns API-only execution (2026-07-25)

**Decision.** The Task Server owns versioned orchestration flow definitions,
definition-snapshotted runs, stage results, leases, and fences. The separate
`orchestrator-engine` binary executes ReviewDecision, Council, PostProcessing,
GateDispatch, and CompletionJudge stages only through the public Task Server
API. During migration, `Orchestration:ExecutionMode` selects exactly one loop
owner: `Monolith` or `Engine`. A canonical Remote Review remains in Auto Review
until workspace cleanup, then atomically queues the code-owned default flow
with its RunAttempt, ReviewSubject, ReviewAttempt, Result-SHA, policy, and report
digests. The Task Server alone applies bounded reissue, escalation, or Human
Review lane effects under a task-version fence.

**Context.** ADR-0063 separated durable authority from execution, and the
signed-off distributable architecture requires control-plane flow execution to
restart independently without losing in-flight work. Keeping definitions in an
Engine env file would make operational policy deployment state. Moving run
state into the Engine would recreate the restart orphaning and split-brain
failures that the Task Server boundary exists to remove.

**Non-goals.**

- No TaskScanner, task-folder, SQLite, repository, or direct Task Server store
  access from `orchestrator-engine`.
- No project flow definitions, model choices, or gate policy in `engine.env`.
  That file is bootstrap configuration only.
- No active-active legacy and external orchestration loops during the
  transition.
- No lease-free settlement. A stage result requires the current Engine
  instance, lease id, and monotonic fence, and is idempotent.
- No automatic integration from a post-processing verdict. Human Review remains
  the acceptance boundary; later Remote integration uses a separate durable
  command and Git-capable host executor.

**Reasoning style.** Definitions are durable control-plane data; execution is a
replaceable consumer. Snapshot the ordered definition onto each created run so
later edits affect future work only. Recover a stopped consumer by lease expiry
and a higher fence, then reject stale settlement from the previous process.
Bound concurrency per stage because reviews, councils, post-processing, gates,
and completion decisions have different capacity costs.

**Implementation pointers.** Shared contracts:
[`contracts/TaskServer.Contracts/OrchestrationContracts.cs`](../../../../contracts/TaskServer.Contracts/OrchestrationContracts.cs).
Server persistence and endpoints:
[`task-server/TaskServerOrchestrationStore.cs`](../../../../task-server/TaskServerOrchestrationStore.cs)
and
[`task-server/TaskServerEndpoints.cs`](../../../../task-server/TaskServerEndpoints.cs).
API-only process and bootstrap contract:
[`orchestrator-engine/`](../../../../orchestrator-engine/).
Legacy ownership switch:
[`backend/Features/Runner/OrchestrationExecutionMode.cs`](../../../../backend/Features/Runner/OrchestrationExecutionMode.cs)
and
[`backend/Host/Program.cs`](../../../../backend/Host/Program.cs).
Restart, boundary, stage, env, version, and handshake tests:
[`orchestrator-engine.Tests/`](../../../../orchestrator-engine.Tests/) and
[`task-server.Tests/ProtocolTests.cs`](../../../../task-server.Tests/ProtocolTests.cs).

**Status.** Accepted. The API-only binary, durable run authority, restart
reclaim, protocol handshake, version surface, env contract, and migration
switch ship together.

---

## ADR-0067 - Local and Remote deliveries integrate before Human Review (2026-08-09)

**Decision.** A settled coding delivery integrates into the configured integration branch before Human Review regardless of whether execution was local or Remote. Local worktree finalization and green fenced Remote delivery use their existing integration entry points, while Remote delivery delegates to the shared `MergeIntoDevelopRunner` only after its immutable Result Envelope, Remote Review outcome, and passed or explicitly not-applicable build/test gate are settled. Same-project Fence refs wait serially in delivery order, and containment plus visible conflict-skipped semantics remain mandatory.

**Amendment (2026-08-10, superseded 2026-08-11).** The first recovery cut rebased every delivery that was behind the synchronized integration tip. It permitted only conflict-free replay with an unambiguous old-to-new SHA map, recorded `MergedAfterRebase`, and rolled back when replacement attribution could not be persisted. This was safe but rewrote SHAs before proving that a merge could preserve them.

**Amendment (2026-08-11, merge before rebase).** Delivery integration now attempts, in order: a normal `--no-ff` merge; after a real conflict, one mechanical three-way `ort` merge with recorded `rerere` resolution; and only then a disposable-worktree rebase. The two merge paths keep every original delivery commit object and add only the integration merge commit. A rebase may proceed only when delivery commit cardinality is unchanged and each original SHA maps to exactly one replacement. Attribution is a product value, not bookkeeping: Grades, Evidence, Records, and review subjects refer to delivery SHAs, as reinforced by AGT-2562 and AGT-2624. If merge paths fail and the rebase conflicts or changes cardinality, the platform records `AgentRoundRequired` and automatically starts one Steer round on the fenced delivery instead of leaving a refusal in Human Review. The timeline states that a new agent round started automatically. The loop is bounded to one automatic round per operator-owned review epoch; repetition reaches Human Review with its failed step and conflict evidence.

**Amendment (2026-09-18, delivery-scoped recovery budget).** The bounded integration-recovery loop permits at most two automatic Steer rounds for one fenced delivery chain. The immutable result ref and delivered SHA form the durable chain identifier recorded on every automatic recovery event. Another review of the same delivery shares that budget across review epochs, while a newly published delivery starts a fresh budget. Identifier-less historical events count conservatively. Exhaustion names the usage and short delivery SHA instead of exposing a generic review-verdict reason.

**Amendment (2026-08-11).** Immediate integration into a repository with both `develop` and `main` has one fixed lineage: merge and gate the delivery on `develop`, then run the release gate on that exact develop merge commit and fast-forward `main`. A raw delivery fence is never a release source in this topology. The path fails before merging when existing history does not make `main` an ancestor of `develop`; it does not create a convergence merge or rewrite history. Deferred publication applies the same order to origin and stops before `main` when the `develop` push fails. A successful prerequisite push is not a terminal receipt, so restart recovery repeats the full ordered publication after a crash window. Main-only repositories retain their existing single-target behavior.

**Amendment (2026-08-11, integration before acceptance).** The canonical Remote order is delivery, settled Review/build gate, integration, Human Review, then acceptance. This applies to every Remote coding project and executor; no project-name flag limits it to AGT, and `RemoteExecutionEnabled` controls dispatch rather than post-delivery integration. A failed delivery gate or immediate integration attempt is persisted visibly before Human Review and is not retried by acceptance. Acceptance validates current-attempt lineage and Git ancestry, then moves an already integrated card without changing Git or the merge-step receipt. An unintegrated card remains in Human Review with `IntegrationFailed`; explicit operator override is the only coding exception. `AcceptedIntegrationWorker` and `AcceptedIntegrationBackstopHostedService` remain only to recover a durable `integrating` transaction written by an older backend process. Local coding retains its existing order of local integration before Auto Review, while report-only, concept, Epic, and other no-code/no-branch modes do not integrate. Remote Review infrastructure retries remain in Auto Review. A configured `pull-request` strategy and any gate, conflict, lineage, or publication failure are explicit non-normal states with visible evidence, never acceptance-time integration. The dual-line `develop` then exact-SHA release-to-`main` rule above remains mandatory.

---

## ADR-0068 - The remote control plane runs as Docker Compose services, not systemd packages (2026-09-06)

**Decision.** `task-server-01` runs Task Server, Orchestrator Engine, a scheduled backup sidecar, and a private TLS edge as Docker Compose services (`deploy/compose/control-plane/`), installed and updated by `deploy/release/agent-orchestrator/{install,update,rollback}-docker.sh` or `agent-orchestrator-setup --mode control-plane --target docker`. This replaces slice B5 ("Private Hetzner foundation") of [remote-task-server-local-studio.md](../../../operations/remote-task-server-local-studio.md) as originally scoped around systemd packages; every other decision in that plan (dedicated VM, WireGuard-only private edge, bearer principal model, off-host backups, no public API listener) stands unchanged.

**Context.** The plan's original Runtime decision installed the versioned `agent-orchestrator` release under systemd, mirroring the packaged single-machine and agent-host targets. Published container images (D1) and the principal model (D3) were already inputs to Phase B, and the repository already ships `docker-compose.yml`'s `distributed` profile as a target-architecture preview plus a full Docker onboarding path (`scripts/compose-smoke-test.sh`) for the default Studio stack. Building a second, systemd-only packaging path for the one production deployment target would diverge the artifact family the local stack, CI, and every other environment already exercise.

**Non-goals.**

- No change to the network design, authentication model, backup cadence, or migration runbook in remote-task-server-local-studio.md; only the process supervisor and packaging format change.
- No systemd units for the control plane's own processes. Docker's own service (`dockerd`) still runs under systemd; that is host plumbing, not product packaging.
- No serving Angular or any Studio surface from the Docker control plane. The edge proxies `/api/*`, `/hubs/*`, `/healthz`, and `/readyz` only and returns 404 for everything else.
- No shared secret transport between the Engine and the other principals: the Engine's `CLIENT_CREDENTIAL` is read from its own mounted secret file at container start, never baked into the image or another service's environment.
- No wildcard bind. The edge publishes `${WG_ADDRESS}:443:443` only; a bare `443:443` (implicit `0.0.0.0`) fails the network contract.

**Reasoning style.** Prefer the packaging format the rest of the product already ships and tests over a parallel one scoped to a single host. Keep the systemd target as a documented sibling, not a replacement, since some operators may still prefer it; do not delete `install.sh`/`update.sh`/`rollback.sh`. Drain-before-switch, health-gated update, and automatic rollback-on-failure are runtime-agnostic contracts; reimplement them against the Docker Compose lifecycle exactly, not a weaker approximation, so the update/rollback guarantee in the release gates holds regardless of target.

**Implementation pointers.** Compose stack:
[`deploy/compose/control-plane/compose.yaml`](../../../../deploy/compose/control-plane/compose.yaml)
and sibling `Caddyfile`, `backup-loop.sh`, `network/`, `wireguard/`. Host
bootstrap:
[`deploy/release/agent-orchestrator/install-docker.sh`](../../../../deploy/release/agent-orchestrator/install-docker.sh),
`update-docker.sh`, `rollback-docker.sh`, `lib-docker.sh`. Guided installer:
[`setup/DockerInstaller.cs`](../../../../setup/DockerInstaller.cs) and the
`--target` option in
[`setup/SetupOptions.cs`](../../../../setup/SetupOptions.cs). Runbook:
[`docs/operations/setup/control-plane-docker.md`](../../../operations/setup/control-plane-docker.md).
CI topology proof:
[`.github/workflows/control-plane-topology.yml`](../../../../.github/workflows/control-plane-topology.yml).

**Status.** Accepted. The compose stack, host bootstrap scripts, guided-installer `--target` flag, network contract, and CI topology test ship together; WireGuard peer generation, the Hetzner VM, and DNS remain operator actions requested per host.

## ADR-0069 - Quota admission is one run-scoped boundary for every CLI execution path (2026-09-08)

**Decision.** Every local or remote coding-agent CLI execution resolves one
quota admission plan immediately before launch or claim. The plan may use the
configured route, wait or throttle, or switch to a cross-family route that
preserves the required capability tier. Stored task, pipeline-step, and review
configuration remains unchanged; only the run or claimed command receives the
effective route.

**Context.** A Codex weekly cap stopped local coding, Remote coding claims,
review aspects, pipeline post-steps, orchestrator work, and project chat while
Claude still had headroom. The existing fallback was confined to the local
`ProjectRunner` path. Remote claims shipped the capped card route unchanged,
open ReviewAttempt plans froze their provider route, and operators had to
rewrite review attempts and pipeline settings manually. Provider quota is a
run-time admission fact, so applying it only in one scheduler path made the
same configured route behave differently depending on where it executed.

**Non-goals.** This decision does not discover models, choose latest-in-family
defaults, or own the final equivalence catalogue. It does not rewrite explicit
task or step pins, lower a correctness floor, interrupt a running fallback
process, supersede an open review attempt, or recursively route from one
fallback into another. An operator may still configure an explicit fallback;
that deliberate override wins over the derived catalogue pair.

**Reasoning style.** Separate durable intent from an execution-time constraint.
Configuration records what the operator or policy requested. One pure planner,
fed by cached quota windows, caps, reset time, burn projection, wait policy,
occupied capacity, and the requested thinking level as the cost signal, decides
whether a new execution may start. Boundary adapters translate that single
decision into a local launch, an effective Remote `RunSpecDto`, a claim-time
review command, or a one-shot dispatch. Notable decisions share one
observability contract so the task and load-distribution views explain the same
outcome.

**Implementation pointers.** Canonical policy and derived route:
[QuotaAdmissionService](../../../../backend/Features/Cli/Quota/QuotaAdmissionService.cs),
[QuotaAdmissionPlanner](../../../../backend/Features/Cli/Quota/QuotaAdmissionPlanner.cs),
[CliQuotaFallbackService](../../../../backend/Features/Cli/Quota/CliQuotaFallbackService.cs),
and [ModelEquivalenceCatalog](../../../../backend/Features/Cli/Quota/ModelEquivalenceCatalog.cs).
Local and Remote coding boundaries:
[ProjectRunner](../../../../backend/Features/Runner/ProjectRunner.cs) and
[LeaseEndpoints](../../../../backend/Features/Tasks/LeaseEndpoints.cs).
Review claim and shared one-shot boundaries:
[V1ReviewPlaneEndpoints](../../../../backend/Features/Runner/V1ReviewPlaneEndpoints.cs)
and [CliOneShotRegistry](../../../../backend/Features/Cli/Routing/OneShot/ICliOneShot.cs).
Project chat host dispatch:
[OrchestratorChat](../../../../backend/Features/Runner/OrchestratorChat.cs) and
[RemoteProjectChatRunner](../../../../runner/RemoteProjectChatRunner.cs).
Shared evidence writer:
[QuotaAdmissionRecorder](../../../../backend/Features/Cli/Quota/QuotaAdmissionRecorder.cs).
The complete entry-point and regression map is in the
[CLI domain](../../domains/cli.md#quota-admission-coverage); capability floors
remain in the [Model Routing Policy](../../domains/model-routing-policy.md#hard-floors).

**Status.** Accepted.

---

## ADR-0070 - Result versions live in readable task-folder snapshots with Git backfill (2026-09-11)

**Decision.** `status.md` remains the current Result compatibility file. A
producer that legitimately replaces it first copies the previous document to
`results/history/<sequence>-<timestamp>/status.md`, copies the matching
`results/deliverables.md` when present, and writes `result.json` beside the
snapshot. The metadata records the sequence, production timestamp, producer
kind and attempt, and lane at production time. `.metadata/current-result.json`
records those facts for the current file so its eventual snapshot retains the
original producer. Producing kinds are run attempt, review attempt, external
completion, and scaffold. Each replacement appends one `result_replaced`
timeline event naming the new producer and preserved sequence.

For cards created before this contract, the Result-history read model also
reads `status.md` changes from the workspace Git repository. It excludes the
live content and task-folder snapshots already represented by the same bytes,
then derives timestamp and producer from commit and generation metadata and
the lane from `task.json` at that commit. This is read-time backfill only. No
task folders are migrated and no Git history is rewritten.

**Amendment (2026-10-12, AGT-3086).** The Git backfill no longer runs at read
time. On the 16,895-commit workspace repository the path-limited
`git log --all` walk took 7-21 s, so every card open hit the 10 s per-call cap
and the timeout was answered as an empty history. Result-history requests now
start no Git process. The first list request for a card schedules one
background backfill (single-flight per card, one walk per repository at a time,
its own 120 s per-call and 300 s total budget). Its outcome is persisted per
card in `results/history/legacy-git.json`, which the workspace repository
ignores: `complete` with the versions, or `failed` with a reason, retried at
most every 6 hours. The list response keeps its array body and adds
`X-Result-History-Legacy: pending|complete|failed`, so a failure is never shown
as "no previous results". Task folders are still not migrated, and Git history
is still not rewritten.

**Context.** AGT-2707 had a generated successful Result from 2026-09-07. An
operator moved it from Escalated to Auto Review on 2026-09-11. The requeue
rotator treated the source lane as proof that every `status.md` there was an
escalation stub, moved the generated file away, and the Auto Review invariant
then wrote a scaffold. The operator saw the scaffold as current and could
recover the generated Result only from workspace commit `71c5299b0f`.

**Non-goals.** Result history does not change how the runner generates
`status.md`, make the board card version-aware, store binary result trees per
attempt, or use Git commits as the only durable index for new results. Bounded
sections appended to the current Result, such as acceptance integration
status, are not a new producing event.

**Reasoning style.** Keep the current-file contract stable and make destructive
replacement pass through one bounded write boundary. Store snapshots as plain
Markdown plus JSON so a task folder remains understandable when copied or read
without Studio. Use Git as a compatibility reader for the evidence that already
exists, not as the write model for future versions.

**Implementation pointers.** Snapshot and scaffold policy:
[`backend/Features/Tasks/Results/`](../../../../backend/Features/Tasks/Results/).
API:
[`backend/Features/Tasks/TaskFilesEndpoints.cs`](../../../../backend/Features/Tasks/TaskFilesEndpoints.cs).
Result-tab control:
[`frontend/src/app/features/task-detail/components/protocol-pane/previous-results-control/`](../../../../frontend/src/app/features/task-detail/components/protocol-pane/previous-results-control/).

**Status.** Accepted.

---

## ADR-0071 - Pipeline failures raise deduplicated orchestrator intervention tasks (2026-09-11)

**Decision.** An opt-in `post-failure-intervention` pipeline step observes failed run, review, gate, integration, merge, and crash-completion boundaries. A pure rule table classifies known failure codes and command signatures as delivery defects or infrastructure, toolchain, and configuration failures. Only an unknown signature reaches the project's economy-model route. The step fingerprints the normalized failure class and evidence signature. One open fingerprint owns one ordinary follow-up task, even when the same failure affects several cards.

Task relations use two explicit, non-scheduling reference fields. The intervention task carries `followUpOf` for every origin. Each origin carries `raisedFollowUps` and `blockedBy` for the intervention. This preserves the existing `dependsOn` scheduler semantics: an intervention is a visible wait and provenance edge, not an accidental content-release dependency. The intervention task is created through `TaskMutationService` in the origin project by default, with `creationSource: orchestrator` and `createdBy: Orchestrator`. Its creation timeline actor is `orchestrator`.

**Context.** From 2026-09-09 18:06 through 2026-09-11 08:20, every review aspect failed in under five seconds because `codex read-only (gpt-5.4-mini)` returned HTTP 400 that the model was unsupported for a ChatGPT account. The platform classified the reports as `ReviewInfra/ToolUnavailable`, spent three retries per card, and parked multiple origins. The actionable error remained only in command output for 38 hours. Identical evidence never became owned work.

**Consequences.** When enabled, an actionable review infrastructure failure raises or attaches to an intervention before retry admission. The origin parks with `waiting on AGT-nnnn: ...`, so it does not spend the remaining retry budget against the same fingerprint. The project intervention ledger is the dedupe and reporting authority. Task state and relations remain in the normal task store. The orchestrator feed and origin timeline record `intervention raised`, and `GET /api/projects/{project}/interventions` lists open or historical items with class, origins, creation latency, and resolution latency. Completed-lane audit reports render interventions separately from escalations.

**Non-goals.** Detection does not switch models, rewrite configuration, retry commands, or otherwise remediate the underlying failure. The follow-up task owns remediation. No scheduler, external script, or second task store is introduced.

**Status.** Accepted.

---

## ADR-0072 - In-flight execution survives Studio and Runner restarts (2026-09-12)

**Decision.** A backend restart is an execution-link interruption, not a run
failure. Local coding CLIs are owned by a durable worker process outside the
Studio backend job object. The backend writes an immutable launch spec before
spawn, then the worker persists its PID, process start time, working directory,
session, append-only output, and terminal result. The active-jobs ledger stores
that identity and the last output offset acknowledged by Studio. A replacement
backend adopts only a worker whose PID generation and working directory match,
tails from the acknowledged offset, and invokes the post-run boundary once.
This path defaults on through `LocalCliDurability:Enabled` and retains the old
orphan reaper for legacy entries and rollback.

Remote continuity uses the existing Task Server attempt authority and Runner
durability model. On Task Server startup, live authorities become
`process-unknown`. The same Runner may register idempotently and adopt the exact
attempt, lease, fence, and authority epoch while the server-issued lease TTL is
still valid. That TTL is the restart grace window. Heartbeats retry with bounded
backoff and the Runner outbox replays durable handoffs and completions after the
link returns. A lease beyond the window expires once and worker containment
continues to apply. A Runner unit restart adopts its durable coding or review
worker by the same process identity rules.

Review aspect verdicts and reporting-only pipeline post-step terminals in the
current incomplete attempt are checkpoints. A replacement host rehydrates that
evidence and schedules only pending work. Evidence from another attempt or a
completed attempt is never a resume point.

**Authority and fencing.** Worker specs, output, results, outbox envelopes, and
checkpoints are execution journals. They do not form a second task state store
and cannot grant authority. Task lane generation, attempt authority, lease,
authority epoch, and fence remain the source of truth. Local adoption requires
the card to remain in its current Progress generation. Remote completion still
passes the normal fence check, so a result superseded while either endpoint was
unavailable is rejected.

**Operator contract.** A verified adoption produces
`continuing-after-restart` on the card and `run_continued_after_restart` on the
timeline. An identity that cannot be bridged produces the distinct
`run-lost-across-restart` failure class and never silently spends reissue
budget. LinkSupervisor owns visibility for Remote connectivity gaps. The
[restart-continuity release drill](../../../operations/testing/restart-continuity-drill.md)
is the post-integration Windows gate and covers a real UpdateService restart
with local and Remote runs in flight.

**Consequences.** Windows and Linux use the same file contract and process
generation validation. Studio no longer places the durable worker in its own
kill-on-close job object. Disk use grows with unacknowledged output and is
cleaned after terminal delivery. Host or machine failure remains a real lost
run, is reported explicitly, and can be handled by the existing retry policy.
The grace window is bounded by the issued lease rather than an unbounded clock
extension, preserving split-brain protection.

**Implementation pointers.** Local worker and recovery:
[`DurableLocalCliProcess`](../../../../backend/Features/Cli/Execution/DurableLocalCliProcess.cs),
[`BackendCarExecution`](../../../../backend/Features/Cli/Execution/BackendCarExecution.cs),
and [`ProjectRunner`](../../../../backend/Features/Runner/ProjectRunner.cs).
Remote adoption and replay:
[`LeaseHeartbeat`](../../../../runner/LeaseHeartbeat.cs),
[`DurableAgentProcess`](../../../../runner/DurableAgentProcess.cs), and the
Task Server authority store. Review and pipeline checkpoints:
[`RemoteReviewWorkspace`](../../../../runner/RemoteReviewWorkspace.cs),
[`AspectRunnerService`](../../../../backend/Features/Runner/AspectRunnerService.cs),
and [`PipelineExecutionLog`](../../../../backend/Features/Pipeline/PipelineExecutionLog.cs).

**Status.** Accepted.

---

## ADR-0073 - Repository preparation precedes executor isolation (2026-09-12)

**Decision.** Agent Studio reads `.agent-studio/project.yml` and `.agent-studio/prepare` from every run's exact subject commit. The definition composes product-owned Node, npm, .NET SDK, NuGet, and Playwright building blocks. Both a coding run and its build-test gate execute the same preparation boundary and persist the same manifest shape. Executor caches are content-addressed from dependency and tool manifests, staged per run, published only after success, and immutable after publication.

The standalone Linux Runner owns one clean checkout per project and executor. It updates the integration branch by fetch and fast-forward only, then creates a leased worktree at the subject commit. The stable checkout is a baseline and cache-warming location, never a coding workspace. Project onboarding and preparation failures create ordinary reviewed proposal cards for repository definition changes. A central override is exceptional, requires a justification, and does not replace subject-commit truth at execution time.

**Context.** Host-specific dependency repair and gate-owned `node_modules` movement made version drift look like code failure and made onboarding depend on machine state. Requiring a container image for every project would hide part of that drift but would also make the first project run harder. The September 12 operator decisions instead put preparation in the product base layer, keep images as optional acceleration, and let the orchestrator co-author project composition with the user.

**Consequences.** A successful run leaves version, duration, cache, and subject evidence. Failed runs cannot poison shared cache entries. An unchanged second run can prove cache reuse. Existing Build Profile discovery remains only for repositories that have not adopted the contract. M2 owns sandbox, container, micro-VM, mandatory Windows Docker execution, and the restricted `windows-host` profile. M3 owns diagnosis and healing actions. Migration starts on the Linux Runner and fixes forward without a prolonged parallel execution model. CI/CD remains a product-owned pipeline direction, including integration runs, deploy stages, and project statistics.

**Revision (2026-09-19).** Empty cache blocks are not reusable entries and are never published. Pre-fix empty entries are compatibility misses. Incomplete entries are atomically quarantined under a per-entry lock and become misses instead of preparation failures; a cache-class failure reported by the prepare command remains an environment outcome and receives one immediate clean integration-gate retry. Repeated unused bindings surface as project-definition warnings.

**Implementation pointers.** Shared contract and executor: [`ProjectPreparation.cs`](../../../../contracts/TaskServer.Contracts/ProjectPreparation.cs). Gate: [`BuildTestGateRunner.cs`](../../../../backend/Features/Pipeline/BuildTestGateRunner.cs). Runner checkout and lease: [`GitWorkspace.cs`](../../../../runner/GitWorkspace.cs). Operator setup: [`preparation-isolation-orchestrator.md`](../../../operations/setup/preparation-isolation-orchestrator.md).

**Status.** Accepted.

---

## ADR-0074 - The hosted Wiki publishes an accepted revision by fetch and materialize, never by checking out the deployment tree (2026-09-15)

**Decision.** The hosted Wiki serves an immutable, SHA-addressed snapshot of `docs/` that the backend materializes from an accepted integration branch or release revision. One supervised sync fetches the configured remote, resolves the candidate commit, extracts that commit's `docs/` tree into a staging folder, publishes it with a single directory move, and only then swaps one immutable published-revision reference. The deployment repository's working tree is never checked out, reset, or written to. Every Wiki surface resolves against the published commit until the next promotion, and every non-promoting outcome leaves the previous revision online with a typed failure.

**Context.** Hosting the Wiki API is not the same thing as publishing documentation. The control-plane checkout still had to advance to the accepted documentation revision without an operator copying files over SSH, and readers had to keep seeing a coherent tree while it advanced. The obvious mechanism, running `git checkout` or `git reset --hard` in the deployment checkout on a timer, was rejected on three counts: it mutates a working tree that a hosted read session must never be able to commit into, it is not atomic (a reader mid-request observes a partially rewritten `docs/` tree), and it has no rollback beyond a second mutation of the same tree. A parallel question was which revision is publishable at all: an arbitrary active task branch would make the hosted Wiki a preview of work in progress rather than the accepted documentation state.

**Non-goals.**
- Checking out, resetting, or otherwise mutating the deployment working tree to publish. Publication performs exactly one network operation, `git fetch --prune`, and needs only a read-only deployment credential.
- Publishing an arbitrary active task branch. Only `main`, `master`, `develop`, `release/*`, a release tag, or a pinned 40-character commit SHA are publishable, and the accepted set is deliberately configured rather than inferred.
- Making a hosted read session writable. A published Wiki is branch-backed and therefore read-only; editing stays governed by the documented branch flow.
- Rendering a second, statically generated Wiki site. There is one read model, and publication only changes which commit it reads.
- Anonymous publication. The hosted origin stays authenticated like every other route.
- Treating rollback as "promote the older SHA again". Rollback restores a retained snapshot and pins the project, so the next scheduled tick cannot undo the operator's decision.

**Reasoning style.** Separate what is observed from what is decided from what is changed. The service validates the boundary (project, repository, ref), collects plain facts (fetch result, candidate SHA, published SHA, whether the published snapshot is still readable), hands them to a pure policy that returns one of `Disabled`, `NoOp`, `Promote`, or `Fail` with a typed failure, and only then performs bounded side effects. Atomicity is then a property of the data structure rather than of a filesystem operation: because a published revision is an immutable record and promotion is a single reference assignment made after materialization has fully succeeded, a concurrent reader observes either the whole previous tree or the whole new one by construction, and no failure path can reach the swap. Apply the same lens to any future deployment surface: if a promotion cannot be reduced to one assignment over already-complete state, it is not yet atomic.

**Implementation pointers.** Pure decision layer and accepted-ref rules: [`WikiPublicationPolicy.cs`](../../../../backend/Features/Docs/Publication/WikiPublicationPolicy.cs). Coordination, promotion, rollback, retention, and diagnostics: [`WikiPublicationService.cs`](../../../../backend/Features/Docs/Publication/WikiPublicationService.cs). Records, typed failures, and clamped options: [`WikiPublishedRevision.cs`](../../../../backend/Features/Docs/Publication/WikiPublishedRevision.cs). Scheduled trigger: [`WikiPublicationSyncService.cs`](../../../../backend/Features/Docs/Publication/WikiPublicationSyncService.cs). Operator endpoints: [`WikiPublicationEndpoints.cs`](../../../../backend/Features/Docs/Publication/WikiPublicationEndpoints.cs). Staged materialization and SHA-pinned snapshots: `MaterializeWikiSnapshot` and `GetWikiSnapshotForShaCached` in [`GitService.cs`](../../../../backend/Features/Git/GitService.cs). Read-side pinning: [`ProjectWikiSourceResolver.cs`](../../../../backend/Features/Docs/ProjectWikiSourceResolver.cs). Operational contract: [`hosted-wiki-publication.md`](../../../operations/setup/hosted-wiki-publication.md). Read model: [`wiki-tree.md`](../../contracts/wiki-tree.md).

**Status.** Accepted.

---

## ADR-0075 - One-box Compose uses distributed authority and persistent product-managed credentials (2026-09-26)

**Decision.** The root Compose file is the one-box Studio deployment: Task Server owns the store and principal authority, Orchestrator Engine runs the flow, Studio BFF serves browser `/api/v1` requests, the compatibility Studio API serves remaining dev-seat routes, and one Agent Host registers as a Runner. A one-shot bootstrap creates separate Studio, Engine, and Runner credentials in a persistent named volume. A product credential-manager command rotates each principal through the Task Server management API, replaces its protected file, and recreates the consumer. Option C accepts the current `/api/v1` route coverage limit until the operations topology work assigns the remaining routes.

**Context.** The local Connector rejects LAN and Docker origins by a decided security boundary. Extending the BFF to all Connector routes would preempt the pending Operations Server topology. The operator selected option C for AGT-2736 and required first-run and rotation workflows without manual secret copying. Source-built Compose is the verified checkout path; published images receive their own release smoke and upgrade checks.

**Non-goals.** This deployment does not relax the Connector's origin checks, make the Task Server publicly reachable, or claim Connector-equivalent route coverage. Docker Compose does not own Task Server principal state. Deleting the secrets volume is not a rotation method because it can strand principals in the retained store.

**Reasoning style.** Keep durable authority in the Task Server, and let the deployment own only the file distribution needed by its processes. Credential creation is idempotent, and rotation uses the same principal API as other management clients. Browser routing must exercise the BFF that carries the distributed Studio principal.

**Implementation pointers.** [docker-compose.yml](../../../../docker-compose.yml), [Caddyfile](../../../../deploy/compose/Caddyfile), [bootstrap](../../../../scripts/compose-secret-bootstrap.sh), [rotation command](../../../../scripts/compose-rotate.sh), [rotation worker](../../../../scripts/compose-rotate-credentials.sh), [smoke](../../../../scripts/compose-smoke-test.sh), and [Docker operations](../../../operations/setup/docker.md).

**Status.** Accepted.

---

## ADR-0076 - Operations Server brokers host execution beside Task Server authority (2026-09-25)

**Status.** Accepted architecture from AGT-W49 D1, D2 and D4. Implementation is
staged in AGT-2907. Deployment promotion remains gated on route and security
parity. The 2026-09-26 operator instruction resolves delivery ownership below.

**Decision.** Add Operations Server as a fourth independently deployable runtime
role beside Studio, Task Server, and the execution plane. Outbound Operations
Agents execute declared capabilities. Operations Server accepts audience-bound
service principals, never browser cookies, sessions, or credentialed CORS.
Each frontend backend has its own principal. The Connector retains its exact
loopback Host, Origin, CSRF, allowlist and credential-injection boundary. A LAN
browser uses a separate HTTPS edge, with independent Task and Operations
credentials held on that edge.

Task Server retains tasks, runs, reviews, workspace identity, orchestration
sessions, context, budgets, accepted responses, decisions, leases, fences and
lane transitions. Operations Server stores bounded commands, attempts and
operational evidence only. A Task Server permit binds executable task-linked
work to a current subject and fence. Operations credentials cannot issue such a
permit or mutate task state. No operation result causes a task transition by
itself. Standalone host maintenance requires an explicit separate scope.

One-box Docker is the selected standard after full parity: only the HTTPS edge
is published, host-native operations use an enrolled agent, and no Docker socket
is mounted. Workstation and distributed WireGuard deployments use the same
contracts with different placement and listeners. Public demo has no executable
Operations credential. No service failure permits fallback to another task
authority, and no partially sent mutation is retried against another upstream.

**Consequences.** This amends ADR-0063's three-component target. The original
Task Server route migration remains valid. Native handlers move to agents;
Studio and BFF remain browser edges. Agent loss expires authority and retains
uncertain evidence. Mutating work cannot be reassigned without fence advancement
and positive no-overlap proof. Closing Studio does not own any service lifetime.

**D3 staged delivery.** The operator resolved the card ownership on 2026-09-26:
AGT-2736 delivers bounded Option C without scope extension. AGT-2907 owns D3's
Operations Server expansion above that compatible transitional baseline. Its
first accepted stage is the Task Server contract and outbound Operations Agent
channel. Full catalogue, Connector/BFF adapter migration with review permits,
and deployment parity are typed follow-up stages. D1, D2 and D4 remain selected;
one-box production parity cannot be claimed from the foundation stage.

**Contract and delivery evidence.** See
[Operations backchannel contract](../../contracts/operations-backchannel.md) and
[the source dossier](../../../operations/operations-server-backchannel/index.html).

---

## ADR-0077 - Studio uses CodingAgentRunner as its only card-run CLI execution layer (2026-09-24)

**Decision.** Every coding-agent card run in Agent Studio and the standalone
Agent Runner is expressed as a typed `CliRunRequest` and executed by a
CodingAgentRunner `ICliDriver`. CAR owns provider descriptors, argv, prompt
transport, process launch and stop, protocol decoding, and typed events. Studio
host adapters own task authorization, durability, fencing, output projection,
usage accounting, and terminal classification. The detached Runner worker
preserves restart durability above CAR: a daemon reattaches to the worker
process and its journal, while the worker drives the CLI through CAR.

Backend and Runner consume the same exact NuGet version,
`CodingAgentRunner [0.7.0]`. To update it, change both project references in one
change, restore both lock graphs, run the mirrored CLI-centralization guards,
build both deployables, and run the local and detached-worker CAR acceptance
tests. The architecture guard rejects missing, floating, or unequal pins.

**Context.** The target architecture assigns CodingAgentRunner integration to
the Agent Runner in [section 4](../../../concepts/distributed-agent-studio-target-architecture.md#4-component-boundaries),
forbids a second unstructured invocation path in
[section 10](../../../concepts/distributed-agent-studio-target-architecture.md#10-code-and-release-organization),
and requires structured events and typed outcomes in
[section 13](../../../concepts/distributed-agent-studio-target-architecture.md#13-delivery-sequence).
Before the coordinated CAR adoption, Studio also built and spawned local CLI
commands and the detached Runner had its own raw process path. Parity was proven
before AGT-2373 removed those rollback paths.

**Alternatives considered.** Keeping raw local and Runner spawners behind a
permanent feature flag was rejected because every protocol, hardening, and
future container change would need multiple implementations. Moving durability
into CAR was rejected because worker reattachment, task fencing, and durable
journals are host responsibilities. Replacing the package with source or
project references was rejected because Studio and CAR have independent
release boundaries; one exact package pin keeps that boundary explicit.

**Consequences.** There is no project, workspace, process-environment, or CLI
argument switch that selects a legacy card-run engine. Old Runner environment
variables are rejected with a migration error instead of silently changing
execution. The copied Windows handle-scrub spawner, raw Runner CLI branch, and
Studio-owned card-run argv builders are gone. Provider-specific executable
paths remain host configuration, while CAR derives all invocation flags from
typed input.

Antigravity follows the same rule; there is no non-CAR Antigravity path.
Studio keeps `gemini` as the persisted CLI type of Antigravity, while CAR 0.7.0
registers `agentapi` as its `antigravity` descriptor and reserves `gemini` for
the deprecated Gemini CLI. The local host adapter therefore maps the persisted
type to CAR's `antigravity` descriptor and hands it the configured `agentapi`
path. CAR launches `agentapi new-conversation [--model=<tier>] <prompt>` or
`agentapi send-message <conversation id> <prompt>`, adds no permission flags,
and decodes stdout with the same `GeminiEventAdapter` Studio used before, so
the launch, permission, and stream contracts are unchanged. CAR's `gemini`
descriptor is never selected for a card run.

Bounded non-card utilities remain host-owned and are not alternate card-run
layers: installation and authentication probes, Git and SSH commands, deploy
helpers, and short one-shot inference used for summaries or classification.
Their files remain named exceptions in the centralization guard. The Studio
`NpmShimHealer` remains only for the non-card Claude one-shot path; CAR owns
healing for card runs.

**Implementation pointers.** Local host bridge:
[`BackendCarExecution.cs`](../../../../backend/Features/Cli/Execution/BackendCarExecution.cs).
Detached worker bridge:
[`CarWorkerExecution.cs`](../../../../runner/CarWorkerExecution.cs) and
[`DurableAgentProcess.cs`](../../../../runner/DurableAgentProcess.cs).
Provider selection without argv construction:
[`CliSelection.cs`](../../../../runner/CliSelection.cs). Mirrored ratchet:
[`backend guard`](../../../../backend.Tests/Guards/Architecture/CliInvocationCentralizationGuardTests.cs)
and [`Runner guard`](../../../../runner.Tests/CliInvocationCentralizationGuardTests.cs).

**Status.** Accepted.

---

## ADR-0078 - Engine placement and execution rule (2026-10-11)

**Status.** Accepted. Records AGT-W65 D14 to D21, all option A, and AGT-W73's
decided actor model and amendment of ADR-0032. The
[North star](../../../operations/nordstern/index.html) is the entry point for
the complete five-role target and delivery programme.

**Decision.** The Orchestrator Engine is the only decider for transitions
between steps and for planners and advisors, including batch, capacity and
improvement planning. Decision logic moves out of the monolith. The Task Server
remains the only durable authority: it validates versioned intents, grants
fenced claims, applies transitions and records receipts. Engine and Operations
Server are separate processes in every profile, although they may share a
deployment unit. Neither commands runner hosts directly or owns task truth.

A unit the Task Server admits as claimable work runs on the runner host holding
its lease. Coding, review, gate and batch attempts and orchestrator chat turns
use this rule, including their model calls, preparation, builds, tests, commits
and pushes. The Operations Server executes only non-claimable host operations,
such as developer-seat files and Git actions, host lifecycle and diagnostics,
and rendering or capture requested by a person or frontend. Its result does
not itself change task state. No pipeline step runs through it.

Every fix round continues on the reviewed delivery. One per-card budget counts
every automatic round. At budget end, non-test blocks degrade to concerns with
a linked follow-up card; `build-tests` and `tests-and-evidence` blocks escalate
with a receipt. Review prefers an eligible executor on a different host but
never waits for that preference; a project may choose a hard host requirement
(AGT-3069).

Engine instances are interchangeable under per-occurrence leases, with no
leader election: one instance in workstation and one-box profiles, two in the
distributed profile. Documentation and UI use **Operations Broker**, meaning
the broker of host operations, not a message broker. Code identifiers, images,
routes and contracts retain **Operations Server**.

**Decision method.** A Human Operator sets aims, authorizes and decides matters
reserved for a person. An AI Operator works within those bounds. A decision
step answers one bounded question from frozen grounds, chooses one typed action,
writes a receipt and ends. An execution step produces evidence and never chooses
the next step. The Engine is the runtime for the AI Operator and decision steps;
claimable execution steps run on runner hosts. Both operators use the same
intent interface with different autonomy classes. Escalation runs one way: from
decision step to AI Operator to human. A strong model chooses a typed
action from bounded, versioned grounds. Deterministic code validates authority
and safety, enforces finite execution, dispatches through the Task Server and
records a receipt. This amends ADR-0032's placement of the final choice for
these bounded orchestration decisions; its contract and loop guards remain.

As in AGT-W73, every degraded-mode trigger (model unavailable, over quota or
its invocation cap, invalid output, a forbidden action or insufficient evidence)
records `ask` and holds the transition; no deterministic fallback decides. Only
a transport failure may get one bounded retry on an alternate strong model of
the same capability and price ceiling. Cap exhaustion makes no call and writes a
no-call receipt. A configurable 24-hour emergency run limit with existing
salvage replaces the 3,600-second coding timeout. Decision cost caps apply per
card (24 calls, 8,000 input and 1,000 output tokens per call, $5 priced). The
Fluid capacity periodic host check has its own separate limit per host-day (48
scheduled plus 12 event calls, 180,000 input and 90,000 output tokens, $10
priced). Implementation: AGT-3063 to AGT-3068.

**Consequences.** This amends ADR-0063's runtime-role count from three to five
and ADR-0076's consequence that Operations Server was the fourth role. The five
roles are Studio and browser edges, Task Server, Orchestrator Engine, runner
hosts, and Operations Server with outbound agents. Shared libraries are modules,
not runtime roles. One-box Docker remains the selected standard after parity.
The Engine and Operations Server use separate processes there and in the
workstation and distributed profiles. During an Engine outage transitions wait
visibly; no other role acts as a fallback decider. See the
[target architecture](../../../concepts/distributed-agent-studio-target-architecture.md),
[operations contract](../../contracts/operations-backchannel.md), and
[review-plane contract](../../contracts/review-plane.md).
