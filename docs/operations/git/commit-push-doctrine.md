# Commit / Push Doctrine

## Headline

**The platform owns the commit boundary. Models execute work; the platform records it.** Every coding agent that runs under Agent Software Studio produces a working tree, never a commit. The runner decides when work is "done enough to record", composes the commit message, stamps the resulting SHA onto the job, and (where configured) pushes. The CLI never speaks for itself in git history. That separation is the difference between a workbench and a hopeful prompt.

## Why

- **One state machine, one author of git history.** Letting the CLI commit splits authority over the same tree between the CLI's internal heuristics and the runner's lifecycle policy. Two writers, one branch: drift is guaranteed.
- **The commit must align with the lifecycle transition.** A commit only makes sense at `3-progress -> 4-auto-review`, when the runner has *also* decided this run reached review. A CLI committing mid-run, on its own clock, breaks that alignment.
- **The recorded SHA must be the one stamped on the job.** `JobInfo.Commit` (Sha, message, file list, timestamp) is the durable evidence the detail view, the run timeline, and the per-run change set all read. If the CLI commits and the runner later commits an empty diff, the stamp lands on the wrong SHA.
- **Workers never own branches.** Coding tasks run in platform-owned `task/<id>` worktrees; only the platform creates, pushes, integrates, and cleans them up. A CLI that "tidies up" by branching, switching, or amending breaks the assumption every other layer was written against.
- **Auditability for the user.** A deterministic candidate gate records the exact manifest and decision before staging. Codex `gpt-6.2-sol` at `low` then provides additive semantic review and the commit message through `prompts/runtime/commit-message.md`.
- **Clean separation for marketing and onboarding.** "Models do work, the platform records work" is one sentence a new user can repeat back. Anything more nuanced is a leaky abstraction.

## How it works

The commit and push flow today lives in `TaskTransitionService.MoveAsync` ([backend/Services/Tasks/TaskTransitionService.cs](../../../backend/Services/Tasks/TaskTransitionService.cs)):

1. The runner finishes a CLI execution. `RunCompletionPolicy.ShouldMoveToReview(execution.Status)` ([backend/Services/Runner/RunCompletionPolicy.cs](../../../backend/Services/Runner/RunCompletionPolicy.cs)) returns `true` only when the status is `completed`.
2. `ProjectRunner.OnCliFinished` (see [backend/Services/Runner/ProjectRunner.cs](../../../backend/Services/Runner/ProjectRunner.cs) around the `RunCompletionPolicy.ShouldMoveToReview` call) invokes `_transitions.MoveAsync(jobId, TaskStates.AutoReview, ...)`.
3. Inside `TaskTransitionService.MoveAsync`, the auto-commit guard fires only when **all three** are true: the job is leaving `3-progress`, entering `4-auto-review`, and the project's `ProjectSettings.AutoCommit` flag is on.
4. `GitService.AutoCommitAsync` ([backend/Services/GitService.cs](../../../backend/Services/GitService.cs)) runs:
   - `git status --porcelain` -> if clean, returns "nothing to commit" (soft skip, no error).
   - The commit candidate gate enumerates every dirty path and exact content hash before staging, runs the built-in scanner plus any configured Quality Studio/Gitleaks adapter, and persists `results/commit-candidate-gate.json`.
   - High-confidence secret or private-key findings block. Root scratch and unrelated paths are recorded and excluded. Other suspicious artifacts pause unless the operation carries explicit operator review.
   - Evidence assets are the one narrow exception to the binary pause: a recognized asset type (`.png`, `.jpg`, `.jpeg`, `.gif`, `.webp`, `.avif`, `.pdf`) under a path the project declared in `ProjectSettings.EvidenceAssetPaths`, at or below 5 MiB, is recorded as an informational `evidence-asset` finding instead of a `binary-surprise` warning, so a screenshot the task was explicitly asked to produce commits without a manual step. A project that declares no asset paths admits nothing; an oversized or unrecognized binary under a declared path still pauses; and no declaration ever clears a block, so secret material stays refused (`EvidenceAssetPolicy`).
   - Coding-run add-all semantics are allowed only after the platform verifies the linked worktree and expected `task/<id>` branch. Direct develop, legacy, and unknown paths require explicit task-owned pathspecs.
   - `GenerateCommitMessageAsync` runs Codex `gpt-6.2-sol` at `low` against the candidate manifest, diff summary, task intent, and scoped diff. `COMMIT_REVIEW: SUSPICIOUS` pauses the commit; model output never overrides a deterministic block.
   - Falls back to `chore: snapshot for review (<N> files changed)` if the LLM hiccups.
   - The platform stages only the inspected manifest paths, verifies staged blob IDs against the manifest, and commits with the same explicit path list. A concurrent file cannot ride along.
   - The commit body records task ID, runner ID, and gate decision provenance.
   - Anything the gate held back is recorded on the card as `withheld-commit-candidates.json` (path plus finding codes per file, and whether the gate committed nothing at all). A later park reads it: the park reason names the gate and the count, and the card lists which files and why. `GET /api/tasks/{id}/git/withheld-candidates` reads the list; `POST /api/tasks/{id}/git/withheld-candidates/commit` is the operator action that commits the reviewed set, re-inspecting the exact bytes with explicit review. Explicit review clears the WARNINGS that withheld the files; it never clears a block. This closes the WEB-21 failure of 2026-09-15, where a finished delivery of 12 screenshots plus two edited files stayed uncommitted while the card escalated with cause `no-completion-signal` and an empty parked reason.
5. The folder is moved to `4-auto-review` and the resulting SHA, message, file list, and timestamp are stamped onto `JobInfo.Commit` / `JobInfo.Commits` via `_mutations.SetJobCommitOnFolder`. The detail pane and run-timeline endpoints read this stamp.
6. Per-project `AutoCommit` is a boolean setting ([backend/Services/ProjectSettingsService.cs](../../../backend/Services/ProjectSettingsService.cs), `PUT /api/projects/{name}/auto-commit`) so a user who would rather stage commits manually can keep the rest of the lifecycle automatic.
7. Per-project `AutoPushStrategy` controls when stamped commits are pushed:
   - `never`: the operator pushes manually.
   - `on-completed`: push only after a job reaches `6-completed`, meaning it has passed review.
   - `always-immediate` (default): push immediately after auto-commit and again on completed as an idempotent backstop. Remote durability is the default; review findings produce follow-up commits instead of leaving history on one machine.
8. Completed pushes use `GitService.PushShaAsync`, which runs `git push origin <sha>:refs/heads/<targetBranch>`. The sequential completed-job path uses `main`; the parallel worktree path passes `task/<id>` before integration so the task branch is durable on `origin`. It first checks whether the SHA is already an ancestor of the remote branch, skips if so, and relies on normal git fast-forward rules. It never force-pushes. When both `develop` and `main` exist, the direct `main` path fails closed unless the candidate is the exact tip already published on `develop`; raw task and delivery SHAs must go through the ordered develop-then-main integration path.
9. The completed push runs off the request path. The move to `6-completed` enqueues a snapshot on `CompletedPushQueue` (instant, non-blocking) and returns; `CompletedPushWorker` drains the queue and performs the `git fetch` + `git push` on a background thread. The push was previously awaited inline, so a "move to complete" took 2-3 s on the network round-trip; the SHA is immutable, so the deferred push is always still correct.
10. `CompletedPushBackstopHostedService` sweeps `6-completed` every 15 minutes and retries completed-job SHAs that are not on the remote. This covers missed transition triggers, backend restarts, and anything still queued when the worker shut down. The sweep pushes only commits reachable from the card's integrated result (`TaskIntegrationStatus.Sha` when the card is `integrated`, otherwise the fenced `ReviewSubjectStore` result SHA) and not already on the remote; a card whose integrated result is already on the remote is skipped entirely, and a commit that is neither an ancestor of the integrated result nor of the remote is marked `TaskCommitInfo.PushStatus = "superseded"` and never attempted again (AGT-2761: a card with dozens of intermediate fencing commits used to have every one of them pushed and rejected every cycle, forever). A non-fast-forward rejection backs off (15 min / 1 h / 6 h) before the fourth rejection marks it `"push-rejected"` and permanently stops the retries; one `managed-repo-push-failed` event fires at that terminal transition, not per attempt. `TaskTransitionService.PushJobCommitsDetailedAsync` implements the selection and backoff so the immediate on-completed push and the backstop sweep share one rule; the backstop logs one summary line per cycle (cards scanned, commits pushed, cards already integrated, commits superseded, commits rejected) instead of a warning per rejected commit.
11. Workspace evidence commits follow the same durability rule. `WorkspaceArtifactCommitService` enqueues every successful artifact commit on `WorkspaceArtifactPushQueue`; `WorkspaceArtifactPushWorker` pushes `HEAD` to `origin/main` off the run path and retries transient failures with bounded exponential backoff. A 30-second timeout promotes later attempts to the 600-second catch-up budget, pushes are single-flight per repository, and a spent budget raises `workspace-repository-push-failed` with the ahead count. `WorkspaceArtifacts:AutoPushEnabled` defaults to true. The full path classification, maintenance values, hourly tracked sweep, and recovery procedure live in [the workspace repository lifecycle](../workspace-repository-lifecycle.md). With `TaskArtifacts:Source = task-server` the workspace repository is the Task Server's export: the backend makes no evidence, run-boundary or sweep commit into it and pushes nothing there; the Task Server export job commits and pushes it (AGT-3320).
12. Backend-owned mutations of tracked project files use `ManagedRepositoryMutationService`. It holds a per-repository gate across the write and exact-path commit, refuses a target path that was already dirty, restores the declared paths to `HEAD` when the commit fails, and queues the full commit SHA plus its checked-out branch on `WorkspaceArtifactPushQueue`. This is the non-task counterpart to the runner commit boundary for discovery keys, lifecycle receipts, content-metadata companions, and similar service writes. Before such a commit it fast-forwards the checked-out branch to origin under the project's ref lease. A push that origin rejects as non-fast-forward is replayed onto origin's tip and pushed as a new commit without force; a conflicting replay stops with one `platform-commit-replay-conflict` advisory (AGT-4759, see the pipeline domain map).

    Dossier decisions, tags, goals, lifecycle and review records, keys, authoring, and concept acceptance use the same durable outbox. On a networked installation, every Dossier commit in a project checkout with an origin queues this obligation regardless of the task auto-push setting. The worker pushes an exact delivery to `agent-studio/dossier/<commit-sha>` with the host's GitHub App configuration. If the commit's parent carries unpublished work, the delivery contains only the replay of the Dossier commit onto the published tip. The existing integration lane merges, gates, and publishes the delivery. Studio retires the receipt after a fresh origin check confirms the delivery. A failed stage leaves the receipt for the next outbox sweep. A failed lane attempt or a replay conflict is recorded with the published tip it ran on (AGT-5338): the receipt waits, also across a restart, until origin advances, then drops the stale delivery pin and tries once on the new tip. A second failure parks the receipt as `.conflict` and raises one `dossier-publication-parked` advisory. On repositories with a develop line and a main release branch, Dossier publication targets develop.
13. A platform-owned commit is not considered remotely durable until verification reports no commits ahead. Final workspace, task, and integration push failures emit the typed `managed-repo-push-failed` operator-feed event with repository, branch, status, and error context; later commits and backstop workers retry pending history.
14. Project Overview renders the managed `main`, `develop`, and `task/*` tracking branches from the git inventory. `ahead == 0` is the pushed state; a positive ahead count is shown as unpushed, with a subdued warning above 50 commits.

The commit-message template is editable in [prompts/runtime/commit-message.md](../../../prompts/runtime/commit-message.md) and is the single source of voice for every commit the platform produces, regardless of which CLI did the work.

## Branch boundary

Coding tasks use an isolated, task-owned worktree on `task/<id>` even in the primary sequential slot. The platform commits there, pushes the task branch with retry, then serializes integration into the configured work branch. A failed task-branch push is visible as the Warn `task-branch-unpushed` outcome issue; branch cleanup runs only after integration.

Interactive operator edits may still exist directly on `develop`. Read-only tasks, legacy repositories, and unknown recovery paths may also lack a task worktree. Those paths never receive an implicit add-all commit: the platform must capture and supply the exact reviewed pathspecs, including for an operator-confirmed crash-recovery item, or leave the changes dirty for attribution. A file that appears after the pending recovery manifest was shown remains dirty and cannot join that snapshot.

The boundary is the same in both modes: worker CLIs do not create branches, switch branches, merge, commit, or push. The platform owns those operations. PR-shaped review remains a future integration strategy; the current implemented path is direct merge plus visible conflict or unpushed-branch outcomes.

Historical and externally coordinated deliveries can already exist directly on
the configured integration branch without a task branch. Acceptance treats this
as `AlreadyOnIntegrationBranch` only when every current attributed commit for
that repository is proven to be an ancestor of the integration branch. The
evidence SHAs are recorded on the integration step. A missing task branch with
missing or unresolved attributed commits remains `NoTaskBranch`; direct-delivery
recognition never waives commit membership or the push durability rules above.

### Out-of-pipeline card-scoped merge (operator recipe)

Two operator paths land a reviewed delivery on the integration branch without
the pipeline: the card-scoped merge
(`merge(AGT-nnnn): integrate reviewed delivery (operator card-scoped merge)`)
and the salvage recipe, which merges work that exists only on a runner salvage
fence. Both leave the card integrated in Git and silent in its own record. That
is how AGT-2706 shipped with v0.3.0 while its `integration` field stayed
`undefined`, and how the AGT-2736 merge `fc7aa3a73` left no record at all.

Recording the merge is a step of the recipe, not an afterthought:

1. Merge the reviewed delivery (or the salvage fence) into the integration
   branch and push it, as today.
2. Run the record step from the repository that carries the merge:

   ```bash
   scripts/record-operator-merge.sh --task AGT-2706 --merge 9cfc0e074 --project PROJ-002
   ```

   It derives the delivery commits from the merge, posts the integration record
   through `POST /api/tasks/{key}/integration-records`, and then reconciles the
   project so the `next-attempt` placeholder the merge left standing is cleared
   and anything still contradicting Git is reported.
3. Check the card's delivery claim
   (`GET /api/tasks/{key}/delivery-claim`, and the claim shown on the card):
   it must read as integrated, naming the merge that carried the delivery.

Skipping step 2 is recoverable but not free: containment still decides the
card's verdict, so the card is not reported as unintegrated, but the merge, its
branch, its timestamp, and who performed it are lost. See
[The completion contract](../../concepts/task-integration-and-merge-workflow.md#the-completion-contract-agt-2817).

## What models / CLIs should leave to the platform

Worker prompts use a calm ownership rule: please do not commit or push yourself; the platform commits after review. If a worker still creates a normal linear commit, that is recoverable bookkeeping drift. The runner shows an Info finding and folds the commit back into the platform commit where safe. If cleanup cannot be proven safe, the pipeline continues with a visible `worker advanced HEAD - needs cleanup` hint.

Read-only inspection such as `git status`, `git diff`, and `git log` remains fine. The hard safety boundary is narrower:

- Never push to a protected branch.
- Never rewrite history that existed before the current run.
- Never use destructive operations that discard uncommitted or foreign work.

Runtime prompt scope and `AgentGitCommandGuard` still prevent routine mutation by default. The post-run backstop in `ProjectRunner.OnCliFinishedAsync` compares the actual worker-directory HEAD before and after the process. A linear advance produces `[worker-head-advanced]` with Info severity. `GitService.FoldWorkerCommitsIntoPlatformCommit` performs a guarded `reset --soft` only when current HEAD still matches the observed worker tip and the run-start SHA is its ancestor. The file changes then flow through the normal platform commit. Only a verified protected remote change with worker push evidence, or proof that the original local branch ref no longer contains the run-start SHA, produces High `[agent-git-violation]` and stops for human review. A non-linear end HEAD by itself may only be a branch switch and remains an Info finding.

## What the orchestrator does

The orchestrator (the per-project supervisory Claude session that wraps a project's pipeline; see [ADR-0017](../../system/architecture/decisions/adr-archive.md#adr-0017---supervisor-as-advisory-layer-above-the-deterministic-orchestrator-2026-05-04)) is a **supervisor over the runner, not a second author of git history**. Its role with respect to commits and pushes:

- **Supervise**, do not commit. The orchestrator may *check* whether the runner committed, whether the working tree was clean, whether the SHA stamped on the job exists - and it may emit a `STEER` follow-up that asks the runner to retry or asks the worker CLI to re-run if the commit step skipped due to a fixable cause. It must not run `git commit` itself.
- **Supervise**, do not push. The orchestrator may verify that the local SHA reached the remote and surface a typed advisory if it did not. The push call itself is the runner's.
- **Speak through typed messages.** Per ADR-0002, the orchestrator's voice in the activity log is `OrchestratorChatLog` ([backend/Services/Runner/OrchestratorChatLog.cs](../../../backend/Services/Runner/OrchestratorChatLog.cs)) entries (`decision`, `reissue`, `heuristic`, `giveup`). A commit-supervision verdict is one of those; it is not a side-channel git invocation.

Why not let the orchestrator commit when the runner skipped? Because the runner skipping is data: either the working tree was clean, or AutoCommit was off, or the run did not reach review. Each of those has a deliberate meaning. An LLM "fixing" the skip by committing anyway would launder a state-machine signal into a silent write, which is the failure mode ADR-0002 was written to prevent.

## Future / known gaps

The doctrine above describes today's commit and completed-push path. Remaining gaps are persisted per-job push evidence and higher-level push supervision.

- **Worker-run commit/push ownership is now explicit.** [prompts/runtime/runner-fresh-start.md](../../../prompts/runtime/runner-fresh-start.md), `runner-resume-interrupted.md`, `runner-resume-restart.md`, and `runner-recovery-continuation.md` ask the worker to leave commits and pushes to the platform, while explaining that an accidental commit is shown and cleaned up rather than punished. `TaskRunnerPromptTests.AllRunnerTemplates_UseCalmPlatformCommitOwnership` locks this in.
- **Worker-run git mutation blocking now exists for CLI subprocesses.** `AgentGitCommandGuard` injects a worker-only git wrapper into Claude, Codex, Antigravity/Gemini, and Copilot runs. The wrapper blocks commit/push and other history-mutating verbs by default, while platform-owned `GitService` calls and manual/operator actions keep using the normal environment.
- **Worker-run commit detection remains as a backstop.** `ProjectRunner.OnCliFinishedAsync` treats a linear run-window HEAD advance as an Info finding and attempts guarded cleanup. Only verified protected-branch push damage or a rewrite of pre-existing history is an `agent-git-violation`.
- **No end-to-end regression test for the `JobInfo.Commit` stamp via `MoveAsync`.** `TaskCommitBindingTests` pins the lower-level `JobMutationService.AppendJobCommitOnFolder` path, and `AutoPushStrategyTests` reads a pre-stamped SHA off `JobInfo.Commit`, but no spec drives `TaskTransitionService.MoveAsync(3-progress -> 4-auto-review)` against a faked `GitService` and asserts the resulting `JobInfo.Commit.Sha` matches what `AutoCommitAsync` returned. The stamping wire is therefore exercised only transitively.
- **Completed-branch push outcome is not persisted beside `JobInfo.Commit` yet.** `GitService.PushShaAsync` returns a typed `GitPushResult` (`pushed` / `already-remote` / `remote-rejected` / `failed`), and `CompletedPushBackstopHostedService` logs the count of pushed commits, but the sequential completed-job path does not stamp a `push` block next to `commit`. This is separate from Slice B task-branch durability: failed `task/<id>` pushes are already persisted through `[task-branch-unpushed]` orchestrator chat and surfaced as a Warn outcome issue.

## Suggested follow-ups

Concrete, scoped coding tasks discovered during this analysis. Each is the deliverable for a separate queued job; nothing below is in scope for this documentation task (per task contract: no production code changes here).

Status legend: **Done** - already shipped, kept in the list as a record; **Open** - needs a queued task; **N/A** - superseded or no longer relevant.

- **[Done] Commit-message generator anchored on task intent and candidate evidence.** Codex `gpt-5.4-mini` receives the task title, first prompt paragraph, latest Extend prompt, candidate manifest, diff summary, and scoped diff. Its strict sentinel can pause suspicious changes but cannot override the deterministic gate. The deterministic fallback remains available when the model call fails.
- **[Done] Push wired end-to-end.** Per-project `AutoPushStrategy` (`never` / `on-completed` / `always-immediate`) plus the `CompletedPushBackstopHostedService` sweep cover the original "push is missing" gap from the first audit. Covered by the six `AutoPushStrategyTests` cases against a real bare remote: `MoveToCompleted_PushesStampedCommitToMain`, `CompletedPushWorker_PushesQueuedCommitToMain`, `MoveToCompleted_OffloadsSlowPushFromRequestPath`, `MoveToCompleted_WhenStrategyNever_DoesNotPush`, `Backstop_PushesCompletedCommitMissedByTransition`, and `MoveToCompleted_DoesNotForcePushDivergedRemote`. Implementation: `GitService.PushShaAsync` ([backend/Services/GitService.cs](../../../backend/Services/GitService.cs)), `TaskTransitionService.MoveAsync` + `TaskTransitionService.PushCompletedJobCommitsAsync` ([backend/Services/Tasks/TaskTransitionService.cs](../../../backend/Services/Tasks/TaskTransitionService.cs)), `CompletedPushWorker`, `CompletedPushQueue`, and `CompletedPushBackstopHostedService.RunOnceAsync`.
- **[Done] Settings UI: surface AutoCommit and AutoPush per project.** Project Detail now exposes the Auto-commit toggle (`data-testid="project-detail-auto-commit"`) and a three-way Auto-push selector (`data-testid="project-detail-auto-push"`) directly in the project page. See [frontend/src/app/features/project-detail/components/project-detail.html](../../../frontend/src/app/features/project-detail/components/project-detail.html) lines 197 to 233.
- **[Open] Persist completed-push outcome beside `JobInfo.Commit`.** Stamp the typed completed-job push outcome (`pushed` / `already-remote` / `remote-rejected` / `failed` / `no-remote-configured`) onto a new `JobInfo.Push` field so the detail view can render it next to `JobInfo.Commit` without re-querying the repo. Task-branch push failures already have a visible `task-branch-unpushed` outcome issue; this follow-up is specifically for the sequential completed-job push surface.
- **[Open] Orchestrator "did push happen?" supervision step.** After the runner reports a successful completed-push, the per-project orchestrator should `git fetch` and verify the SHA reached the remote. If not, emit an `OrchestratorChatLog` `decision` advisory and (in auto mode) a STEER that asks the runner to retry. Today the backstop sweep papers over missed transitions, but the orchestrator does not raise a typed voice when the remote diverges. Implementation lives behind `Supervisor:AutoInterventionEnabled` per ADR-0017.
- **[Done] Update runtime prompts with calm commit ownership.** The worker-run templates ask the CLI to leave commit and push to the platform, explain that accidental commits are shown and cleaned up, and reserve the hard warning for protected pushes and rewrites of pre-existing history.
- **[Done] Worker-only git command guard.** `AgentGitCommandGuard` prepends a generated git wrapper to worker CLI subprocess `PATH`. It blocks commit, push, branch, reset, checkout, clean, stash, tag, and related history-mutating verbs unless the explicit allow environment flag is present. Covered by `AgentGitCommandGuardTests`.
- **[Done] Worker-run commit cleanup guard.** The runner compares the worker-directory HEAD range before platform integration. A normal linear worker commit becomes an Info `worker-head-advanced` finding and is folded into the platform commit where safe. Cleanup failures stay visible without stopping the pipeline. Only protected-branch pushes and rewrites of pre-existing history retain the High escalation.
- **[Open] Backend regression test: `JobInfo.Commit` is set after a successful Progress -> Review transition.** Drive `TaskTransitionService.MoveAsync(3-progress -> 4-auto-review)` with a faked `GitService` that returns a fixed SHA, and assert the moved `JobInfo.Commit.Sha` equals that SHA, the `Files` list is populated, and the timestamp is recent. Pins the wire so a future refactor of `MoveAsync` cannot silently drop the stamping side-effect.
- **[Done] Guard-level regression test for git verbs.** `AgentGitCommandGuardTests` asserts that read-only inspection commands remain allowed while mutating git commands are classified as forbidden, and that the child process environment is guarded unless the explicit allow flag is present.

## Audit log

### 2026-09-08 (AGT-2761: completed-push backstop selection and backoff)

Triggered by an operator finding: QS-85 (Quality Studio) completed with 42 attributed commits from 73 fences, but only the two commits of the final, integrated fence were ancestors of `origin/main`. The backstop pushed all 40 superseded intermediate commits every 15-minute cycle; GitHub rejected each as non-fast-forward, producing thousands of `Auto-push skipped ... remote-rejected ... non-fast-forward` log lines and one `managed-repo-push-failure` bus event per attempt per day, while the card's integration was already `integrated` (anchor-ancestor) and nothing was actually missing.

- `TaskTransitionService.PushJobCommitsDetailedAsync` (backing both `PushCompletedJobCommitsAsync`/`PushJobCommitsAsync` and the new detailed variants) now selects only commits reachable from the card's integrated result or the remote target branch, marks the rest `TaskCommitInfo.PushStatus = "superseded"` permanently, and skips a fully-integrated-and-already-remote card entirely without any per-commit push call.
- A non-fast-forward rejection is tracked per commit (`PushAttempts`, `PushNextRetryAtUtc`, `PushError`) and backs off through `CompletedPushSelectionPolicy.RejectionBackoff` (15 min / 1 h / 6 h) before the fourth rejection marks it `"push-rejected"` and stops retrying; the `managed-repo-push-failed` bus event now fires once, at that terminal transition, not per attempt.
- `CompletedPushBackstopHostedService.RunOnceAsync` logs one summary line per cycle (cards scanned, commits pushed, cards already integrated, commits superseded, commits rejected) instead of a warning per rejected commit.
- The task-detail Git pane's commit chain (`TaskCommitRoundsComponent`) renders a small badge for a commit the backstop permanently stopped pushing (`superseded` / `push-rejected`) or is currently backing off, so the state described above is visible on the card rather than only in the backend log.
- Tests: `AutoPushStrategyTests` gained cases for superseded-commit skip, integrated-card skip, and the backoff-then-terminal sequence with a single bus event (`backend.Tests/AutoPushStrategyTests.cs`); `task-commit-rounds.component.spec.ts` covers the new badges.

### 2026-05-14 (this revision)

Triggered by `5-human-review` reissue note asking that each open item be addressed or documented as out-of-scope with a proposed follow-up. This task is documentation-only (no production code changes) so every open item below is reframed as a queued follow-up task rather than implemented here.

- Verified push is wired (was the prior audit's "first priority" gap): `GitService.PushShaAsync`, `AutoPushStrategy`, `CompletedPushBackstopHostedService`, and the four `AutoPushStrategyTests` cases (success, never, backstop, diverged-no-force-push). Marked **Done** above and removed from the "Future / known gaps" list.
- Verified the Settings UI gap: Project Detail now ships the Auto-commit toggle and the three-way Auto-push selector. Marked **Done** above.
- The remaining items in this doctrine are follow-ups for completed-job push evidence and supervision. Worker prompt prohibitions and the worker-only git command guard have since shipped and are listed as **[Done]** above.

### 2026-05-14 (Slice B: commit-message intent enrichment)

Second pass on the same `5-human-review` reissue note. The previous run shipped slices C (tree view) and D (split layout) and triaged A1 (push wiring) as "already shipped, verified." Slice B (the small commit-message prompt enrichment) and the open question about what "Orchestrator" means in the user's prompt remained.

- Slice B implemented. `prompts/runtime/commit-message.md` anchors on task intent and commit candidate evidence. `GitService.GenerateCommitMessageAsync` resolves task fields from the job folder before invoking Codex `gpt-5.4-mini`, with empty-string fallbacks for legacy jobs.
- Open question resolved as documented default per the AGENTS.md memory "don't re-ask blocked questions on resume". In the user's German prompt, "Orchestrator" means the **platform / runner**, not the per-project supervisor session. The doctrine has read this way from the first revision ("The platform owns the commit boundary") and is reinforced by ADR-0017's advice-first / force-rare rule: the supervisor verifies, the runner records. This run implements against that reading; if the user actually meant the supervisor session should commit / push (rather than verify), reopen the question in a new task and we will diverge from the doctrine deliberately.
- Live prompt probes are run only from the stable-driven `@billable` Playwright rail. Structural prompt tests pin the variable surface and strict sentinel; the next stable probe must exercise Codex `gpt-5.4-mini`.

### 2026-06-01 (auto-review false-negative refutation: Slice A1 push wiring)

Third pass, triggered by an `4-auto-review` follow-up that returned a **block** on `requirement-fit` with the summary "Orchestrator push wiring (Slice A1) is missing despite being explicitly required by prompt." Re-verified against the code at `main`: the push wiring is present and tested, so this is a false negative, not a code gap. The likely cause is that the reviewer reasoned from the prior run's terse "pre-existing / out-of-scope" wording (and from a doctrine citation that still used the pre-rename service name) rather than from the implementation.

- Push wiring confirmed implemented: `GitService.PushShaAsync` (validates the SHA, fetches origin, returns `already-remote` when the SHA is an ancestor, pushes `sha:refs/heads/<targetBranch>`, classifies failures as `remote-rejected` / `failed`, never force-pushes); `TaskTransitionService.MoveAsync` reads the per-project `AutoPushStrategy` and on the move into `6-completed` (strategy not `never`) calls `PushCompletedJobCommitsAsync`, while `always-immediate` pushes the stamped commit at the prior transition; `CompletedPushQueue` + `CompletedPushWorker` keep the push off the move request path; `CompletedPushBackstopHostedService` (registered in `Program.cs`) sweeps for missed transitions.
- Push wiring confirmed tested: the six `AutoPushStrategyTests` cases run against a real bare remote and were green this run. Backend evidence this run: `dotnet test --filter AutoPushStrategyTests|TaskRunnerPromptTests` reported 36 passed / 0 failed (6 push + 30 commit-message). Backend `OrchestratorApi.csproj` compiles with 0 errors; frontend production code type-checks with `tsc -p tsconfig.app.json` (exit 0).
- Orchestrator semantics: unchanged from the 2026-05-14 resolution above. The user's prompt word "Orchestrator" maps to the **platform / runner** (the deterministic actor that auto-commits on `3-progress` to `4-auto-review` and auto-pushes on the move to `6-completed`), not the ADR-0017 supervisor session, which stays advisory and must not author git history.
- Commit info on the job task: present. `TaskInfo.Commit` (and `TaskInfo.Commits`) carry the SHA, message, file list, and timestamp; the task-detail git pane renders the tree view and split diff from it. Note that a commit recorded before the Job to Task and studio-shell refactors (for example this job's own `53c556b`) stores the file paths that existed at commit time (`frontend/src/app/components/job-detail/git-pane/...`), which the refactors later relocated to `frontend/src/app/features/task-detail/components/git-pane/...`; that is historical metadata, not missing work, and a reviewer reading "+0/-0" off such a commit is seeing the relocation, not an empty diff.
- Frontend behavioural evidence (Playwright) remains environment-blocked: the dev backend is offline by default (Playwright-only lifecycle) and the e2e suite is stale on the Job to Task route rename (specs call `/api/tasks`, which now 404s). Standing mitigation is the production `tsc` compile plus the `git-file-tree.component.spec.ts` unit spec; the behavioural run happens in a stable-driven session. This gap is unchanged and is not a regression introduced by any git-problem run.
