import { Injectable, inject, signal, type WritableSignal } from '@angular/core';
import { exhaustMap, takeWhile, timer } from 'rxjs';
import { BatchMoveJobResponse, TaskInfo, TaskState } from '../../../models/task.model';
import { laneName } from '../../../models/lane-presentation';
import { TaskService } from '../../../services/task.service';
import { ErrorDialogService } from '../../../services/error-dialog.service';
import { ConfirmDialogService } from '@studio/ui/services/confirm-dialog.service';
import { UndoController } from '../../../services/undo.service';
import { TaskSelectionService } from '../../task-detail/state/task-selection.service';
import { AcceptanceRefusalActions } from '../../task-detail/runtime';
import { laneLabelFor } from '../../task-detail/state/triage-actions.model';
import { NotificationService } from '@studio/ui/services/notification.service';
import { describeMoveRefusal, laneMoveRefusal, laneMoveRefusalText, type LaneMoveRefusal } from '../../../models/lane-move-guard';
import { ArchiveAnywayActions } from '../../../services/archive-anyway-actions.service';
import { confirmTaskDelete } from '../../../services/task-delete-confirm.util';
import { readyQueueReorder, type QueueEdge } from './ready-queue-order';

/**
 * Cycle 10b board-feature service: orchestrates the board's mutation
 * handlers (drag/drop move, reorder, delete, lane-dropdown move,
 * archive-all, file-saved, project-changed) so the shell stays a thin
 * coordinator. Each method:
 *
 *   - calls the relevant TaskService API
 *   - applies optimistic snapshots where the board paints ahead of the
 *     POST (move + reorder)
 *   - reverts the snapshot + raises an ErrorDialog on failure
 *   - keeps the open detail in sync via TaskSelectionService
 *
 * The shell's confirm-UX gate (unified `ConfirmDialogService`) lives in
 * `confirmAndDeleteJob` so the service is the single place a delete
 * needs to round-trip user intent + backend + detail-close handling.
 */
@Injectable({ providedIn: 'root' })
export class BoardMutationsService {
  private readonly jobService = inject(TaskService);
  private readonly errorDialog = inject(ErrorDialogService);
  private readonly confirmDialog = inject(ConfirmDialogService);
  private readonly jobSelection = inject(TaskSelectionService);
  private readonly undo = inject(UndoController);
  private readonly notifications = inject(NotificationService);
  private readonly acceptanceRefusals = inject(AcceptanceRefusalActions);
  private readonly archiveAnyway = inject(ArchiveAnywayActions);

  // ---------- drag-and-drop move ----------

  /**
   * Optimistic move: paint the new lane immediately, let the backend
   * catch up. While the POST is in flight, silent polls are suppressed
   * so a stale `/api/tasks/grouped` response can't repaint the old lane.
   * On failure, revert the local snapshot and surface the error.
   */
  moveJob(event: { jobId: string; watchPath: string; targetState: string; targetIndex?: number }, withdrawFromBatch = false): void {
    // Virtual lanes inside the same filesystem state (e.g. the intake
    // sub-lane that splits 2-ready into "Human Ready" and "Orch Intake")
    // map back to the real state for the backend move; the orchestrator
    // intake loop is the only producer of the lane-defining `phase`
    // field, so a manual drag never has to write phase from the UI.
    if (event.targetState === '2-ready-intake') event = { ...event, targetState: TaskState.Ready };
    // Same-state drops (drag onto a sibling card in the same lane) are a
    // no-op: the column-level drop handler already filters the common path,
    // this is defense in depth so a stray emit cannot trigger a wasted
    // backend round-trip or a vanish-and-recover repaint.
    const moving = this.jobService.jobs().find((j) => j.id === event.jobId && j.watchPath === event.watchPath);
    if (moving && moving.state === event.targetState) return;
    // AGT-2795: the decision lane guard refuses this move server-side; say
    // why up front instead of painting the card and snapping it back.
    const refusal = moving ? laneMoveRefusal(moving, event.targetState) : null;
    if (moving && refusal) {
      this.reportPredictedRefusal(moving, event.targetState, refusal);
      return;
    }
    const snapshot = this.jobService.applyOptimisticMove(event.jobId, event.watchPath, event.targetState, event.targetIndex);
    this.jobService.beginOptimisticPersist();
    // AGT-5331: name the lane the board showed. A claim that moved the card
    // to Progress meanwhile makes the server refuse instead of revoking a run
    // the operator never saw.
    this.jobService.moveJob(event.jobId, event.targetState, event.watchPath, event.targetIndex,
      withdrawFromBatch ? `Operator withdrew the card to move it to ${laneName(event.targetState)}.` : undefined,
      false, 'revoke', withdrawFromBatch, undefined, moving?.state).subscribe({
      next: () => this.jobService.endOptimisticPersist(),
      error: (err) => {
        this.jobService.endOptimisticPersist();
        if (snapshot) this.jobService.revertOptimisticMove(snapshot);
        if (this.offerBatchWithdrawal(err, () => this.moveJob(event, true), withdrawFromBatch)) return;
        this.jobService.error.set(err.message || 'Failed to move job');
        this.reportMoveFailure(err, moving, event.targetState, event.jobId);
      },
    });
  }

  /**
   * AGT-3624: a lane guard refusal (409) is an expected outcome. It reads as
   * one plain sentence and the next action; the raw payload stays behind
   * Technical details. Any other failure keeps the error dialog.
   *
   * AGT-3873: an Accept the owner may override opens the card with the
   * written-reason form focused instead; a refusal no override can admit
   * keeps the dialog, which says what to do instead.
   */
  private reportMoveFailure(err: unknown, job: TaskInfo | undefined, targetState: string, jobId: string): void {
    if (job && targetState === TaskState.Completed && this.acceptanceRefusals.acceptRefusedOnBoard(job, err)) return;
    const refusal = job ? describeMoveRefusal(err, job, targetState) : null;
    this.errorDialog.show(err, {
      title: refusal ? `Cannot move to ${laneName(targetState)}` : 'Failed to move task',
      fallbackMessage: 'Failed to move task',
      source: `Task ${jobId}`,
      refusal: job ? this.archiveAnyway.dialogRefusal(job, refusal) : null,
    });
  }

  /**
   * A move the lane guard predicts the server refuses is never sent. The
   * refusal toasts, except an Archive of a started card whose delivery is not
   * integrated (AGT-5128): that opens the move-refused dialog with Archive
   * anyway and a written reason.
   */
  private reportPredictedRefusal(job: TaskInfo, targetState: string, refusal: LaneMoveRefusal): void {
    if (!refusal.archiveAnyway) {
      this.notifications.warning(laneMoveRefusalText(refusal), 'Move refused');
      return;
    }
    this.errorDialog.show(laneMoveRefusalText(refusal), {
      title: `Cannot move to ${laneName(targetState)}`,
      source: `Task ${job.id}`,
      stackTrace: null,
      refusal: this.archiveAnyway.dialogRefusal(job, refusal),
    });
  }

  // ---------- within-lane reorder ----------

  /**
   * Optimistic reorder. The lane updates synchronously; in-flight POST
   * tracking + a short grace window after the response keep the
   * user-visible order stable while the backend rewrites job.json.
   */
  reorderJobs(event: { state: string; jobs: { jobId: string; watchPath: string }[] }): void {
    const before = this.jobService.applyOptimisticReorder(event.state, event.jobs);
    this.jobService.beginOptimisticPersist();
    this.jobService.reorderJobs(event.jobs).subscribe({
      next: () => this.jobService.endOptimisticPersist(),
      error: (err) => {
        this.jobService.endOptimisticPersist();
        if (before) this.jobService.revertOptimisticReorder(event.state, before);
        this.jobService.error.set(err.message || 'Failed to reorder');
        this.errorDialog.show(err, {
          title: 'Failed to reorder tasks',
          fallbackMessage: 'Failed to reorder tasks',
          source: `Column ${event.state}`,
        });
      },
    });
  }

  /**
   * AGT-3588: board-menu Move to top / Move to bottom for a Ready card.
   * Paints the lane first, persists the card's project queue, then offers
   * Undo, which replays the captured queue.
   */
  moveToQueueEdge(job: TaskInfo, edge: QueueEdge): void {
    const reorder = readyQueueReorder(this.jobService.laneJobs(TaskState.Ready), job, edge);
    if (!reorder) return;
    const before = this.jobService.applyOptimisticReorder(TaskState.Ready, reorder.nextLane);
    this.jobService.beginOptimisticPersist();
    this.jobService.reorderJobs(reorder.nextQueue).subscribe({
      next: () => {
        this.jobService.endOptimisticPersist();
        this.undo.offerReorderRevert({
          jobId: job.id,
          jobLabel: job.title || job.id,
          actionLabel: 'Moved',
          targetLaneLabel: `${edge} of ${laneLabelFor(TaskState.Ready)}`,
          laneState: TaskState.Ready,
          prevOrder: reorder.prevQueue,
          paintOrder: reorder.prevLane,
        });
      },
      error: (err) => {
        this.jobService.endOptimisticPersist();
        if (before) this.jobService.revertOptimisticReorder(TaskState.Ready, before);
        this.errorDialog.show(err, {
          title: `Failed to move task to the ${edge}`,
          fallbackMessage: `Failed to move task to the ${edge} of the ${laneName(TaskState.Ready)} queue`,
          source: `Task ${job.id}`,
        });
      },
    });
  }

  // ---------- delete (board + detail) ----------

  deleteFromBoard(job: TaskInfo): void {
    this.confirmAndDeleteJob(job, 'board');
  }

  deleteFromDetail(info: TaskInfo): void {
    this.confirmAndDeleteJob(info, 'detail');
  }

  private async confirmAndDeleteJob(job: TaskInfo, source: 'board' | 'detail'): Promise<void> {
    const confirmed = await confirmTaskDelete(this.confirmDialog, job);
    if (!confirmed) return;

    this.jobService.deleteJob(job.id, job.watchPath, confirmed.reason).subscribe({
      next: () => {
        if (source === 'detail') {
          // Advance the pager iteration past the deleted job so the user can
          // keep triaging the lane without losing their place. When the
          // pager has no active iteration (deep-link entry, no preceding
          // board click) advanceAfterMutation returns false and we fall
          // back to closing the detail like the legacy behaviour.
          const advanced = this.jobSelection.advanceAfterMutation(job.taskKey);
          if (!advanced) this.jobSelection.closeDetail();
        }
        this.jobService.refresh();
      },
      error: (err) => {
        this.errorDialog.show(err, {
          title: 'Failed to delete task',
          fallbackMessage: 'Failed to delete task',
          source: `Task ${job.id}`,
        });
        this.jobService.refresh();
      },
    });
  }

  // ---------- lane-dropdown move from detail ----------

  /**
   * Mirrors the drag-and-drop path so the board repaints optimistically
   * while the POST is in flight, then re-fetches the open detail so the
   * lane dropdown reflects the new lane. The detail-view's local
   * "changing" flag is cleared by the detail component's effect when
   * the new `state` arrives.
   */
  changeStateFromDetail(info: TaskInfo, targetState: string, updateSelection = true,
    withdrawFromBatch = false): void {
    if (!targetState || targetState === info.state) return;
    const refusal = laneMoveRefusal(info, targetState);
    if (refusal) {
      this.reportPredictedRefusal(info, targetState, refusal);
      return;
    }
    // Capture the prev lane + slot BEFORE the optimistic move so the
    // undo toast can put the card back at the exact position it sat in.
    const prevState = info.state;
    const prevIndex = Math.max(this.jobService.findLaneIndex(info.id, info.watchPath, prevState), 0);
    const snapshot = this.jobService.applyOptimisticMove(info.id, info.watchPath, targetState);
    this.jobService.beginOptimisticPersist();
    let persistResolve!: () => void;
    let persistReject!: (reason: unknown) => void;
    const persisted = new Promise<void>((resolve, reject) => {
      persistResolve = resolve;
      persistReject = reject;
    });
    void persisted.catch(() => undefined);
    const actionLabel = targetState === TaskState.Completed
        ? laneName(TaskState.Completed)
        : targetState === TaskState.Ready
          ? info.execution ? 'Requeued' : 'Queued'
          : targetState === TaskState.Archive ? 'Archived' : 'Moved';
    this.undo.offerLaneRevert({
      jobId: info.id,
      watchPath: info.watchPath,
      jobLabel: info.title || info.id,
      actionLabel,
      targetLaneLabel: laneLabelFor(targetState),
      prevState,
      prevIndex,
      persisted,
    });
    this.jobService.moveJob(info.id, targetState, info.watchPath, undefined,
      withdrawFromBatch ? `Operator withdrew the card to move it to ${laneName(targetState)}.` : undefined,
      false, 'revoke', withdrawFromBatch).subscribe({
      next: () => {
        this.jobService.endOptimisticPersist();
        persistResolve();
        if (!updateSelection) return;
        // The user just moved THIS job out of the iteration lane (5-human-review
        // -> 7-archive, 2-ready, ...). Drop it from the pager snapshot and
        // advance the detail panel to the next item still in the original
        // lane so the user can keep triaging without re-navigating. When
        // there is no active snapshot (deep-link entry, no preceding click),
        // fall back to re-fetching the just-moved job so the lane dropdown
        // reflects the new state without surprising the user with a forced
        // close.
        const advanced = this.jobSelection.advanceAfterMutation(info.taskKey, true);
        if (!advanced) {
          // Re-anchor the triage lane to the user-chosen target so the
          // app-shell's external-advance effect does not interpret the user's
          // own dropdown change as a foreign reshuffle.
          this.jobSelection.triageLaneState = targetState;
          this.jobService.getDetail(info.id, info.watchPath).subscribe({
            next: (detail) => this.jobSelection.selected.set(detail),
            error: () => { /* polling will reconcile */ },
          });
        }
      },
      error: (err) => {
        this.jobService.endOptimisticPersist();
        persistReject(err);
        this.undo.cancelActive();
        if (snapshot) this.jobService.revertOptimisticMove(snapshot);
        if (this.offerBatchWithdrawal(err,
          () => this.changeStateFromDetail(info, targetState, updateSelection, true), withdrawFromBatch)) return;
        this.jobService.error.set(err.message || 'Failed to move job');
        this.reportMoveFailure(err, info, targetState, info.id);
      },
    });
  }

  private offerBatchWithdrawal(error: unknown, retry: () => void, alreadyConfirmed: boolean): boolean {
    const response = error as { status?: number; error?: { error?: string; message?: string } };
    if (alreadyConfirmed || response?.status !== 409 || response.error?.error !== 'active-batch-member')
      return false;
    const message = response.error.message ?? 'This card belongs to an active batch.';
    void this.confirmDialog.confirm({
      title: 'Withdraw from batch?', eyebrow: 'Confirm withdrawal', message,
      detail: 'This will abandon the current batch and return its other members to planning.',
      confirmLabel: 'Withdraw and move', kind: 'danger',
    }).then(confirmed => { if (confirmed) retry(); });
    return true;
  }

  // ---------- bulk moves (archive all, group actions) ----------

  /**
   * Live flag for the Archive-all button: true while a bulk archive is
   * in flight so the column header can disable the trigger and show a
   * spinner. A double-click while archiving would re-submit the same N
   * folder moves and surface a 409 storm from the second pass.
   */
  readonly archiving = signal(false);
  readonly archiveProgress = signal<BatchMoveJobResponse | null>(null);
  /** Same guard for a group's bulk action (AGT-3585). */
  readonly bulkMoving = signal(false);

  /**
   * Queue every completed task as one server-side job. Progress polling
   * applies successful cards to the board as each bounded move finishes.
   */
  archiveAllCompleted(completed: readonly TaskInfo[]): void {
    if (completed.length === 0 || this.archiving()) return;
    this.runBatchMove(completed, TaskState.Archive, this.archiving, {
      source: 'Archive all',
      startTitle: 'Archive in progress',
      progress: (done, total) => `Archiving ${done} of ${total} tasks...`,
      startFailedTitle: 'Archive could not start',
      startFailedMessage: 'The archive job could not be queued.',
      doneTitle: 'Archive complete',
      doneMessage: (moved) => `Archived ${moved} tasks.`,
      issuesTitle: 'Archive completed with issues',
      issuesMessage: (moved, total) => `Archived ${moved} of ${total} tasks.`,
      pollFailedTitle: 'Archive progress unavailable',
    });
  }

  /**
   * AGT-3585: run one lane action on every card of a group. The confirmation
   * lists the cards; cancelling leaves them where they are. The moves run as
   * one server-side batch, so each card still passes the lane guards and a
   * refused card is reported by name instead of failing the whole group.
   */
  async bulkMove(tasks: readonly TaskInfo[], targetState: string, actionLabel: string): Promise<boolean> {
    if (tasks.length === 0 || this.bulkMoving()) return false;
    const count = `${tasks.length} card${tasks.length === 1 ? '' : 's'}`;
    const confirmed = await this.confirmDialog.confirm({
      title: `${actionLabel} for ${count}?`,
      message: `Each card moves to ${laneName(targetState)}. Cards the lane guard refuses stay where they are and are listed afterwards.`,
      items: tasks.map((task) => `${task.key || task.displayKey || task.id} · ${task.title || task.id}`),
      confirmLabel: `${actionLabel} (${count})`,
      cancelLabel: 'Leave as is',
      kind: 'primary',
    });
    if (!confirmed) return false;
    this.runBatchMove(tasks, targetState, this.bulkMoving, {
      source: actionLabel,
      startTitle: `${actionLabel} in progress`,
      progress: (done, total) => `Moved ${done} of ${total} cards...`,
      startFailedTitle: `${actionLabel} could not start`,
      startFailedMessage: 'The bulk move could not be queued.',
      doneTitle: `${actionLabel} complete`,
      doneMessage: (moved) => `Moved ${moved} cards to ${laneName(targetState)}.`,
      issuesTitle: `${actionLabel} completed with issues`,
      issuesMessage: (moved, total) => `Moved ${moved} of ${total} cards to ${laneName(targetState)}.`,
      pollFailedTitle: `${actionLabel} progress unavailable`,
    });
    return true;
  }

  private runBatchMove(
    tasks: readonly TaskInfo[],
    targetState: string,
    busy: WritableSignal<boolean>,
    copy: BatchMoveCopy,
  ): void {
    busy.set(true);
    this.archiveProgress.set(null);
    const progressToastId = this.notifications.notify({
      kind: 'info',
      title: copy.startTitle,
      message: copy.progress(0, tasks.length),
      source: copy.source,
      durationMs: 0,
    });
    const applied = new Set<number>();
    const items = tasks.map((job) => ({ jobId: job.id, watchPath: job.watchPath, targetState }));
    const progress = (job: BatchMoveJobResponse) =>
      this.applyBatchProgress(job, tasks, targetState, applied, progressToastId, copy);

    this.jobService.startBatchMove(items).subscribe({
      next: (accepted) => {
        progress(accepted);
        timer(0, 250).pipe(
          exhaustMap(() => this.jobService.getBatchMove(accepted.id)),
          takeWhile((job) => !this.isBatchTerminal(job), true),
        ).subscribe({
          next: (job) => {
            progress(job);
            if (this.isBatchTerminal(job)) this.finishBatch(job, tasks, progressToastId, busy, copy);
          },
          error: (err) => this.failBatchPolling(err, progressToastId, busy, copy),
        });
      },
      error: (err) => {
        busy.set(false);
        this.notifications.dismiss(progressToastId);
        this.notifications.notify({
          kind: 'error',
          title: copy.startFailedTitle,
          message: err?.message || copy.startFailedMessage,
          source: copy.source,
          durationMs: 0,
        });
      },
    });
  }

  private applyBatchProgress(
    job: BatchMoveJobResponse,
    tasks: readonly TaskInfo[],
    targetState: string,
    applied: Set<number>,
    notificationId: number,
    copy: BatchMoveCopy,
  ): void {
    this.archiveProgress.set(job);
    for (const result of job.results) {
      if (result.status !== 'moved' || applied.has(result.index)) continue;
      const task = tasks[result.index];
      if (task) this.jobService.applyOptimisticMove(task.id, task.watchPath, targetState);
      applied.add(result.index);
    }
    this.notifications.update(notificationId, { message: copy.progress(job.completed, job.total) });
  }

  private finishBatch(
    job: BatchMoveJobResponse,
    tasks: readonly TaskInfo[],
    notificationId: number,
    busy: WritableSignal<boolean>,
    copy: BatchMoveCopy,
  ): void {
    busy.set(false);
    this.notifications.dismiss(notificationId);
    this.jobService.refresh(true);
    this.noticeMovedCards(job, tasks, copy.source);

    const failures = job.results.filter((result) => result.status !== 'moved');
    const unprocessed = Math.max(job.total - job.completed, 0);
    if (failures.length === 0 && unprocessed === 0 && job.status === 'completed') {
      this.notifications.success(copy.doneMessage(job.succeeded), copy.doneTitle);
      return;
    }

    const details = failures.map((result) =>
      `${result.jobId}: ${result.message || result.status}`,
    );
    if (unprocessed > 0) {
      details.push(`${unprocessed} tasks were not processed${job.message ? `: ${job.message}` : '.'}`);
    }
    const issueCount = failures.length + unprocessed;
    this.notifications.notify({
      kind: 'warning',
      title: copy.issuesTitle,
      message: `${copy.issuesMessage(job.succeeded, job.total)} ${issueCount} ${issueCount === 1 ? 'needs' : 'need'} attention.`,
      source: copy.source,
      details,
      durationMs: 0,
    });
  }

  /**
   * AGT-5487: what the moved cards of one batch could not do, for example stop
   * a merge that has started. One notice per sentence names its cards, so a
   * large batch never stacks a warning per card.
   */
  private noticeMovedCards(job: BatchMoveJobResponse, tasks: readonly TaskInfo[], source: string): void {
    const cards = new Map<string, string[]>();
    for (const result of job.results) {
      if (result.status !== 'moved' || !result.message) continue;
      const task = tasks[result.index];
      cards.set(result.message, [...(cards.get(result.message) ?? []), task?.key || task?.displayKey || result.jobId]);
    }
    for (const [message, keys] of cards) {
      this.notifications.notify({
        kind: 'warning',
        title: keys.length === 1 ? keys[0] : `Applies to ${keys.length} cards`,
        message,
        source,
        // One line for all keys: a row per card would outgrow a phone.
        details: keys.length === 1 ? undefined : [keys.join(', ')],
      });
    }
  }

  private failBatchPolling(err: unknown, notificationId: number, busy: WritableSignal<boolean>, copy: BatchMoveCopy): void {
    busy.set(false);
    this.notifications.dismiss(notificationId);
    this.jobService.refresh(true);
    const message = err instanceof Error ? err.message : 'Progress could not be loaded.';
    this.notifications.notify({
      kind: 'error',
      title: copy.pollFailedTitle,
      message,
      source: copy.source,
      durationMs: 0,
    });
  }

  private isBatchTerminal(job: BatchMoveJobResponse): boolean {
    return job.status === 'completed' || job.status === 'failed';
  }

  // ---------- detail-side post-mutation refresh ----------

  /**
   * Re-fetch the open detail and refresh the board. Wired to the
   * file-saved event from the detail's editors so changes propagate
   * to card titles + task-nav without a full reload.
   */
  refreshAfterFileSave(): void {
    const current = this.jobSelection.selected();
    if (current) {
      this.jobService.getDetail(current.info.id, current.info.watchPath).subscribe({
        next: (detail) => this.jobSelection.selected.set(detail),
      });
    }
    this.jobService.refresh(true);
  }

  /**
   * Project change from the detail view: the job has moved to a
   * different watchPath. Close the panel, refresh the board, then
   * re-open detail at the new location.
   */
  reopenAfterProjectChange(targetWatchPath: string): void {
    const current = this.jobSelection.selected();
    this.jobSelection.closeDetail();
    this.jobService.refresh();
    if (current) {
      // Re-open detail after refresh
      setTimeout(() => {
        this.jobService.getDetail(current.info.id, targetWatchPath).subscribe({
          next: (detail) => this.jobSelection.selected.set(detail),
          error: (err) => {
            this.errorDialog.show(err, {
              title: 'Task moved, but detail view could not be reopened',
              fallbackMessage: 'Task moved, but detail view could not be reopened automatically.',
              source: `Task ${current.info.id}`,
            });
          },
        });
      }, 500);
    }
  }
}

/** Toast wording for one kind of server-side batch move. */
interface BatchMoveCopy {
  source: string;
  startTitle: string;
  progress: (done: number, total: number) => string;
  startFailedTitle: string;
  startFailedMessage: string;
  doneTitle: string;
  doneMessage: (moved: number) => string;
  issuesTitle: string;
  issuesMessage: (moved: number, total: number) => string;
  pollFailedTitle: string;
}
