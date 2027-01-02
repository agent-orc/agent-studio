# Monolith hosted services and decision ownership

AGT-3060 (I18) moves the background deciders' rules into the shared decision
library (`orchestration-decisions/`) and makes them occurrences of the AI
Operator role in the Orchestrator Engine (AGT-W65 D14 A, AGT-W73 O1 A). The
operator decision of 15.10.2026 keeps the per-transition execution switch of
AGT-3058/3059 as the single selector of who decides: the default stays
`Monolith`, and with `Monolith` selected the monolith keeps deciding through the
same library. Removing the Monolith mode is a later step, after every profile
runs on `Engine` and is stable.

This inventory lists every hosted service and background handler that
`backend/Host/Program.cs` and `OrchestrationLoopRegistration` register,
classifies it, and names the owner of its decision. Update the table whenever a
hosted service is added, moved or removed. The guard
`backend.Tests/Architecture/MonolithDecisionBoundaryTests.cs` enforces the
classes below and rejects backend construction of transition receipts without
a baseline exception list.

## Classes

| Class | Meaning |
|---|---|
| decide, operator | An AI Operator decider. Its rule is in `AiOperatorDecisionPolicy` of the decision library. The service collects typed facts and submits them through `AiOperatorDecisionGateway`; the `OperatorDecision` switch selects whether the monolith decides in process (`Monolith`, default) or the engine decides (`Engine`). The service applies the decision, or its `IAiOperatorEffect` applies the engine receipt. |
| decide, switched | A service gated by an AGT-3058/3059 transition profile (`CodingCompletion`, `ReviewReport`, `GateResult`, `OperatorSweep`, `OperatorDecision`). `MonolithTransitionSwitch.For` selects the owner. |
| decide, local | The local runner and three supervisor deciders without engine occurrences. OrchestratorPrep, MetaCycle and AutoIntervention keep running on the monolith when `OperatorDecision` selects Engine. The guard keeps this set closed. |
| apply-recover | The service applies an already recorded decision, replays a keyed write, or recovers authority state after a restart. It stays with the task authority until the Task Server cutover (I11). |
| decide, event | A residual decision in a request handler that applies an outcome a runner host reports. It moves with the Task Server planes (I11). |
| report | Diagnostics, alarms, advisories or projections; no lane move. |
| infra | Caches, watchers, Git maintenance, process reaping, retention, sync. |

## Who decides

- `Orchestration:Transitions:<profile>` selects the mode per profile, with the
  rollout journal's operator switch and rollback on top
  (`OrchestrationRolloutStore`) and `Orchestration:ExecutionMode` as the
  fallback. Every profile defaults to `Monolith`. No host forces a mode at
  startup, and an explicitly configured `Monolith` profile is honored.
- The AI Operator deciders share the profile `OperatorDecision`
  (`AiOperatorDecisionGateway.Transition`). On `Monolith` the gateway returns the
  library decision at once and the service applies it. On `Engine` (or
  `Shadow`) the gateway records an `OperatorDecision` occurrence; the engine's
  `AiOperatorDecisionLoop` decides with the same `AiOperatorDecisionPolicy` and
  returns a receipt with the decider, effect, autonomy class and reason. The AI
  Operator acts on A0 and A1, records an A2 action as a proposal for a person,
  and asks a person instead of taking an A3 action. The authority applies an
  Act or Ask receipt through the decider's `IAiOperatorEffect`; each effect
  checks the lane and the frozen facts again before it writes.
- `stall-intervention` keys an occurrence on the stall case or the checked
  intervention per five-minute period, and the occurrence's task id is the
  stall subject (`host:<name>`, `gate:<project>:<plan>`), not a card. Its
  effect implements `IAiOperatorProposalEffect`, so an engine Propose receipt
  also writes the A2 proposal receipt.
- The residual deciders `delivery-chain`, `cause-breaker`, `intake-routing`,
  `acceptance-rail`, `brief-check-routing` and `green-deploy-release` key their occurrences on a hash of the facts
  (`AiOperatorDecisionGateway.FactsSubjectKey`): unchanged facts map to one
  occurrence, so an engine Hold is not asked again until a fact changes.
- With `OperatorDecision` on `Engine` and the engine stopped, these deciders
  only record pending occurrences and move no card;
  `MonolithOrchestrationRecoveryService` raises the existing engine-unavailable
  alert after one minute. Switching the profile back to `Monolith` is the
  rollback: the next pass decides in process through the same library.
- `OrchestrationEngineReadiness` is a report, never a hold. It records each
  authenticated engine request on `/api/v1/orchestration` and is required only
  while a profile selects the engine. `GET /healthz/orchestration-engine`
  answers `ready` (200), `engine-not-live` (503) or `not-required` (200).
  `OrchestrationEngineReadinessService` logs at startup whether an engine
  identity is enrolled and, after `StartupGraceSeconds` (default 60) without
  contact, raises one operator feed alert per watch path and outage. Readiness
  is not required behind the Task Server plane proxy or on a public-demo host.

## Inventory

Registration abbreviations: `!PD` means not the PublicDemo execution profile;
`loop` means `OrchestrationLoopRegistration` under the loop-host switch
`Orchestration:ExecutionMode=Monolith` and `!PD`.

| Hosted service | Registration | Class | Owner after AGT-3060 |
|---|---|---|---|
| MonolithOrchestrationRecoveryService | always | apply-recover | Authority. Activates prepared occurrences, replays `applying` receipts, alerts on engine outages, and applies the rollout's rollback to the monolith policy. Re-arms the batch admission of a completed engine `DeferToBatch` decision whose card waits in Auto Review without a queue entry or ownership past admission, and clears wait markers that name a finished occurrence. |
| OrchestrationEngineReadinessService | always | report | Authority host. Reports engine readiness and alerts when a profile selects the engine and no engine is live. |
| HostQuotaSyncService | always | infra | Authority host. Imports parsed subscription readings from Task Server when the networked profile uses the remote task plane. |
| CodexRunsPerSignInSyncService | always | infra | Authority host. Copies Studio's codex-runs-per-sign-in policy into the standalone Task Server's claim-plane cache, since that process has no access to Studio's model-selection policy store (AGT-5789). |
| CardMoveExpiryService | !PD | apply-recover | Backend selection authority. Ends time-boxed card distribution moves and reconciles timeline receipts through the persisted move store. |
| DistributionRoundHostedService | !PD | apply-recover | Backend selection authority. Ticks every minute: refreshes the quota distribution signals, finishes rounds a restart interrupted and runs a distribution round every 15 minutes or on a new signal, in the mode the workspace policy sets (AGT-5246). |
| FitOutcomeHostedService | !PD | report | Authority host. Checks every hour and, once per finished month, opens an Owner decision record for each provider fit table change the fit outcomes support (AGT-5249, QD-D5 option B); it never edits the table file. |
| EngineApplierCanaryService | always | apply-recover | Authority. Probes the effects of the first engine decisions after a rollout switch (AGT-3218), passes the applier canary, or rolls the profile back to the monolith and raises an operator alert with the card and its manual redrive when an effect is missing after its deadline (apply deadline while the applier runs, effect window after completion). |
| LinkSupervisor | always | infra | Authority host |
| GitHubAppHostCredentialService | !PD | infra | Authority host |
| CredentialLifecycleHostedService | always, idle in PD | report | Authority host. Reports metadata-only credential expiry and manual rotation deadlines to the Owner feed at 14 and 3 days (WI-1); no credential rotation or lane transition. |
| QualityStudioRevokeOutbox | always | infra | Authority host. Delivers persisted Quality Studio session revocations with bounded retries; makes no task transition decision. |
| QualityChangeReviewOutbox | always | infra | Authority host. Delivers persisted Review Plane verdicts to Quality Studio with a seven-day retry bound; makes no task transition decision. |
| ModelCallUsageReports | configured Task Server ledger | report | Publishes and revises scoped Magazine issues over the shared usage query. |
| ModelInvocationPublisher | always | infra | Replays the host model-call outbox to Task Server after durable acknowledgement. |
| OrchestratorChatLegacyMigrationHostedService | !PD | infra | Authority host |
| ProjectChatStartupService | always | infra | Authority host. Migrates legacy project chat and refreshes indexes; shutdown cancels the scan and awaits the active file or SQLite operation. |
| DecisionReminderSweepHostedService | always | report | Authority host |
| StudioVersionFacts | always | infra | Authority host. Keeps the current team and owner preference file versions with their content when the published Studio data snapshot changes, checked every five minutes, so decision version comparisons read stored facts (AGT-4975). Makes no transition decision. |
| DeliveryChainReconciler | always | decide, operator | AI Operator decider `delivery-chain` (`DeliveryChainPolicy`). Effect: `DeliveryChainReconciler` moves the card; a red merge gate is still routed by `GateFailureRouter` before it may park (gate triage, a host rule in the baseline). |
| BatchMoveJobCoordinator | !PD | apply-recover | Authority (applies an operator command) |
| TaskIndexCacheDiagnosticsService | always | infra | Authority host |
| TaskMoveFollowUpWorker | always | infra | Runs lane-move follow-ups (provenance anchor, archive branch reclaim) after the answer, from `.metadata/move-follow-ups/` (AGT-5318); no lane move. |
| MemoryFootprintCensusService | always | infra | Authority host |
| LastSeenPersistenceService | always | infra | Authority host. Flushes coalesced client and runner last-seen updates outside request paths. |
| RouteUsageService | always | infra | Authority host. Imports the control-plane audit log into the route usage counter once and flushes the per-route counts every minute and on shutdown (AGT-4739). Makes no transition decision. |
| AgentMessageBusSeedHostedService | always | infra | Authority host. Seeds built-in bus participants and awaits the active JSON write on shutdown. |
| BoardSummaryPersister | always | infra | Authority host. Single writer of the persisted slim board (`board-summaries.db`, Git facts S5): after each task index publication it writes the changed projects' board cards, which a cold board read serves as `restored`. Makes no transition decision. |
| BoardShadowWorker | always | infra | Authority host. Idle unless `Board:Source` is `task-server-shadow` or `task-server`; then it mirrors the published task index generation into the Task Server board read model and records shadow differences by card and field (AGT-3317). Makes no transition decision. |
| TaskFileMirrorWorker | always | infra | Authority host. Idle unless `TaskArtifacts:Source` is `task-server-shadow` or `task-server`; then it copies task folder files into the Task Server's `task_files` by content hash, off the request path, until the write cutover (AGT-3320). Makes no transition decision. |
| OperatorCandidateAuditRepair | always | apply-recover | Authority host. Restores missing timeline audits from persisted operator candidate receipts at startup; makes no transition decision. |
| PublishedGateEvidenceBackfill | always | apply-recover | Authority host. Adds missing published gate evidence once at startup from a card's own exact, passed, full-suite pre-develop gate receipt on a first-parent commit (AGT-3747), from every gate log of the card and keyed by published SHA (AGT-3756); logs its counts; idempotent, makes no transition decision. |
| ResultSummaryRetryScheduler | !PD | apply-recover | Authority |
| AttemptArchiveIndexWarmupService | always | infra | Authority host |
| RemoteQueueStarvationWatchdog | !PD | report | Authority host |
| RemoteAttemptReceiptSweep | !PD | apply-recover | Authority. AGT-4660: writes the usage receipt or unpriced marker of remote coding attempts that ended (terminal, or lease expired) without a completion. No lane move. |
| AcceptedResearchPublicationRecovery | !PD, outside test hosts | infra | Authority host. Reconciles indexed, committed Magazine publications and updates card receipts. Makes no transition decision. |
| AuditSinkForwarder | always | infra | Authority host. Copies control plane audit entries to the configured off-host sink, records the forwarded position, and alerts when the sink stops accepting entries (security model SM-1). Idle without a sink. Makes no transition decision. |
| ControlPlaneAuditVerifier | always | report | Authority host. Recomputes the control plane audit chain, compares it with the sink, and raises an acute alert on a change, gap, or mismatch (security model SM-1). Makes no transition decision. |
| WorkloadKeyRotation | issuer configured, !PD | infra | Authority host. Stages the next JWT-SVID signing key and retires expired verification keys. Makes no orchestration transition decision. |
| OperatorKillSwitchService | always | infra | Authority host. Holds the control plane lock the out-of-band kill switch checks, applies its latch, retries the Operations Server revocation of operator principals, sends pending Owner notices, and runs the scheduled kill switch drill (security model SM-2). Makes no transition decision. |
| BreakGlassWindowService | always | apply-recover | Authority host. Closes expired break-glass windows, retries opening alerts, and creates one Human review card per closed window after control-plane recovery (security model SM-7). Makes no transition decision. |
| OperatorApprovalNotifier | always | report | Authority host. Sends the operator-feed notice and the optional push link for a new Owner approval request (security model SM-5). Carries no decision route; makes no transition decision. |
| HostReleaseDriftWatchdog | !PD | report | Authority host |
| CompletionPendingWatchdog | !PD | report | Authority host. AGT-4790: raises one operator-feed alarm and one card timeline event per run attempt whose completion stays pending longer than `Runner:CompletionPendingThresholdMinutes` (30). Settles nothing; no lane move. |
| RuntimeCompatibilityStartupCheck | !PD, once at startup | report | Authority host. Warns and raises one operator advisory when `RuntimeCompatibility:ArtifactRoot` cannot serve integration publication (AGT-4758); no lane transition. |
| ReviewCapabilityBlockerService | always | report | Projects aged capability blockers from queued review attempts in local authority mode. Queue replacement is an operator action. |
| AutoReviewQueueStagnationWatchdog | !PD | report | Authority host |
| AutoReviewStrandingWatchdog | !PD | decide, switched | Per-card ownerless Auto Review recovery reads the `ReviewReport` transition profile, runs in both Monolith and Engine modes, and applies `AutoReviewStrandingPolicy`. Starts the missing step, re-enters the batch gate, routes a passed review that ran its own build and tests to per-task integration or a re-planned review (AGT-3740), or escalates with a stall-intervention receipt that names the active mode. While the engine owns Auto Review, a report card's missing step is the report review of `EngineReportReviewService`, and report cards stranded before AGT-3797 take it once per run attempt. In Engine mode the per-task route reads and reports the engine's integration state and asks the engine once per lane visit through `EngineDeliveryIntegrationPolicy` (AGT-3883). |
| AdaptiveReviewParallelismAdvisor | !PD | report | Authority host (advisory) |
| CodingYieldAdvisor | !PD | report | Authority host (advisory) |
| ReviewInfrastructureRetryScheduler | !PD | apply-recover | Authority. Mints the successor attempt for a retry the review decision already scheduled. |
| CapacityTrialMonitor | always | report | Measures active backend runner capacity trials and records when the confirmed stop condition calls for an Owner restore. |
| CauseBreakerHostedService | !PD | decide, operator | AI Operator decider `cause-breaker` (`CauseBreakerClosePolicy`). Effect: `CauseBreakerService.ApplyCloseReceipt` releases the waiting cards. A green probe closes on the review report path. |
| SystemLoadThrottle | always | infra | Authority host |
| AutoTagCreationWorker | not Test | infra | Authority host |
| AutoTagBackfillQueue | not Test | infra | Authority host |
| TagMaintenanceWorker | !PD | infra | Authority host |
| HardHealthCheckHostedService | !PD | report | Authority host |
| SoftReasoningHostedService | !PD, off by default | report | Authority host |
| AutoInterventionHostedService | !PD, off by default | decide, local | Monolith until an engine occurrence can apply its advisory. |
| MetaCycleHostedService | !PD, off by default | decide, local | Monolith until an engine occurrence can apply its report. |
| OrchestratorPrepHostedService | !PD, off by default | decide, local | Monolith until an engine occurrence can apply its prep verdict. |
| ChatNoteHostedService | !PD | report | Authority host |
| PipelineHealthService | always | report | Authority host |
| PostMergeCoverageRefresher | !PD | report | Authority host. Once a minute reads the develop tip and the post-merge receipts and publishes whether a fast or balanced project lacks post-merge runs (AGT-3965); no lane move and no fallback. |
| ApiStallDetector | always | report | Every API host. Logs an `api-stall` warning when its own timer tick runs late (GC pause or starved thread pool); no lane transition (AGT-3369). |
| ApiLatencyMonitor | always | report | Evaluates Studio API request latency once a minute and appends an installation-wide warning on a sustained board-read or card-move crossing. No lane transition (AGT-4954). |
| ApiMemoryMonitor | always | report | Every API host. Reads the process memory against its limit every 15 s; at 70 % and 85 % logs an `api-memory-pressure` warning with the largest owners and appends one installation-wide `api_memory_pressure` operator-feed event; when the five-minute average allocation rate or gen2 frequency passes its limit (`ApiMemory:*`, 500 MiB/s, one gen2 per 30 s) logs `api-memory-churn` and appends one `api_memory_churn` event; every five minutes checks the bounded cache counters and raises one `api-memory-cache-without-effect` warning and `api_memory_cache_without_effect` event per cache that drops its values faster than it uses them; no lane transition (AGT-4744, AGT-4797, AGT-5414). |
| ApiHostDiskService | always | report | API host. Measures instance data and gate evidence mounts, reports disk pressure, and supplies claim admission; makes no lane transition decision. |
| PublishEnvironmentReconciliationService | always | infra | Authority host. Polls website deployment state and releases stopped hosting reservations; no lane transition. |
| IntegrationReleaseReconciler | !PD | infra | Authority host. Every 15 seconds creates the release of a gated integration branch tip and queues its automatic Staging run (AGT-3891); no lane transition. |
| StructureRegistryRefreshService | always | infra | Authority host. Refreshes cached registry metadata every six hours; no lane transition. |
| StructureSnapshotService | always | report | API host. Refreshes the cached structure projection every five seconds while a Structure view reads or subscribes, and publishes the changed nodes and links as `structureDelta`; reads host reports, never asks a host, and makes no lane transition (AGT-3954). |
| AuthorCheckProtectedWorkPublisher | always, idle outside the pilot | report | Reports active and waiting SSH bridge demand to the Task Server for author-check admission. |
| RemoteGateOrphanSweepService | always | infra | Authority host. Cancels unowned SSH gate runs from prior Studio process instances and clears their durable records once the remote run directory is gone. |
| WorkspaceArtifactPushWorker | !PD | infra | Authority host. Pushes nothing into the TaskRepository while `TaskArtifacts:Source = task-server` (AGT-3320). |
| WorkspaceRepositoryMaintenanceWorker | !PD | infra | Authority host |
| WorkspaceEvidenceWorker | !PD | infra | Authority host. Commits nothing while `TaskArtifacts:Source = task-server`; the Task Server export job writes the workspace repository (AGT-3320). |
| DesignReviewDecisions | !PD, once at startup | infra | Records the first startup timestamp for the Design Shadow rollout. |
| ReviewDecisionOrchestrator | loop | decide, switched | Remote coding completion, review report and gate result follow their profiles (`CodingCompletion`, `ReviewReport`, `GateResult`). The local legacy review loop (`ProcessDoneAsync`, `ProcessNoOpAsync`) retires with local execution (D16, I11). |
| AutoReviewPostProcessingWorker | loop | decide, switched | Same as ReviewDecisionOrchestrator: it decides through `ReviewDecisionOrchestrator.ProcessCardAsync`. |
| AutoReviewPostProcessingRecoveryService | loop | apply-recover | Authority |
| PostWorkSubjectReconcilerService | loop | apply-recover | Authority. Idle while `PostWork:Mode` is `off`; reports lane facts for DP-S8 post-work subjects and hands accepted host reports to the worker. |
| RemoteReviewEvidenceProjectionWorker | loop | apply-recover | Authority |
| RemoteReviewSettlementReconciler | loop | apply-recover | Authority |
| RunTimeRecorder | always | report | API host. Computes one run-time breakdown per coding completion, accepted review settlement and recorded integration-check step from a bounded channel and appends it to the local run-time store; reads a CLI log once per attempt and makes no lane transition (AGT-4740). |
| ImprovementLossRecorder | not public demo | report | API host. Stores the daily list "where the time goes" once per project from the cycle-time report, the stored run-time breakdowns and the card timelines, from 04:00 workspace time, then closes the improvement checks of cards whose week after the deploy is measured (AGT-5422): it writes the result and one timeline event, and moves no card; starts no session ([improvements](../../operations/improvements.md), AGT-5421). |
| ReviewPackageFormationHostedService | loop | report | AGT-3400 S4. Forms shadow review packages for projects with `review.package: shadow` through `ReviewPackageFormationPolicy` (via `MonolithTransitionAdapter`) and logs each formation decision. No lane move, verdict or settlement; the per-card review is unchanged. |
| BatchGatePilotHostedService | loop | decide, switched | `GateResult` profile for every batch gate outcome, releases and red per-task gates (`HoldForEngineBatchDecision`, AGT-3234). A per-task gate whose budget ran out in the machine gate queue is requeued through `GateQueueStallPolicy` (AGT-3219). Batch forming, closing and the advisor move with AGT-3055. |
| IntakeHostedService | !PD, per project | decide, operator | AI Operator decider `intake-routing` (`IntakeRoutingPolicy`): an already-done card goes to a person in Human Review. Effect: `IntakeRoutingEffect`. |
| CardShortVersionWorker | !PD | report | Reads open cards, refreshes the reader text from summary evidence and respects manual edits. Writes the short brief of open cards, and of a finished card when a person opens its Brief tab. A failed call ends the round and lengthens the pause from 2 to at most 60 minutes. |
| BriefCheckService | !PD, `BriefCheck:Enabled` | decide, operator | AI Operator decider `brief-check-routing` (`BriefCheckRoutingPolicy`, AGT-4727): a brief check with findings returns its card from Ready to Preparation; a pass or a failed check leaves it claimable. Runs one model call per pending check. Effect: `BriefCheckRoutingEffect`. |
| GitInventoryRefreshHostedService | !PD | infra | Authority host |
| ServerCheckoutFollower | !PD | infra | Networked authority host. Follows the published project branch and supplies checkout warnings. |
| SettingEffectRetry | !PD | apply-recover | Retries outstanding runtime actions saved with published project settings. |
| ProjectRepositoryVisibilitySync | always | infra | Authority host. Copies project visibility settings to registered Task Server repositories. |
| ServerReadinessMonitor | always | report | Authority host. Computes the server readiness report (AGT-3412) after start, every five minutes and on recheck; no lane move. |
| QualityStudioRegistrationReconciler | always | infra | Authority host. Retries Quality Studio repository registration and archives mappings for archived projects. |
| DispatchForecastService | always | infra | Authority host; model-free forecasts, dated co-change indexes and delivery accuracy, registered by AddDispatch |
| DispatchLeaseScheduler | always | decide, operator | AI Operator decider `dispatch-lease` (`DispatchLeasePolicy`); collects project wave, shadow and same-card guard facts, applies fenced lease receipts and publishes recoverable T1 guard notices, registered by AddDispatch |
| GitStateIndexService | !PD | infra | Authority host |
| GitMaintenanceService | !PD | infra | Authority host. Checks object counts and runs threshold-based garbage collection for local repositories. |
| GitBranchRetentionHostedService | !PD | infra | Authority host |
| CompletedPushWorker | !PD | infra | Authority host |
| CompletedPushBackstopHostedService | !PD | apply-recover | Authority |
| AcceptedIntegrationWorker | !PD | apply-recover | Authority |
| IntegrationPushWorker | !PD | infra | Authority host |
| InterruptedIntegrationGateRecoveryHostedService | !PD | apply-recover | Authority |
| AcceptedIntegrationBackstopHostedService | !PD | apply-recover | Authority |
| IntegrationPushBackstopHostedService | !PD | apply-recover | Authority |
| AcceptanceRailHostedService | !PD | decide, operator | AI Operator decider `acceptance-rail` (`AcceptanceRailDecisionPolicy`). Effect: `AcceptanceRailHostedService` accepts, requeues, replays, escalates or records a held bounce (A0). |
| AcceptanceCandidateObserver | !PD | report | Projects acceptance candidates and claim cutoffs through the scoped operator decision feed. |
| FleetOperatorSubscriber | !PD | report | Reconciles scoped decision evidence and writes shadow cases for an activated fleet operator. |
| SteeringCaseSubscriber | !PD | apply-recover | GP-D8 B. Every five minutes, maps Fleet operator cases and Reliability engineer reports to gate-stage and verification receipts for an Owner-activated Steering team member. It creates or continues one card per condition through the ordinary task APIs, as `SteeringCardPolicy` decides through `MonolithTransitionAdapter`, and reconciles interrupted effects by condition key and operation ID. GP-D9 B (AGT-4717): the same pass pins experiment receipts for integrated cards, measures adjacent seven-day windows as `SteeringOutcomePolicy` decides and requests one revert card as `SteeringRevertPolicy` decides. It makes no per-run decision. |
| PeoplePartnerWorker | !PD | report | Scans workspace and project teams for coverage gaps on the People partner rhythm, holds the monthly review of each active member with its proposals (AGT-4984) and marks interrupted trial reservations on startup. |
| RoundSpeechWorker | !PD | infra | Prepares the sound of the newest morning round of every project with "Read the morning round aloud" on, one request to Google at a time, and deletes sounds no round needs (AGT-5606, [contract](../contracts/filesystem.md#speech-agt-5606)). Runs at start, after a stored text and every ten minutes. No lane move. |
| DailyUpdateWorker | !PD | infra | Looks every minute whether the daily update is due, writes its episodes once per local day from facts Studio has, and speaks the chapters of the newest day while every project in it has "Daily update to listen to" on (AGT-5594, [contract](../contracts/filesystem.md#daily-update-agt-5594)). No lane move. |
| BenchLimitWorker | !PD | apply-recover | Observes benchmark run limits using project usage and elapsed time, persists stop intent and applies or retries the existing operator park and project pause effects. |
| DesignWalkWorker | !PD, develop checkout and artifact root configured | infra | Captures the pinned Design walk using Playwright from Friday 06:30 in installation time and publishes one complete evidence folder per Friday. |
| PageSpeedWorker | !PD | infra | Every minute, looks for a successful deploy of Studio without a measurement and measures the main pages once in a browser with GET requests only (AGT-5639, [page speed](../../operations/page-speed.md)). Needs the Design walk's develop checkout and `PageSpeed:StudioUrl`. A failure becomes the reason in the table; no deploy effect, no lane move. |
| OrganisationWorker | !PD | report | Hourly; writes the monthly Organisation department assessment of each team that includes one into the team archive and as its department report (AGT-4965). Model-free. |
| ChangeEffectWorker | !PD | report | Hourly; measures the figures before and after every watched change whose window is still open and keeps windows, overlaps and outcome on the change record (AGT-4978). A closed window is never measured again. Model-free. |
| ChroniclerWorker | !PD | report | Every five minutes, proposes one milestone per new release, approved concept or reached goal of a project with an active Chronicler and asks its team through `TeamDecisionCoordinator` to confirm it; a team decision is applied as the milestone's confirmation or rejection (AGT-5025, [chronicler](../contracts/chronicler.md)). No lane move. |
| TeamMemberNotesWorker | !PD | apply-recover | Consolidates project team member notes and flushes the daily Git batch through the managed repository writer. |
| TeamMemberRoleUpdateWorker | !PD | apply-recover | Moves live team members to a newer role revision that changes only knowledge, once at each start, and retries a team it could not read or save (AGT-5654, [activation store](../domains/tasks.md#team-member-catalogue-and-workspace-activation-pt-1)). No lane move. |
| TeamMemberRunNowWorker | !PD | apply-recover | Plans stored Run now requests with one team member pass per workspace, eight seconds after the first request and after a restart (AGT-5409, [Run now contract](../../persona-team/index.html#api-contract)). No lane move. |
| MorningRoundService | !PD | infra | Does nothing while Studio runs. At shutdown it waits up to five seconds for the board values of a round that just ended and cancels a write that takes longer (AGT-5656, [contract](../contracts/filesystem.md)). Registered before the watcher, so it stops after every service that ends a round. No lane move. |
| MorningRoundWorker | !PD | apply-recover | Every 30 seconds and at once after a person starts a run, starts the morning round that is due, plans the sessions of its members and ends the ones no host took (AGT-5544, [runs of the morning round](../contracts/filesystem.md#runs-of-the-morning-round-agt-5544)). A project without the setting is skipped. No lane move. |
| StudioProjectDataWorker | !PD | apply-recover | Copies each project's legacy goals and rules into the Studio data repository with an immutable receipt and removes the copied files through the managed repository writer (AGT-4983). |
| GateEnvironmentRetryHostedService | !PD | decide, operator | AI Operator decider `gate-environment-retry` (`GateEnvironmentRetryPolicy`). Effect: `GateEnvironmentRetryService` replays or parks. The operator's Retry integration intent is validated, not decided. |
| OperatorSweepHostedService | !PD | decide, switched | `OperatorSweep` profile (`OperatorSweepPolicy`). Effect: `MonolithOrchestrationApplier` with `OperatorSweepActions`. |
| WatcherHostedService | !PD, off by default | report | Authority host (drafts proposals, no lane move) |
| InstallationAssignmentRunner | !PD, provider credential required for claims | apply-recover | Executes Owner-confirmed research within the durable assignment claim and publishes the bounded report through the Human Review evidence path. |
| OperatorDecisionPublisher | !PD | decide, operator | AI Operator decider `green-deploy-release` (`GreenDeployReleasePolicy`, AGT-5469): each sweep first runs `GreenDeployReleases`, which releases a finished card whose delivery runs in production with a green full check, where the Owner switched it on. Effect: `GreenDeployReleaseEffect`. The publisher itself decides nothing: it publishes existing facts (lanes, decision cards, watcher stall cases, batch gate, pending-push age alert, quota) as the operator decision stream (OP-2); reads the published task index generation only, so a sweep never refreshes the index or starts a scan. Only the release evidence asks git, once for each delivery and production commit; no lane move. |
| ProjectBriefWorker | !PD, idle with a separate Task Server | report | Authority host (AGT-5589). Every five minutes measures Build, Release and Run of each project from cards, deployments and health samples, and stores one value per number and day for `GET /api/operator/projects/brief`. No lane transition. |
| DailyUseWorker | !PD | report | Summarises completed UTC days from stored machine and run measurements at startup and after midnight. Checks late runs every 15 minutes. |
| ServerHistoryWorker | !PD, idle with a separate Task Server | report | Authority host (AGT-5591). Every five minutes stores processor, memory and disk of each machine per day for `GET /api/operator/servers/brief`, from reports the server already holds. No lane transition. |
| OperatorPushService | !PD, off with `Push:Enabled=false` | report | Authority host (AGT-5446). Every 60 seconds sends new questions and stuck cards of a person's attention list to the phones they registered; does nothing without a phone. It answers no question; no lane move. |
| EnvironmentHealthWorker | !PD, not Test | report | Authority host (IP-14 environment health checks; opens incident and certificate cards in Backlog and comments on them, no lane move) |
| StallInterventionHostedService | !PD | decide, operator | AI Operator decider `stall-intervention` (`StallInterventionPolicy`, AGT-3207) on the AGT-3206 stall cases and due follow-up checks. Effect: `StallInterventionEffect` lowers or restores coding admission, restarts an allowlisted service through the Operations Server, reroutes a provider, reconciles the batch gate queue or pins the last delivery; it records A2 proposals and escalations. `StallIntervention:Mode` `observe` (default, "would do" receipts only), `act` or `off`; per-action switches. Held decisions are evaluated in process and never submitted. |
| HostedVolumeBackupWorker | !PD, not Test | infra | Authority host (IP-D5 daily declared-volume backups through the host adapter; no lane decision) |
| BackupHostedService | not Test | infra | Authority host (AGT-3574 scheduled encrypted installation backups, retention, restore verification and off-host copy; no lane decision) |
| CardPreviewSweep | !PD, not Test | infra | Authority host. Reconciles green deliveries, integration and expiry into fenced preview deploy and removal jobs; it does not move cards. |
| QuickChangeWorker | !PD, not Test | infra | Authority host (AGT-5565, AGT-5566, AGT-5567, AGT-5568, AGT-5570, AGT-5571). Checks each delivered card with a quick mark once, replays its change onto the live commit and stores a prepared or refused record. While five changes are open for the target it stores a waiting record, and starts the oldest one when a place is free. Then runs the one short check of each prepared record on a gate host and stores its result. Puts a green change live in Beta or Master through the deploy queue, except in the Master of Studio itself, watches review, integration and tests of its card, and queues the rollback after a red result. For the Master of Studio itself it stores why a green change waits, and marks a red one that the program studio-quick then takes back. Notes when a healthy Staging release contains a change of the Master. It does not move cards. |
| BetaReleaseWorker | !PD, not Test | infra | Authority host (AGT-5572). Once a minute, reads the live Beta version of each project with a Beta and a Master. Asks the release manager once per ready version through the team decision coordinator, writes the audit entry of the answer, and approves the Production deploy after `release`. It does not move cards. |
| InstanceDeployWorker | !PD, not Test | infra | Authority host (AGT-3879). Records the running version as the live instance release on first start and refreshes the git-derived instance deploy facts; it does not move cards. |
| StudioReleasesWorker | !PD, not Test | infra | Authority host (AGT-4055). Refreshes the Studio release read model and remembers running revisions absent from deploy reports; no card, deploy or lane transition. |
| ProductStateWorker | !PD, not Test | infra | Authority host (AGT-4785). Refreshes the product-state facts (deploy releases, environments, card badges and the commit-keyed path history of the integration branch) of the projects someone asked about, so `GET /api/product-state` starts no Git; no card, deploy or lane transition. |
| DeploymentInterventionWorker | !PD, not Test | infra | Authority host. Runs deployment intervention timeout reconciliation each minute; it does not move task lanes. |
| OrphanReaperHostedService | !PD | infra | Authority host |
| CleanContextRetentionHostedService | !PD | infra | Authority host |
| StaleProgressSweepHostedService | !PD | decide, operator | AI Operator decider `stale-progress` (`StaleProgressPolicy`). Effect: `StaleProgressArchiver`. Folders without `task.json` are not cards; removing or archiving them stays authority filesystem recovery. |
| RunLivenessMonitorHostedService | !PD | decide, operator | AI Operator decider `run-liveness` (`RunLivenessPolicy`). Effect: `RunLivenessMonitor`. The boot adoption scan submits the same facts. |
| SteerTimeoutMonitorHostedService | !PD | decide, operator | AI Operator decider `steer-timeout` (`SteerTimeoutPolicy`). Effect: `SteerTimeoutMonitor`. |
| ParkedCardRecallSweepHostedService | always | decide, operator | AI Operator decider `parked-review-recall`. The authority rechecks proof and applies the fenced review retry through `ParkedCardRecallSweep`. |
| DocumentDecisionAcceptance | !PD, not Test | infra | Replays linked Accepted card evidence into document decisions. |
| GoalPageReconciler | !PD, not Test | apply-recover | Every five minutes, moves the page of an Outcome whose goal move committed but whose page move failed or was interrupted ([Archive and return](../../operations/goals.md#archive-and-return)). No lane move. |
| WikiCacheWarmupService | always | infra | Authority host |
| WikiPublicationSyncService | always | infra | Authority host |
| CliVersionMonitorHostedService | not Test | infra | Authority host |
| TaskWatcherService | always | infra | Authority host |
| TaskRunnerService | !PD | decide, local | Monolith: local execution (`RunOutcomePolicy`). Claimable work runs on runner hosts (D16 A); the local runner retires with I11. |
| SourceWatcher | always | infra | Authority host |
| TelemetryWriter | always | infra | Authority host. Single writer of the OTLP telemetry store (IP-15): drains the intake queue, masks, stores, applies retention and the minute-bucket cap; no lane move. |

## Decisions outside hosted services

| Handler | Class | Owner after AGT-3060 |
|---|---|---|
| `POST /api/runner/completion`: run ended without a terminal outcome | decide, operator | AI Operator decider `timeout-salvage` (`RunTimeoutSalvageContinuationPolicy`). Effect: `RunTimeoutSalvageEffect`. |
| `POST /api/runner/completion`: verified completion lane | decide, switched | `CodingCompletion` profile |
| `POST /api/runner/completion`: blocked, needs-input, provider rejection, claim-failure budget | decide, event | Residual in monolith (follow-up of AGT-3060; moves with the Task Server completion plane, I11). Not held: it applies the terminal outcome a runner host reports, and refusing it would lose the result. |
| `POST /api/runner/lease/release`: lost worker continuation | decide, event | Residual in monolith (follow-up of AGT-3060). The continuation is prepared before the lease is released, under the claim gate; it moves with the release plane (I11). Not held, for the same reason. |
| `POST /api/v1/reviews/attempts/{attemptId}/report` | decide, switched | `ReviewReport` profile |

## Verification

- `AiOperatorDecisionTests` covers every decider and autonomy class, the
  switch (the default decides in the monolith through the library, the
  `OperatorDecision` switch alone selects the engine), the per-decider
  occurrence store, and an end-to-end liveness case: with the engine stopped
  the card stays in `3-progress` with one pending occurrence; after the engine
  loop completes it, the card is in `2-ready`. The liveness receipt keeps a card
  that entered a visible waiting phase or gained remote lease history after its
  facts were submitted.
- `TaskBatchMoveTests` runs the delivery-chain reconciler on both switch
  positions: on `Monolith` it reopens and escalates in the same pass; on
  `Engine` it moves nothing while the engine is stopped and completes the same
  scenario once the engine decides.
- `OrchestrationEngineReadinessTests` covers the readiness window, the profiles
  that require it, the probe and the outage alert.
- `MonolithDecisionBoundaryTests` (Category=Guard) fails when a host forces a
  decision mode, when a registered hosted service is missing from this
  inventory, when a `decide` row is not `decide, operator` or
  `decide, switched` (or a new `decide, local`), when such a service does not
  reach `AiOperatorDecisionGateway` or `MonolithTransitionSwitch`, when an AI
  Operator decider calls a library rule around the switch, or when a new
  host-defined policy, rules or breaker class appears in a workflow feature
  folder.
