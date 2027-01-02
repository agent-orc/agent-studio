/**
 * Frontend mirror of the backend per-task event ledger (`logs/timeline.jsonl`,
 * ADR-0049 / ASS-566). One row per event in a task's lifetime: prompt
 * creation, agent runs, pipeline steps, and the orchestrator's
 * completion-loop verdicts (accept / reopen / escalate). Served by
 * `GET /api/tasks/{id}/timeline` and rendered by the Timeline tab + the
 * Overview attempt-cycle indicator.
 *
 * The wire shape is camelCase (the backend serializes with a camelCase
 * naming policy); keep this interface in sync with
 * `src/AgentTaskboard.Shared/Models/TimelineEvent.cs`.
 */
export interface TaskTimelineEvent {
  ts: string;
  kind: string;
  /** 'agent' | 'orchestrator' | 'quality-loop' | 'system' | 'human:<email>'. */
  actor: string;
  runId?: string | null;
  payloadRef?: string | null;
  summary: string;
  details?: Record<string, string> | null;
}

/**
 * The closed set of timeline event kinds. Mirrors
 * `TimelineEventKinds` on the backend. Used so the FE matches on the
 * stable wire string rather than scattering literals.
 */
export const TIMELINE_KIND = {
  promptCreated: 'prompt_created',
  agentRunStarted: 'agent_run_started',
  quotaFallbackActivated: 'quota_fallback_activated',
  quotaAdmissionDecision: 'quota_admission_decision',
  loadThrottleDecision: 'load_throttle_decision',
  runnerSlotAdmission: 'runner_slot_admission',
  runContinuedAfterRestart: 'run_continued_after_restart',
  runLostAcrossRestart: 'run_lost_across_restart',
  integrationLease: 'integration_lease',
  agentRunFinished: 'agent_run_finished',
  preStepStarted: 'pre_step_started',
  preStepFinished: 'pre_step_finished',
  postStepStarted: 'post_step_started',
  postStepFinished: 'post_step_finished',
  orchestratorEscalated: 'orchestrator_escalated',
  orchestratorSteered: 'orchestrator_steered',
  steerTimeoutResolved: 'steer_timeout_resolved',
  orchestratorVerdictAccepted: 'orchestrator_verdict_accepted',
  qualityLoopReopened: 'quality_loop_reopened',
  humanReviewDecided: 'human_review_decided',
  operatorRequeued: 'operator_requeued',
  postAcceptanceReviewReportRecorded: 'post_acceptance_review_report_recorded',
  taskReleased: 'task_released',
  laneChanged: 'lane_changed',
  ownerMoveRefused: 'owner_move_refused',
  mergedIn: 'merged_in',
  readOnlyContainmentViolation: 'read_only_containment_violation',
  executionContext: 'execution_context',
  taskSpawned: 'task_spawned',
  externalCompletion: 'external_completion',
  deliveryUnverified: 'delivery_unverified',
  integrationPendingWarning: 'integration_pending_warning',
  integrationRecoveryQueued: 'integration_recovery_queued',
  mergeStopped: 'merge_stopped',
  mergeRoundStartedWithOpenDependency: 'merge_round_started_with_open_dependency',
  integrationWithdrawn: 'integration_withdrawn',
  followUpConsumed: 'follow_up_consumed',
  followUpSuperseded: 'follow_up_superseded',
  steeringFeedback: 'steering_feedback',
  continuationBaseRecorded: 'continuation_base_recorded',
  briefChanged: 'brief_changed',
  routeChanged: 'route_changed',
  distributionMove: 'distribution_move',
  completionContentRefused: 'completion_content_refused',
  completionContentOverridden: 'completion_content_overridden',
  contentReviewRequested: 'content_review_requested',
  briefCheckPassed: 'brief_check_passed',
  briefCheckFindings: 'brief_check_findings',
  briefCheckUnavailable: 'brief_check_unavailable',
  briefCheckReleased: 'brief_check_released',
  briefCheckSkipped: 'brief_check_skipped',
} as const;
