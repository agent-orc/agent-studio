import { Injectable, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { TaskInfo, TaskState, type TaskDeliveryClaimAnswer } from '../../../models/task.model';
import { TaskService } from '../../../services/task.service';
import { ErrorDialogService } from '../../../services/error-dialog.service';
import { NotificationService } from '@studio/ui/services/notification.service';
import { ConfirmDialogService } from '@studio/ui/services/confirm-dialog.service';
import { UndoController } from '../../../services/undo.service';
import { confirmTaskDelete } from '../../../services/task-delete-confirm.util';
import { describeMoveRefusal } from '../../../models/lane-move-guard';
import { ArchiveAnywayActions } from '../../../services/archive-anyway-actions.service';
import { TaskDetailPrefetchService } from './task-detail-prefetch.service';
import { TaskSelectionService } from './task-selection.service';
import { LanePagerService, LANE_LABELS } from './lane-pager.service';
import { AcceptanceRefusalStore, acceptanceRefusalOverridable, acceptanceRefusalSentence, contentRefusalOverrideAllowed, serverAcceptanceRefusal } from './acceptance-refusal.model';
import { AcceptanceRefusalActions } from './acceptance-refusal-actions.service';
import { AcceptanceReadinessStore } from '../../acceptance-readiness';
import { StudioTabStateService } from '../../../core/navigation/studio-tab-state.service';
import {
  archiveIntegrationVerdict,
  deliveryClaimVerdict,
  isDeliveredArchiveMove,
  laneLabelFor,
  needsPlanningAcceptWarning,
} from './triage-actions.model';

/**
 * The banner above a card whose move was refused. `overridable` marks a
 * content refusal the banner resolves itself, with the written-reason
 * override and a review against the current brief (AGT-3873).
 */
export interface TaskMoveRefusal {
  taskKey: string;
  message: string;
  overridable?: boolean;
}

/**
 * Cycle 10c job-detail-feature controller: orchestrates the triage
 * panel's move / move-to-top / delete / start actions, the j/k peer
 * navigation, and the auto-advance-after-mutation flow that walks the
 * user to the next job in the same lane.
 *
 * Bridges to the shell's `TaskDetailComponent` ViewChild (where
 * `triageActing` lives) via a tiny callback the shell registers in
 * `ngAfterViewInit`. Avoids a hard dependency on the component class
 * here — the controller is a pure state-machine + TaskService caller.
 *
 * The auto-advance EFFECT stays in the shell because it needs to
 * read `jobDetailRef.triageActingId()` reactively; the effect calls
 * `advanceToNextInLane` here when the conditions match.
 */
@Injectable({ providedIn: 'root' })
export class TriageController {
  private readonly jobService = inject(TaskService);
  private readonly errorDialog = inject(ErrorDialogService);
  private readonly notifications = inject(NotificationService);
  private readonly confirmDialog = inject(ConfirmDialogService);
  private readonly jobSelection = inject(TaskSelectionService);
  private readonly lanePager = inject(LanePagerService);
  private readonly prefetch = inject(TaskDetailPrefetchService);
  private readonly undo = inject(UndoController);
  private readonly acceptanceRefusals = inject(AcceptanceRefusalStore);
  private readonly acceptanceReadiness = inject(AcceptanceReadinessStore);
  private readonly studioTabs = inject(StudioTabStateService);
  private readonly refusalActions = inject(AcceptanceRefusalActions);
  private readonly archiveAnyway = inject(ArchiveAnywayActions);
  readonly phone = this.refusalActions.phone;
  readonly moveRefusal = signal<TaskMoveRefusal | null>(null);

  /**
   * Invoked at every triage decision so the TaskDetailComponent's
   * "acting" highlight clears even when the move/delete fails. The
   * shell registers this callback once in `ngAfterViewInit`.
   */
  private clearActingCallback: ((taskKey: string) => void) | null = null;

  setClearActingCallback(fn: ((taskKey: string) => void) | null): void {
    this.clearActingCallback = fn;
  }

  private clearActing(taskKey: string): void {
    this.clearActingCallback?.(taskKey);
  }

  // ---------- lane-action triage actions ----------

  /**
   * Lane-specific move from the triage panel. Optimistic-everything:
   *
   *   1. Mark the click for the `accept-to-next-task` performance
   *      interval (paired with `markNextTaskRendered` on the selection
   *      service when the new panel paints).
   *   2. Repaint the board's lane immediately
   *      (`applyOptimisticMove`).
   *   3. Navigate to the next peer **before** the POST has returned
   *      (`advanceAfterMutation` paints the prefetched core
   *      synchronously; falls back to the live lane peers).
   *   4. Fire the move POST in parallel. On 5xx / 4xx the optimistic
   *      reorder + the panel navigation both revert, an error toast
   *      surfaces, and the user lands back on the original job.
   *
   * The previous shape did 1 then 2 then awaited the POST before step
   * 3, so the user paid both the move POST + the next-task GET in
   * series. With the lane-pager prefetch already warming the next
   * peer's core, step 3 is now a synchronous signal flip.
   */
  /**
   * Lane-specific move. AGT-2069: accepting a planning task (move to
   * 6-completed) first passes through the spawn-contract guard — if the task
   * spawned no follow-up cards and carries no "no follow-up intended"
   * declaration, a confirm dialog surfaces the AGT-1915 trap and the operator
   * must explicitly accept anyway. Every other move goes straight through.
   */
  move(info: TaskInfo, ev: { targetState: string; actionId: string; reissueInstructions?: { findings: string[]; note: string }; operatorOverride?: boolean; reason?: string }): void {
    if (isDeliveredArchiveMove(info, ev.targetState)) {
      void this.archiveDelivered(info, ev);
      return;
    }
    if (needsPlanningAcceptWarning(info, ev.targetState)) {
      void this.confirmPlanningAcceptThenMove(info, ev);
      return;
    }
    this.performMove(info, ev);
  }

  /**
   * AGT-2817 - the Delivered -> Archive guard, decided by containment.
   *
   * The old guard fired on `status !== 'integrated'`, which folded "no verdict
   * on this payload" into "not integrated". AGT-2706 was contained in develop
   * and in main and still produced the dialog, phrased as a pending
   * integration. Now an absent verdict is a question: the per-card containment
   * answer is fetched once, and only a genuine negative interrupts the
   * operator. Archiving integrated work never opens a dialog at all.
   */
  private async archiveDelivered(
    info: TaskInfo,
    ev: { targetState: string; actionId: string; reissueInstructions?: { findings: string[]; note: string }; operatorOverride?: boolean; reason?: string },
  ): Promise<void> {
    let verdict = archiveIntegrationVerdict(info);
    let deliveryRef = info.integration?.deliveryRef ?? null;
    let branch = info.integration?.integrationBranch || 'develop';

    if (verdict === 'unknown') {
      const answer = await this.resolveDeliveryClaim(info);
      if (answer) {
        verdict = deliveryClaimVerdict(answer);
        deliveryRef = answer.deliveryRef;
        branch = answer.integrationBranch || branch;
      }
    }

    if (verdict !== 'not-integrated') {
      this.performMove(info, ev);
      return;
    }

    const lost = deliveryRef
      ? `The delivery ${deliveryRef} stays on its branch and is never integrated into ${branch}.`
      : `This task's delivery is not in ${branch} and archiving will not integrate it.`;
    await this.confirmDialog.confirm({
      title: 'Integration required before archive',
      message:
        `${lost} Integrate the current delivery before archiving. An owner can record a written override for this card.`,
      detail: info.integration?.detail || info.title || info.id,
      confirmLabel: `Keep in ${LANE_LABELS[TaskState.Completed]}`,
      cancelLabel: 'Close',
      kind: 'primary',
    });
    this.clearActing(info.taskKey);
  }

  /** One containment lookup; a failed lookup leaves the verdict unknown rather than negative. */
  private async resolveDeliveryClaim(info: TaskInfo): Promise<TaskDeliveryClaimAnswer | null> {
    try {
      return await firstValueFrom(
        this.jobService.getDeliveryClaim(info.id, info.watchPath ?? undefined),
      );
    }
    catch {
      return null;
    }
  }

  private async confirmPlanningAcceptThenMove(
    info: TaskInfo,
    ev: { targetState: string; actionId: string },
  ): Promise<void> {
    const ok = await this.confirmDialog.confirm({
      title: 'Planning task without follow-up cards',
      message:
        'This planning task has not spawned any follow-up cards, and no "no follow-up intended" ' +
        'declaration was made. Accepting it now risks the AGT-1915 trap — a plan approved with no ' +
        'work ever created. Accept anyway?',
      detail: info.title || info.id,
      confirmLabel: 'Accept anyway',
      cancelLabel: 'Keep in review',
      kind: 'danger',
    });
    if (!ok) {
      this.clearActing(info.taskKey);
      return;
    }
    this.performMove(info, ev);
  }

  private performMove(
    info: TaskInfo,
    ev: { targetState: string; actionId: string; reissueInstructions?: { findings: string[]; note: string }; operatorOverride?: boolean; reason?: string },
    reason?: string,
  ): void {
    const keepTaskOpen = ev.actionId === 'reissue-escalated';
    if (keepTaskOpen) {
      this.reissueKeptOpen(info, ev);
      return;
    }
    this.moveRefusal.set(null);
    const lane = this.jobSelection.triageLaneState ?? info.state;
    const peers = this.jobSelection.triageLanePeers();
    const originalDetail = this.jobSelection.selected();
    const originalPager = this.lanePager.snapshot();
    const keepMovedCard = originalPager?.jobs.some(peer => peer.taskKey === info.taskKey)
      ? originalPager.jobs.length === 1
      : !peers.some(peer => peer.taskKey !== info.taskKey);
    // Capture prev lane + slot BEFORE the optimistic move so undo can
    // restore the card to its exact origin position.
    const prevState = info.state;
    const snapshotIndex = this.jobService.findLaneIndex(info.id, info.watchPath, prevState);
    const peerIndex = peers.findIndex(peer => peer.taskKey === info.taskKey);
    const prevIndex = snapshotIndex >= 0 ? snapshotIndex : Math.max(peerIndex, 0);
    this.jobSelection.markAcceptClick();
    const snapshot = this.jobService.applyOptimisticMove(info.id, info.watchPath, ev.targetState);
    this.jobService.beginOptimisticPersist();

    // The cached core for the departing job is stale the moment we move
    // it; drop it so the next click-back doesn't serve a pre-move snapshot.
    this.prefetch.invalidate(info.id);

    // Optimistic navigation: advance to the next peer right now, while
    // the POST is still on the wire. advanceAfterMutation uses the
    // pager snapshot (the lane iteration the user opened detail in)
    // and the prefetched core, so the new panel paints without a
    // roundtrip.
    if (!this.jobSelection.advanceAfterMutation(info.taskKey, keepMovedCard) && !keepMovedCard) {
      this.advanceToNextInLane(lane, info.taskKey, peers);
    }

    let persistResolve!: () => void;
    let persistReject!: (reason: unknown) => void;
    const persisted = new Promise<void>((resolve, reject) => {
      persistResolve = resolve;
      persistReject = reject;
    });
    void persisted.catch(() => undefined);

    const actionLabel = ev.targetState === TaskState.Completed
        ? LANE_LABELS[TaskState.Completed]
        : ev.targetState === TaskState.Ready
          ? info.execution ? 'Requeued' : 'Queued'
          : ev.targetState === '7-archive' ? 'Archived' : 'Moved';
    this.undo.offerLaneRevert({
      jobId: info.id,
      watchPath: info.watchPath,
      jobLabel: info.title || info.id,
      actionLabel,
      targetLaneLabel: ev.targetState === TaskState.Completed ? '' : laneLabelFor(ev.targetState),
      prevState,
      prevIndex,
      persisted,
    });

    this.jobService.moveJob(info.id, ev.targetState, info.watchPath, undefined, ev.reason ?? reason,
      ev.operatorOverride ?? false, 'revoke', false, ev.reissueInstructions).subscribe({
      next: () => {
        this.jobService.endOptimisticPersist();
        persistResolve();
        this.acceptanceRefusals.clear(info.taskKey);
        if (keepMovedCard && this.jobSelection.selected()?.info.taskKey === info.taskKey) {
          this.jobService.getDetail(info.id, info.watchPath).subscribe({
            next: detail => this.jobSelection.selectResolvedDetail(detail, 'replace'),
            error: () => this.jobService.refresh(true),
          });
        }
        this.clearActing(info.taskKey);
      },
      error: (err) => {
        this.jobService.endOptimisticPersist();
        persistReject(err);
        this.undo.cancelActive();
        if (snapshot) this.jobService.revertOptimisticMove(snapshot);
        // Undo navigation as one operation: card, pager, URL and active task tab.
        if (originalDetail?.info.taskKey === info.taskKey)
          this.jobSelection.restoreFailedMove(originalDetail, originalPager);
        else this.jobSelection.openDetail(info);
        this.studioTabs.open({ kind: 'task', taskKey: info.taskKey }, 'replace-current');
        this.clearActing(info.taskKey);
        const refusal = typeof err?.error?.error === 'string' ? err.error.error.trim() : '';
        const contentGap = err?.status === 409 && err?.error?.code === 'completion-content-gap';
        const message = contentGap
          ? contentGapBanner(refusal)
          : err?.status === 409 && err?.error?.code === 'run-attempt-missing'
            ? 'Acceptance needs an operator override. Add a written reason in the acceptance section below, then accept with override.'
            : err?.status === 409 && err?.error?.code === 'integration-dead-end'
              ? `${refusal || 'Delivery is not integrated.'} Resolve the delivery evidence, then try Accept again.`
              : `The task stayed in ${laneLabelFor(prevState)}. ${refusal || 'The move failed.'} Try the action again.`;
        this.moveRefusal.set({ taskKey: info.taskKey, message,
          ...(contentGap ? { overridable: acceptanceRefusalOverridable({ code: 'completion-content-gap', message: refusal }) } : {}) });
        if (ev.targetState === '6-completed' && err?.status === 409
            && err?.error?.code === 'run-attempt-missing') {
          // AGT-3096: checked before the integration match below, whose
          // pattern also hits this refusal's "delivery evidence" wording.
          // The reopened core-first detail reads the gap from its overview
          // and offers the override; the toast names the refusal meanwhile. The
          // phone shows the banner only: a toast would cover the tab row.
          if (!this.phone()) this.notifications.notify({
            kind: 'warning',
            title: 'Acceptance needs an operator override',
            message: typeof err.error.error === 'string' && err.error.error.trim()
              ? err.error.error
              : 'No run attempt in the current authority epoch. Accept with an operator override and a written reason.',
            position: 'below-toolbar',
          });
          return;
        }
        if (ev.targetState === '6-completed' && err?.status === 409
            && err?.error?.code === 'completion-content-gap') {
          // AGT-3867: the server's own reason, never a guessed brief
          // mismatch. The refusal replaces Accept on the reopened card with
          // its next step. The docked toast and card banner announce it.
          // Focus stays on the card: an overridable refusal opens its
          // written-reason form in place (AGT-3873), whose field reads the
          // reason; otherwise the reason itself takes focus (AGT-3830).
          this.recordAcceptRefusal(info, err);
          if (acceptanceRefusalOverridable({ code: 'completion-content-gap', message: refusal }))
            this.refusalActions.openOverride(info);
          else this.acceptanceRefusals.requestFocus(info.taskKey);
          void this.acceptanceReadiness.checkCard(info);
          return;
        }
        if (ev.targetState === '6-completed'
            && err?.status === 409
            && (err?.error?.code === 'integration-dead-end'
              || err?.error?.code === 'batch-gate-evidence-missing'
              || (typeof err?.error?.error === 'string'
                && /integrat|delivery|containment/i.test(err.error.error)))) {
          // AGT-3704: never a silent refusal. The toolbar shows the reason
          // next to Accept with the action that resolves it.
          this.recordAcceptRefusal(info, err);
          return;
        }
        if (err?.status === 409 && err?.error?.code === 'completion-content-gap') return;
        // AGT-3624: an expected lane guard refusal reads in plain words.
        const guardRefusal = describeMoveRefusal(err, info, ev.targetState);
        this.errorDialog.show(err, {
          title: guardRefusal ? `Cannot move to ${laneLabelFor(ev.targetState)}` : 'Failed to move task',
          fallbackMessage: 'Failed to move task',
          source: `Task ${info.id}`,
          refusal: this.archiveAnyway.dialogRefusal(info, guardRefusal),
          returnFocusSelector: `[data-action-id="${ev.actionId}"]`,
        });
      },
    });
  }

  /**
   * Keep a refused Accept next to the Accept button with its resolving action
   * (`acceptanceRefusalFor`), toast the server's refusal below the toolbar
   * with the same actions (AGT-3873), and reload the board.
   */
  private recordAcceptRefusal(info: TaskInfo, err: unknown): void {
    this.refusalActions.report(info, serverAcceptanceRefusal(info, err));
  }

  /** Keep the board and open detail on the persisted lane until reissue completes. */
  private reissueKeptOpen(
    info: TaskInfo,
    ev: { targetState: string; actionId: string; reissueInstructions?: { findings: string[]; note: string }; operatorOverride?: boolean; reason?: string },
  ): void {
    this.moveRefusal.set(null);
    const prevIndex = Math.max(this.jobService.findLaneIndex(info.id, info.watchPath, info.state), 0);
    const pendingId = this.notifications.notify({
      kind: 'info',
      message: `Reissuing "${info.title || info.id}" to ${laneLabelFor(ev.targetState)}…`,
      durationMs: 0,
      position: 'bottom-right',
    });
    this.jobService.beginOptimisticPersist();
    this.jobService.moveJob(info.id, ev.targetState, info.watchPath, undefined, ev.reason,
      ev.operatorOverride ?? false, 'revoke', false, ev.reissueInstructions).subscribe({
      next: () => {
        this.acceptanceRefusals.clear(info.taskKey);
        // The POST is durable now. Wait for its detail response before moving
        // either visible lane, so the header, Overview, and board agree.
        this.jobService.getDetail(info.id, info.watchPath).subscribe({
          next: detail => {
            this.jobService.endOptimisticPersist();
            const resolvedDetail = detail.info.state === ev.targetState
              ? detail : { ...detail, info: { ...detail.info, state: ev.targetState } };
            this.jobService.applyOptimisticMove(info.id, info.watchPath, ev.targetState);
            if (this.jobSelection.selected()?.info.taskKey === info.taskKey) {
              const readyPeers = this.jobService.laneJobs(ev.targetState);
              this.lanePager.capture(ev.targetState,
                readyPeers.some(peer => peer.taskKey === info.taskKey)
                  ? readyPeers : [...readyPeers, resolvedDetail.info], info.taskKey);
              this.jobSelection.selectResolvedDetail(resolvedDetail, 'replace');
            }
            this.notifications.dismiss(pendingId);
            this.undo.offerLaneRevert({
              jobId: info.id, watchPath: info.watchPath, jobLabel: info.title || info.id,
              actionLabel: 'Requeued', targetLaneLabel: laneLabelFor(ev.targetState),
              prevState: info.state, prevIndex,
            });
            this.clearActing(info.taskKey);
          },
          error: () => {
            this.jobService.endOptimisticPersist();
            // The move succeeded even when the follow-up read fails. Refresh
            // the board and selected detail from the server before confirming.
            this.jobService.applyOptimisticMove(info.id, info.watchPath, ev.targetState);
            if (this.jobSelection.selected()?.info.taskKey === info.taskKey) {
              const selected = this.jobSelection.selected()!;
              const resolvedDetail = { ...selected, info: { ...selected.info, state: ev.targetState } };
              const readyPeers = this.jobService.laneJobs(ev.targetState);
              this.lanePager.capture(ev.targetState,
                readyPeers.some(peer => peer.taskKey === info.taskKey)
                  ? readyPeers : [...readyPeers, resolvedDetail.info], info.taskKey);
              this.jobSelection.selectResolvedDetail(resolvedDetail, 'replace');
            }
            this.jobService.refresh(true);
            this.notifications.dismiss(pendingId);
            this.notifications.info(`Reissue saved. Refreshing "${info.title || info.id}".`);
            this.clearActing(info.taskKey);
          },
        });
      },
      error: err => {
        this.jobService.endOptimisticPersist();
        this.notifications.dismiss(pendingId);
        this.clearActing(info.taskKey);
        const refusal = typeof err?.error?.error === 'string' ? err.error.error.trim() : '';
        const message = `The task stayed in ${laneLabelFor(info.state)}. ${refusal || 'The reissue failed.'} Try again.`;
        this.moveRefusal.set({ taskKey: info.taskKey, message });
        this.notifications.warning(message, 'Reissue failed');
      },
    });
  }

  /** Triage "Move to top" (only on 2-ready). Stays in lane; clears acting. */
  moveToTop(info: TaskInfo, ev: { actionId: string }): void {
    void ev;
    // Capture the lane's exact ordered list BEFORE the promote so undo
    // can replay it via /api/tasks/reorder. Same-lane reorders cannot be
    // expressed via the cross-lane move endpoint (it skips
    // SetOrderInLane when fromState == targetState), so we replay the
    // full order.
    const prevOrder = this.captureLaneOrder(info.state);
    this.jobService.beginOptimisticPersist();
    this.jobService.moveJobToTop(info.id, info.watchPath).subscribe({
      next: () => {
        this.jobService.endOptimisticPersist();
        if (prevOrder.length > 0) {
          this.undo.offerReorderRevert({
            jobId: info.id,
            jobLabel: info.title || info.id,
            actionLabel: 'Moved',
            targetLaneLabel: `top of ${laneLabelFor(info.state)}`,
            laneState: info.state,
            prevOrder,
          });
        }
        this.clearActing(info.taskKey);
      },
      error: (err) => {
        this.jobService.endOptimisticPersist();
        this.clearActing(info.taskKey);
        this.errorDialog.show(err, {
          title: 'Failed to move task to top',
          fallbackMessage: 'Failed to move task to the top of the Ready queue',
          source: `Task ${info.id}`,
        });
      },
    });
  }

  /**
   * Triage "Delete". Confirm-on-first-click already happened in the
   * panel; we still surface the unified confirm dialog to match the
   * menu's delete flow (so the user does not lose the safety net by
   * accident).
   */
  async delete(info: TaskInfo, ev: { actionId: string }): Promise<void> {
    void ev;
    const lane = this.jobSelection.triageLaneState ?? info.state;
    const peers = this.jobSelection.triageLanePeers();
    const confirmed = await confirmTaskDelete(this.confirmDialog, info);
    if (!confirmed) {
      this.clearActing(info.taskKey);
      return;
    }
    this.jobService.deleteJob(info.id, info.watchPath, confirmed.reason).subscribe({
      next: () => {
        this.jobService.refresh();
        this.clearActing(info.taskKey);
        // Prefer the lane-pager snapshot when one is active so the
        // iteration count and URL update consistently with the
        // detail-header Delete and state-dropdown paths.
        if (this.jobSelection.advanceAfterMutation(info.taskKey)) return;
        this.advanceToNextInLane(lane, info.taskKey, peers);
      },
      error: (err) => {
        this.clearActing(info.taskKey);
        this.errorDialog.show(err, {
          title: 'Failed to delete task',
          fallbackMessage: 'Failed to delete task',
          source: `Task ${info.id}`,
        });
      },
    });
  }

  /**
   * Triage "Run now": kick the start path then leave the panel on the
   * same job (it will transition to 3-progress on its own).
   */
  start(info: TaskInfo, ev: { actionId: string }): void {
    void ev;
    this.jobService.startJob(info.id, info.watchPath).subscribe({
      next: () => this.clearActing(info.taskKey),
      error: (err) => {
        this.clearActing(info.taskKey);
        this.errorDialog.show(err, {
          title: 'Failed to start task',
          fallbackMessage: 'Failed to start task',
          source: `Task ${info.id}`,
        });
      },
    });
  }

  /**
   * Snapshot the current ordered list of `{jobId, watchPath}` in the
   * given state. Returns an empty array when the lane is unknown or
   * empty. Used by the undo flow to replay a pre-action order via
   * `POST /api/tasks/reorder`.
   */
  private captureLaneOrder(state: string): { jobId: string; watchPath: string }[] {
    const grouped = this.jobService.grouped();
    // The triage panel sees one of seven lanes; pick the matching list
    // by scanning the grouped buckets for jobs whose `state` matches.
    const found: { jobId: string; watchPath: string }[] = [];
    for (const list of Object.values(grouped)) {
      for (const j of list as TaskInfo[]) {
        if (j.state === state) found.push({ jobId: j.id, watchPath: j.watchPath });
      }
    }
    return found;
  }

  // ---------- peer navigation (j / k / arrows / pager buttons) ----------

  /**
   * j / ↓ / → / pager-next: advance through the snapshot captured when
   * the user entered the detail view. The snapshot is intentionally
   * stable - a status change on the currently visible job preserves its
   * slot in the iteration, so this call still lands on the next slug
   * captured at entry time, not on whatever live ordering shows now.
   *
   * Falls back to the live lane peers when no snapshot is available
   * (e.g. detail opened from a URL with no prior iteration).
   */
  next(info: TaskInfo): boolean {
    if (this.jobSelection.pagerStep(1)) return true;
    const peers = this.jobSelection.triageLanePeers();
    if (peers.length === 0) return false;
    const idx = peers.findIndex((p) => p.taskKey === info.taskKey);
    const nextIdx = idx < 0 ? 0 : Math.min(peers.length - 1, idx + 1);
    if (nextIdx === idx) return false;
    this.jobSelection.openDetail(peers[nextIdx]);
    return true;
  }

  /** k / ↑ / ← / pager-prev: see `next` - same snapshot semantics. */
  prev(info: TaskInfo): boolean {
    if (this.jobSelection.pagerStep(-1)) return true;
    const peers = this.jobSelection.triageLanePeers();
    if (peers.length === 0) return false;
    const idx = peers.findIndex((p) => p.taskKey === info.taskKey);
    const prevIdx = idx < 0 ? 0 : Math.max(0, idx - 1);
    if (prevIdx === idx) return false;
    this.jobSelection.openDetail(peers[prevIdx]);
    return true;
  }

  // ---------- auto-advance after mutation / external move ----------

  /**
   * After a triage decision (or external move), find the next peer in
   * the lane the user was triaging in, excluding the job that just
   * left. If the lane is empty, close the panel and toast.
   *
   * `external` flips the toast wording so the user can tell whether
   * the advance was their click or someone else's reshuffle.
   */
  advanceToNextInLane(
    lane: string,
    departingJobKey: string,
    peersBefore: readonly TaskInfo[],
    external = false,
  ): boolean {
    this.clearActing(departingJobKey);
    // Compute the candidate from the snapshot of peers we had before
    // the mutation: optimistic-persist may have already filtered out
    // the moving job, but we want the next peer that was after it in
    // the original list.
    const idx = peersBefore.findIndex((p) => p.taskKey === departingJobKey);
    let next: TaskInfo | null = null;
    if (idx >= 0) {
      next = peersBefore[idx + 1] ?? peersBefore[idx - 1] ?? null;
    } else if (peersBefore.length > 0) {
      next = peersBefore[0];
    }
    // Filter out the departing job itself (the snapshot may include
    // it; we also want to skip jobs that have since been moved out of
    // the lane).
    const live = this.jobSelection.triageLanePeers().filter(
      (p) => p.taskKey !== departingJobKey && p.state === lane,
    );
    const candidate = (next && live.find((p) => p.taskKey === next!.taskKey)) ?? live[0] ?? null;
    if (candidate) {
      // Re-anchor lane to the new job's state (same lane unless poll drift).
      this.jobSelection.triageLaneState = candidate.state;
      const token = this.jobSelection.bumpOpenDetailToken();
      this.jobSelection.syncTaskUrl(candidate, external ? 'replace' : 'push');
      // Fallback for selections without a pager snapshot (deep links):
      // no core was prefetched for this candidate, so fetch its detail.
      this.jobService.getDetail(candidate.id, candidate.watchPath).subscribe({
        next: (detail) => this.jobSelection.setSelectedFromAdvance(detail, token, true),
        error: () => { /* leave panel on the previous job; the parent effect will reconcile */ },
      });
      if (external) this.jobSelection.showTriageToast('Job was moved externally; advancing.');
      return true;
    }
    if (external) {
      // External move (e.g. orchestrator decision) cleared the lane:
      // follow the job to its new state instead of closing the panel.
      // The user was looking at this task and wants to see the outcome,
      // not have the panel vanish from under them.
      const sel = this.jobSelection.selected();
      if (sel) {
        this.jobSelection.triageLaneState = sel.info.state;
        return true;
      }
    }
    // Lane cleared — close the panel and toast.
    this.jobSelection.closeDetail();
    this.jobSelection.showTriageToast('Lane cleared.');
    return false;
  }

  // ---------- external lane change (stay on current job) ----------

  /**
   * Called when an open job's lane changes via an external trigger
   * (runner auto-pickup, another client, state-machine transition).
   * Keeps the user on the current job; only shrinks the pager snapshot
   * by removing the job that just left the captured lane. The pager
   * total decrements by one; the displayed task stays put.
   */
  handleExternalLaneChange(originLane: string, taskKey: string): void {
    const snap = this.lanePager.snapshot();
    if (snap && snap.jobs.some(j => j.taskKey === taskKey)) {
      this.lanePager.dropFromSnapshot(taskKey);
    }

    const sel = this.jobSelection.selected();
    const newState = sel?.info.state;
    const newStateLabel = newState
      ? (LANE_LABELS[newState] ?? newState)
      : 'another lane';

    // Update triageLaneState to the job's new state so the shell's
    // external-move effect does not re-fire on the next tick. The pager
    // snapshot still records the *original* lane for Prev/Next navigation.
    this.jobSelection.triageLaneState = newState ?? originLane;

    const remaining = this.lanePager.snapshot()?.jobs.length ?? 0;
    if (remaining > 0) {
      this.jobSelection.showTriageToast(
        `Lane changed to ${newStateLabel}. You're still viewing this task.`,
      );
    }
  }

}

/**
 * AGT-3867: the banner of a content refusal names the server's reason and
 * only the next steps the detail offers. An override is named only where the
 * completion policy lets it admit the card.
 */
function contentGapBanner(refusal: string): string {
  const reason = acceptanceRefusalSentence(refusal || 'Completion refused: the current brief has no passing content verdict.');
  return contentRefusalOverrideAllowed(refusal)
    ? `${reason} Accept it with a written reason, review it again against the current brief, or send a round to close the gap under Acceptance next steps.`
    : `${reason} Send a round to close the gap under Acceptance next steps; an override cannot replace the missing report.`;
}
