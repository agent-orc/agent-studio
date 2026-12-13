/**
 * Lane-action catalogue for the detail view's primary-action + overflow
 * cluster (rendered in <app-detail-header>, top-right of the panel).
 *
 * The footer bar that previously hosted these buttons (the bottom-of-detail
 * "Human Review v" trigger + popover) was removed; the catalogue itself is
 * the same — index 0 is the lane's primary action and binds to Enter, the
 * remaining entries surface in the ⋯ overflow menu. Keeping this as a plain
 * TS module (no component) means the detail-header can render the cluster
 * directly without rehydrating a separate Angular component.
 */

import { TaskState } from '../../../models/task.model';
import type { TaskDeliveryClaimAnswer, TaskInfo } from '../../../models/task.model';
import type { LandedState } from '../../../features/git';
import { LANE_PRESENTATIONS, laneName } from '../../../models/lane-presentation';
import { decisionMoveRefusal } from '../../../models/decision-card-presentation';

export type TriageActionIntent =
  | { kind: 'move'; targetState: string }
  | { kind: 'moveToTop' }
  | { kind: 'delete' }
  | { kind: 'start' }
  | { kind: 'stop' }
  | { kind: 'editPrompt' }
  | { kind: 'showActivity' }
  /** AGT-5029: mark the card to run alone in its project (`on`), or allow parallel runs again. */
  | { kind: 'exclusive'; on: boolean };

export interface TriageActionPayload {
  /** Stable id (e.g. 'mark-done') for testid + telemetry. */
  id: string;
  /** Display label, used by the parent for confirmation toasts. */
  label: string;
  intent: TriageActionIntent;
  reissueInstructions?: { findings: string[]; note: string };
  operatorOverride?: boolean;
  reason?: string;
}

export type TriageButtonVariant = 'primary' | 'secondary' | 'danger';

export interface TriageButton {
  id: string;
  label: string;
  variant: TriageButtonVariant;
  intent: TriageActionIntent;
}

const PROMOTE_TO_PREP: TriageButton          = { id: 'promote-prep',       label: 'Promote to Preparation',           variant: 'primary',   intent: { kind: 'move', targetState: TaskState.Preparation } };
const PROMOTE_TO_READY: TriageButton         = { id: 'promote-ready',      label: 'Promote to Ready',                 variant: 'primary',   intent: { kind: 'move', targetState: TaskState.Ready } };
const PROMOTE_TO_READY_SKIP_PREP: TriageButton = { id: 'promote-ready-skip', label: 'Promote to Ready (skip prep)',  variant: 'secondary', intent: { kind: 'move', targetState: TaskState.Ready } };
const FORCE_TO_READY: TriageButton           = { id: 'force-to-ready',     label: 'Force to Ready',                   variant: 'secondary', intent: { kind: 'move', targetState: TaskState.Ready } };
const SEND_TO_BACKLOG: TriageButton          = { id: 'send-to-backlog',    label: 'Send to Backlog',                  variant: 'secondary', intent: { kind: 'move', targetState: TaskState.Backlog } };
const SEND_TO_PREP: TriageButton             = { id: 'send-to-prep',       label: 'Send to Preparation',              variant: 'secondary', intent: { kind: 'move', targetState: TaskState.Preparation } };
// "Move toward Accepted / Archive" mirror "Send to Backlog": plain move
// actions surfaced in the overflow menu from (almost) every lane so the
// operator can park a card in 6-completed / 7-archive without opening the
// lane dropdown. overflowActionsFor() handles dedup + current-lane skip.
export const MOVE_TO_COMPLETED: TriageButton = { id: 'move-to-completed',   label: `Move to ${laneName(TaskState.Completed)}`, variant: 'secondary', intent: { kind: 'move', targetState: TaskState.Completed } };
export const MOVE_TO_ARCHIVE: TriageButton   = { id: 'move-to-archive',     label: 'Move to Archive',                  variant: 'secondary', intent: { kind: 'move', targetState: TaskState.Archive } };
export const EDIT_BUTTON: TriageButton       = { id: 'edit-prompt',        label: 'Edit prompt',                      variant: 'secondary', intent: { kind: 'editPrompt' } };
export const DELETE_BUTTON: TriageButton     = { id: 'delete',             label: 'Delete task',                      variant: 'danger',    intent: { kind: 'delete' } };

/**
 * Lane-specific button rows. Order matters: index 0 is the primary action
 * bound to Enter. Lanes that the user normally only observes
 * (`1a-orchestrator-prep`, `4-auto-review`) intentionally have no `primary`
 * entry — Enter is a no-op there to discourage rubber-stamp clicks.
 */
export const LANE_ACTIONS: Record<string, TriageButton[]> = {
  [TaskState.Backlog]: [
    PROMOTE_TO_PREP,
    PROMOTE_TO_READY_SKIP_PREP,
    EDIT_BUTTON,
    DELETE_BUTTON,
  ],
  [TaskState.Preparation]: [
    PROMOTE_TO_READY,
    SEND_TO_BACKLOG,
    EDIT_BUTTON,
  ],
  [TaskState.OrchestratorPrep]: [
    SEND_TO_BACKLOG,
    FORCE_TO_READY,
  ],
  [TaskState.Ready]: [
    { id: 'run-now',     label: 'Run now',      variant: 'primary',   intent: { kind: 'start' } },
    { id: 'move-to-top', label: 'Move to top',  variant: 'secondary', intent: { kind: 'moveToTop' } },
    SEND_TO_BACKLOG,
    EDIT_BUTTON,
  ],
  [TaskState.Progress]: [
    { id: 'stop-run',         label: 'Stop run',         variant: 'primary',   intent: { kind: 'stop' } },
    { id: 'view-live-output', label: 'View live output', variant: 'secondary', intent: { kind: 'showActivity' } },
  ],
  // 3b-code-not-complete: a task the runner parked after it exhausted its
  // auto-pickup retry budget without reaching review. The operator's natural
  // moves are to requeue it (after fixing context) or send it back for
  // preparation/triage.
  [TaskState.CodeNotComplete]: [
    { id: 'send-back-to-ready', label: 'Send back to Ready (re-do)', variant: 'primary',   intent: { kind: 'move', targetState: TaskState.Ready } },
    SEND_TO_PREP,
    SEND_TO_BACKLOG,
    EDIT_BUTTON,
  ],
  [TaskState.AutoReview]: [
    { id: 'force-accept', label: 'Force-accept (→ Review)', variant: 'secondary', intent: { kind: 'move', targetState: TaskState.HumanReview } },
    { id: 'reissue',      label: 'Reissue (→ Progress)',          variant: 'secondary', intent: { kind: 'move', targetState: TaskState.Progress } },
  ],
  [TaskState.HumanReview]: [
    // Acceptance only completes a delivery already proven integrated.
    { id: 'mark-done',          label: 'Accept',                        variant: 'primary',   intent: { kind: 'move', targetState: TaskState.Completed } },
    { id: 'send-back-to-ready', label: 'Send back to Ready (re-do)',                variant: 'secondary', intent: { kind: 'move', targetState: TaskState.Ready } },
    SEND_TO_BACKLOG,
  ],
  [TaskState.Escalated]: [
    { id: 'reissue-escalated',        label: 'Continue (reissue)',      variant: 'primary',   intent: { kind: 'move', targetState: TaskState.Ready } },
    { id: 'accept-escalated',         label: 'Accept with reason',      variant: 'secondary', intent: { kind: 'move', targetState: TaskState.Completed } },
    { id: 'manual-resolve-escalated', label: 'Resolve manually',        variant: 'secondary', intent: { kind: 'move', targetState: TaskState.HumanReview } },
    { id: 'discard-escalated',        label: 'Abort',                   variant: 'danger',    intent: { kind: 'move', targetState: TaskState.Archive } },
  ],
  [TaskState.Completed]: [
    // "Archive & Next" mirrors the review lanes' Complete-and-advance primary:
    // the move to 7-archive auto-advances the detail view to the next card in
    // 6-completed (TriageController.move → advanceToNextInLane). The "& Next"
    // wording makes the queue-sweep affordance explicit on the Completed lane.
    { id: 'archive', label: 'Archive & Next',      variant: 'primary',   intent: { kind: 'move', targetState: TaskState.Archive } },
    { id: 'reopen',  label: 'Re-open (→ Backlog)', variant: 'secondary', intent: { kind: 'move', targetState: TaskState.Backlog } },
  ],
  [TaskState.Archive]: [
    { id: 'restore', label: 'Restore (→ Backlog)', variant: 'primary', intent: { kind: 'move', targetState: TaskState.Backlog } },
  ],
};

/**
 * Lane display names, keyed by lane state. AGT-2715 collapsed the second
 * hand-maintained copy that lived here into the lane presentation catalogue;
 * the export stays because several triage call sites want a plain record.
 */
export const LANE_LABELS: Record<string, string> = Object.fromEntries(
  LANE_PRESENTATIONS.map((lane) => [lane.state, lane.name]),
);

/**
 * Lanes the orchestrator owns: a job lands here because the runner picked
 * it up (3-progress) or the auto-reviewer is judging it (4-auto-review),
 * never because an operator chose to park it there. They are therefore not
 * valid manual move targets — `overflowActionsFor` strips any move action
 * pointing at them so neither the context menu nor the (model-fed) studio
 * overflow offers them. The lane dropdowns drop them from their nav options
 * separately (they are navigation-only and these lanes are not pageable
 * targets either).
 */
export const ORCHESTRATOR_CONTROLLED_LANES: ReadonlySet<string> = new Set([
  TaskState.Progress,
  TaskState.AutoReview,
]);

/** Board context-menu destinations. Exception and failure lanes are produced by the runner. */
export const MANUAL_MOVE_LANES: readonly string[] = LANE_PRESENTATIONS
  .map((lane) => lane.state)
  .filter((state) => !ORCHESTRATOR_CONTROLLED_LANES.has(state)
    && state !== TaskState.OrchestratorPrep
    && state !== TaskState.FailedPickup
    && state !== TaskState.CodeNotComplete
    && state !== TaskState.Escalated);

/**
 * Lanes a card sits in before any run executed it: captured, prepared, or
 * queued, plus the pickup that never started. The virtual Ready intake
 * sub-lane is a Ready card.
 */
export const PRE_EXECUTION_LANES: ReadonlySet<string> = new Set([
  TaskState.Backlog,
  TaskState.Preparation,
  TaskState.OrchestratorPrep,
  TaskState.Ready,
  '2-ready-intake',
  TaskState.FailedPickup,
]);

/**
 * AGT-3588: a manual move from an unrun card into Human review or Accepted
 * would skip the run that produces the work to review or accept. The board
 * menu leaves those targets out; the detail view keeps the guarded paths
 * (acceptance override, Resolve manually) for the rare deliberate case.
 */
export function manualMoveSkipsExecution(currentState: string, targetState: string): boolean {
  return PRE_EXECUTION_LANES.has(currentState)
    && (targetState === TaskState.HumanReview || targetState === TaskState.Completed);
}

/**
 * AGT-2069 — whether accepting `info` should surface the spawn-contract warning
 * (the AGT-1915 trap guard). True only when a planning task is being accepted
 * into `6-completed` and its spawn contract is not satisfied: it has spawned no
 * follow-up cards AND carries no deliberate "no follow-up intended" declaration.
 *
 * Coding / research tasks are never gated. A planning card whose backend
 * `planningSpawn` projection is absent (older payload) is not gated either — the
 * warning fires only on a *known*-unsatisfied contract, never on a guess.
 */
export function needsPlanningAcceptWarning(info: TaskInfo, targetState: string): boolean {
  if (targetState !== TaskState.Completed) return false;
  if (info.mode !== 'planning') return false;
  const spawn = info.planningSpawn;
  if (!spawn) return false;
  return !spawn.contractSatisfied;
}

/**
 * AGT-2817 - what the archive guard knows about a card's delivery before it
 * decides whether to interrupt the operator.
 *
 * `unknown` is the state the guard used to collapse into "not integrated":
 * AGT-2706's delivery was contained in develop and in main, but its card
 * carried no integration projection, and the dialog reported that absence as a
 * pending integration. An absent answer is not a negative answer - it is a
 * question the guard has to ask before it speaks.
 */
export type ArchiveIntegrationVerdict =
  | 'integrated'
  | 'not-integrated'
  | 'nothing-to-integrate'
  | 'unknown';

/**
 * Reads the archive guard's verdict from the card's git-derived integration
 * projection. Pure: resolving `unknown` is the caller's job, because it needs
 * the per-card containment answer from the server.
 */
export function archiveIntegrationVerdict(info: TaskInfo): ArchiveIntegrationVerdict {
  switch (info.integration?.status) {
    // AGT-2849: an unpublished merge is still a merge, so the archive guard
    // has its answer here instead of falling through to `unknown` and asking
    // the server for a containment answer that says the same thing.
    case 'integrated': return 'integrated';
    case 'not-applicable': return 'nothing-to-integrate';
    case 'merged-locally':
    case 'no-branch': return 'not-integrated';
    case 'pending':
    case 'partial':
    case 'conflict-skipped': return 'not-integrated';
    default: return 'unknown';
  }
}

/**
 * The same verdict, read from the per-card containment answer the guard fetches
 * when the board projection carries none.
 */
export function deliveryClaimVerdict(
  answer: Pick<TaskDeliveryClaimAnswer, 'integrated' | 'containmentStatus'>,
): ArchiveIntegrationVerdict {
  if (answer.integrated) return 'integrated';
  if (answer.containmentStatus === 'not-applicable') return 'nothing-to-integrate';
  return answer.containmentStatus === 'unknown' ? 'unknown' : 'not-integrated';
}

/**
 * The archive guard's scope: leaving the Delivered lane for the Archive is the
 * only transition that changes what the card claims about its delivery. Every
 * other move is out of scope and never opens a dialog.
 */
export function isDeliveredArchiveMove(info: TaskInfo, targetState: string): boolean {
  return info.state === TaskState.Completed && targetState === TaskState.Archive;
}

export function laneActionsFor(state: string): TriageButton[] {
  return LANE_ACTIONS[state] ?? [];
}

/**
 * Integration failure codes whose remedy is server checkout setup, not another
 * coding attempt. Read from the structured failure, never from message text.
 */
const SERVER_CHECKOUT_FAILURE_CODES: ReadonlySet<string> = new Set([
  'server-checkout-missing',
  'repository-root-unavailable',
]);

export function isServerCheckoutFailure(code: string | null | undefined): boolean {
  return !!code && SERVER_CHECKOUT_FAILURE_CODES.has(code);
}

export function taskNeedsServerCheckout(info: TaskInfo): boolean {
  return isServerCheckoutFailure(info.integration?.failure?.code);
}

/** The checkout now exists, so Retry integration can merge the same delivery (AGT-3810). */
export function serverCheckoutReady(info: TaskInfo): boolean {
  return taskNeedsServerCheckout(info) && !!info.integration?.failure?.replayAvailable;
}

/** Lane primary for one task; drops Reissue while the server checkout is missing. */
export function primaryActionForTask(info: TaskInfo): TriageButton | null {
  const action = primaryActionFor(info.state);
  return action?.id === 'reissue-escalated' && taskNeedsServerCheckout(info) ? null : action;
}

export function laneLabelFor(state: string): string {
  return laneName(state);
}

/** Returns the lane's primary (index 0 with variant=primary) or null. */
export function primaryActionFor(state: string): TriageButton | null {
  const list = laneActionsFor(state);
  return list.length > 0 && list[0].variant === 'primary' ? list[0] : null;
}

/**
 * State-dependent presentation for the `5-human-review` acceptance primary.
 * Acceptance confirms the result already present on the target branch. A
 * pending delivery is labelled "Await integration" and held by the header.
 */
export interface MergeAcceptView {
  /** True once the work is on develop (or further); drives status + relabel. */
  landed: boolean;
  /** Resolved lifecycle position used for the wording. */
  landedState: LandedState;
  /** Effective primary-button label. */
  acceptLabel: string;
  /** Status-pill text; null when not landed (no pill is shown). */
  statusLabel: string | null;
  /** Status-pill hover text; null when not landed. */
  statusTooltip: string | null;
}

function shortMergeSha(sha: string | null | undefined): string | null {
  const t = sha?.trim();
  if (!t) return null;
  return t.length > 7 ? t.slice(0, 7) : t;
}

/**
 * Resolve how the human-review acceptance primary should read for `info`. The
 * computed integration field is the only proof that attributed commits are
 * present on the target branch. The optional live landed-state hint may refine
 * an integrated result to released-to-main, but cannot prove integration.
 */
export function mergeAcceptViewFor(
  info: TaskInfo,
  landedStateHint: LandedState | null = null,
): MergeAcceptView {
  if (!acceptanceRequiresIntegration(info)) {
    return {
      landed: false,
      landedState: 'on-branch-only',
      acceptLabel: 'Accept',
      statusLabel: null,
      statusTooltip: `Accept moves the card to ${laneName(TaskState.Completed)}.`,
    };
  }
  // Match the card merge-signal contract: only an attributed task commit is a
  // mergeable deliverable. A branch/base without one is a planning, docs,
  // results-only, or no-op outcome, even when its base is in the git graph.
  const hasTaskCommits = (info.commits?.length ?? 0) > 0 || !!info.commit;
  const mergeSha = shortMergeSha(info.integration?.sha);
  // Only the published target branch proves that acceptance can proceed.
  const landed = info.integration?.status === 'integrated';

  if (!hasTaskCommits || info.integration?.status === 'not-applicable') {
    return {
      landed,
      landedState: 'on-branch-only',
      acceptLabel: landed || info.integration?.status === 'not-applicable'
        ? 'Accept' : 'Await integration',
      statusLabel: null,
      statusTooltip: info.integration?.status === 'not-applicable'
        ? `This delivery needs no integration. Accept moves the card to ${laneName(TaskState.Completed)}.`
        : null,
    };
  }

  if (!landed) {
    return {
      landed: false,
      landedState: 'on-branch-only',
      acceptLabel: 'Await integration',
      statusLabel: null,
      statusTooltip: null,
    };
  }

  let landedState: LandedState = landedStateHint ?? (landed ? 'merged-to-develop' : 'on-branch-only');
  if (landedState === 'on-branch-only' && landed) landedState = 'merged-to-develop';

  if (landedState === 'released-to-main') {
    return {
      landed: true,
      landedState,
      acceptLabel: 'Accept',
      statusLabel: 'Released to main',
      statusTooltip:
        `This task's work is already released to main. Accept moves the card to ${laneName(TaskState.Completed)}; no merge is triggered.`,
    };
  }

  return {
    landed: true,
    landedState: 'merged-to-develop',
    acceptLabel: 'Accept',
    statusLabel: mergeSha ? `Merged to develop @${mergeSha}` : 'Merged to develop',
    statusTooltip: mergeSha
      ? `This task's work is already merged into develop at ${mergeSha}. Accept moves the card to ${laneName(TaskState.Completed)}; no merge is triggered.`
      : `This task's work is already merged into develop. Accept moves the card to ${laneName(TaskState.Completed)}; no merge is triggered.`,
  };
}

/** Concept and explicitly branch-free cards can be accepted without delivery integration. */
export function acceptanceRequiresIntegration(info: TaskInfo): boolean {
  return info.mode !== 'concept' && info.requiresIntegration !== false;
}

/** Owner-facing reason while the Human Review action is held. */
export function acceptanceHoldReason(info: TaskInfo): string {
  const integration = info.integration;
  if (!integration) return 'Checking whether this delivery needs integration.';
  if (integration.reachUnavailable) return 'Waiting for the delivery check to finish.';
  const branch = integration.integrationBranch || 'develop';
  return `Waiting for the delivery to reach ${branch}.`;
}

/**
 * AGT-2795: why the decision lane guard would refuse this triage move for
 * `job`, or null. Shared by the detail header and the studio tab strip so
 * both disable the control with the backend's reason instead of a 4xx.
 */
export function triageDecisionRefusal(job: TaskInfo, button: TriageButton | null): string | null {
  if (!button || button.intent.kind !== 'move') return null;
  return decisionMoveRefusal(job, button.intent.targetState);
}

/** Menu row fields for a triage button the decision guard refuses. */
export function triageDecisionRowState(job: TaskInfo, button: TriageButton): { disabled?: true; tooltip?: string } {
  const refusal = triageDecisionRefusal(job, button);
  return refusal ? { disabled: true, tooltip: refusal } : {};
}

/**
 * Returns the overflow actions for a lane — everything that is not the
 * primary action, plus Edit and Delete as guaranteed safety nets if the
 * lane catalogue did not already list them.
 */
export function overflowActionsFor(state: string): TriageButton[] {
  const list = laneActionsFor(state);
  const rest = (primaryActionFor(state) ? list.slice(1) : list.slice()).filter(
    b => b.intent.kind !== 'move' || !ORCHESTRATOR_CONTROLLED_LANES.has(b.intent.targetState),
  );

  // Edit / Delete form the trailing "safety net" cluster. Hold any that the
  // lane already lists aside so the Move entries land before them — otherwise
  // a lane like 2-ready (which lists Edit in its catalogue) would render
  // Edit *between* Send to Backlog and the Move entries.
  const isTail = (b: TriageButton) => b.id === EDIT_BUTTON.id || b.id === DELETE_BUTTON.id;
  const body = rest.filter(b => !isTail(b));
  const tail = rest.filter(isTail);

  // "Move to Delivered" / "Move to Archive" are guaranteed move actions,
  // added before the Edit/Delete cluster. Skip the target that equals the
  // current lane (a no-op) and any target a lane-specific action already
  // covers, so e.g. 5-human-review's "Merge into Develop" primary or
  // 6-completed's "Archive" primary is not duplicated.
  const laneTargets = new Set(
    list
      .map(b => (b.intent.kind === 'move' ? b.intent.targetState : null))
      .filter((s): s is string => s !== null),
  );
  if (state !== TaskState.Completed && !laneTargets.has(TaskState.Completed)) body.push(MOVE_TO_COMPLETED);
  if (state !== TaskState.Archive && !laneTargets.has(TaskState.Archive)) body.push(MOVE_TO_ARCHIVE);

  const items = [...body, ...tail];
  if (!items.some(i => i.id === EDIT_BUTTON.id)) items.push(EDIT_BUTTON);
  if (!items.some(i => i.id === DELETE_BUTTON.id)) items.push(DELETE_BUTTON);
  return items;
}
