import { aroundEach, describe, expect, it, vi, beforeEach } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { HttpErrorResponse, HttpResponse, provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { Subject, of, throwError } from 'rxjs';
import { TriageController } from './triage-controller.service';
import { TaskSelectionService } from './task-selection.service';
import { TaskDetailPrefetchService } from './task-detail-prefetch.service';
import { LanePagerService } from './lane-pager.service';
import { AcceptanceRefusalStore } from './acceptance-refusal.model';
import { AcceptanceReadinessStore } from '../../acceptance-readiness';
import { TaskService } from '../../../services/task.service';
import { ErrorDialogService } from '../../../services/error-dialog.service';
import { NotificationService } from '@studio/ui/services/notification.service';
import { UndoController } from '../../../services/undo.service';
import { ConfirmDialogService } from '@studio/ui/services/confirm-dialog.service';
import type { RegistryWorkspaceListItem, TaskInfo, TaskDetail } from '../../../models/task.model';
import type { TaskCore } from '../../../models/task-core.model';
import { ProjectLookupService } from '../../../services/project-lookup.service';

const noop = (): void => undefined;
const pagerStorageKey = 'app:lanePager:v2';

async function withClearedSessionKey(key: string, run: () => Promise<void>): Promise<void> {
  const previous = sessionStorage.getItem(key);
  sessionStorage.removeItem(key);
  try {
    await run();
  } finally {
    if (previous === null) sessionStorage.removeItem(key);
    else sessionStorage.setItem(key, previous);
  }
}

/**
 * Regression for orchestrator-decision-closing-task:
 *
 * When the orchestrator moves a task from one lane to another (e.g.
 * 4-auto-review -> 5-human-review), the auto-advance effect fires
 * because the selected job's state diverges from triageLaneState.
 * If no peers remain in the original lane, the old code called
 * closeDetail() and the task panel closed from under the user.
 *
 * The fix: when `external === true` and no candidate peer exists,
 * follow the job to its new state instead of closing the panel.
 */
describe('TriageController · advanceToNextInLane', () => {
  let ctrl: TriageController;
  let selection: TaskSelectionService;
  let closedDetail: boolean;

  const makeJob = (id: string, state: string): TaskInfo =>
    ({
      id,
      taskKey: `wp::${id}`,
      title: id,
      state,
      order: 1,
      watchPath: '/wp',
      projectName: 'p',
    }) as unknown as TaskInfo;

  beforeEach(async () => {
    closedDetail = false;

    await TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();

    ctrl = TestBed.inject(TriageController);
    selection = TestBed.inject(TaskSelectionService);

    vi.spyOn(selection, 'closeDetail').mockImplementation(() => {
      closedDetail = true;
    });
    vi.spyOn(selection, 'showTriageToast').mockImplementation(noop);
  });

  it('closes the panel on an internal (user-initiated) lane-clear', () => {
    const job = makeJob('task-a', '4-auto-review');
    selection.triageLaneState = '4-auto-review';

    ctrl.advanceToNextInLane('4-auto-review', job.taskKey, [job], false);

    expect(closedDetail).toBe(true);
  });

  it('does NOT close the panel on an external move when the lane is empty', () => {
    const job = makeJob('task-a', '5-human-review');
    selection.triageLaneState = '4-auto-review';
    (selection as unknown as { selected: ReturnType<typeof signal<TaskDetail | null>> }).selected = signal<TaskDetail | null>({
      info: job,
    } as unknown as TaskDetail);

    ctrl.advanceToNextInLane('4-auto-review', job.taskKey, [job], true);

    expect(closedDetail).toBe(false);
    expect(selection.triageLaneState).toBe('5-human-review');
  });

  it('replaces browser history for an external advance and reuses the active task tab', () => {
    const taskA = makeJob('task-a', '4-auto-review');
    const taskB = makeJob('task-b', '4-auto-review');
    const sync = vi.spyOn(selection, 'syncTaskUrl').mockReturnValue(true);
    vi.spyOn(selection, 'triageLanePeers').mockReturnValue([taskB]);
    vi.spyOn(TestBed.inject(TaskService), 'getDetail').mockReturnValue(of({ info: taskB } as TaskDetail));

    expect(ctrl.advanceToNextInLane('4-auto-review', taskA.taskKey, [taskA, taskB], true)).toBe(true);

    expect(sync).toHaveBeenCalledWith(taskB, 'replace');
    expect(selection.consumeTaskTabReplacement(taskB.taskKey)).toBe(true);
  });
});

/**
 * The "accept-to-next-task feels instant" regression: when the user
 * clicks Mark-as-Done on Job A, the next peer must render before the
 * move POST returns. The previous shape awaited the POST first, so the
 * user paid the POST roundtrip plus a getDetail roundtrip in series.
 *
 * The two assertions below pin the new contract:
 *   1. The panel advances synchronously - by the time `move(...)`
 *      returns, the prefetched detail for the next peer is in
 *      `selected`, before any `next` callback on the POST observable
 *      fires.
 *   2. When the POST eventually errors, the optimistic move is
 *      reverted and the panel navigates back to the original job, so
 *      the user does not silently lose their click.
 */
describe('TriageController · optimistic navigation on Accept', () => {
  aroundEach(run => withClearedSessionKey(pagerStorageKey, run));

  let ctrl: TriageController;
  let selection: TaskSelectionService;
  let prefetch: TaskDetailPrefetchService;
  let jobService: TaskService;

  const wp = '/wp';
  const makeJob = (id: string, state: string): TaskInfo =>
    ({
      id,
      taskKey: `${wp}::${id}`,
      title: id,
      state,
      order: 1,
      watchPath: wp,
      projectName: 'p',
    }) as unknown as TaskInfo;

  const makeDetail = (id: string, state: string): TaskDetail =>
    ({
      info: makeJob(id, state),
      promptMarkdown: null,
      promptHistory: [],
      titleHistory: [],
      statusMarkdown: null,
      contextUsage: null,
      log: [],
      summaryState: null,
      reviewEvidence: [],
    }) as unknown as TaskDetail;

  it.each([
    { start: 'present', exit: 'normal' },
    { start: 'absent', exit: 'normal' },
    { start: 'present', exit: 'early' },
    { start: 'absent', exit: 'early' },
  ])('restores a $start pager key after $exit exit and preserves another key', async ({ start, exit }) => {
    const sentinelKey = 'triage-controller.spec:sentinel';
    const previousTask = makeJob('previous', '2-ready');
    const capturedTask = makeJob('captured', '5-human-review');
    const earlyExit = new Error('Exit after capture');

    await withClearedSessionKey(sentinelKey, async () => {
      sessionStorage.setItem(sentinelKey, 'keep');
      if (start === 'present') {
        new LanePagerService().capture(previousTask.state, [previousTask], previousTask.taskKey);
      }
      const previous = sessionStorage.getItem(pagerStorageKey);
      if (start === 'present') expect(previous).not.toBeNull();
      else expect(previous).toBeNull();

      const run = withClearedSessionKey(pagerStorageKey, async () => {
        const pager = new LanePagerService();
        expect(pager.snapshot()).toBeNull();
        expect(sessionStorage.getItem(sentinelKey)).toBe('keep');
        pager.capture(capturedTask.state, [capturedTask], capturedTask.taskKey);
        expect(sessionStorage.getItem(pagerStorageKey)).toBe(JSON.stringify(pager.snapshot()));
        if (exit === 'early') throw earlyExit;
      });

      if (exit === 'early') await expect(run).rejects.toBe(earlyExit);
      else await run;
      expect(sessionStorage.getItem(pagerStorageKey)).toBe(previous);
      expect(sessionStorage.getItem(sentinelKey)).toBe('keep');
    });
  });

  beforeEach(async () => {
    await TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();

    ctrl = TestBed.inject(TriageController);
    selection = TestBed.inject(TaskSelectionService);
    prefetch = TestBed.inject(TaskDetailPrefetchService);
    jobService = TestBed.inject(TaskService);
  });

  it('advances synchronously to the prefetched next peer while the move POST is still in flight', () => {
    const taskA = makeJob('task-a', '5-human-review');
    const taskB = makeJob('task-b', '5-human-review');
    const taskBDetail = makeDetail('task-b', '5-human-review');

    // Seed the lane-pager snapshot for [A, B], anchored on A. No registry
    // project contains `/wp`, so the advance keeps the server-side
    // resolution; the mocked GET lands synchronously.
    const detailSpy = vi.spyOn(jobService, 'getDetail').mockReturnValue(of(taskBDetail));
    TestBed.inject(LanePagerService).capture('5-human-review', [taskA, taskB], taskA.taskKey);
    selection.triageLaneState = '5-human-review';
    (selection as unknown as { selected: ReturnType<typeof signal<TaskDetail | null>> }).selected
      = signal<TaskDetail | null>(makeDetail('task-a', '5-human-review'));

    // POST never resolves so we can assert nav happened before completion.
    const movePost = new Subject<object>();
    vi.spyOn(jobService, 'moveJob').mockReturnValue(movePost.asObservable());
    vi.spyOn(jobService, 'applyOptimisticMove').mockReturnValue({} as never);

    ctrl.move(taskA, { targetState: '6-completed', actionId: 'mark-done' });
    const observedSelectedDuringCall: TaskDetail | null = selection.selected();

    expect(observedSelectedDuringCall?.info.id).toBe('task-b');
    // POST is still on the wire — no `next` callback has fired yet.
    expect(detailSpy).toHaveBeenCalled();
    movePost.complete();
  });

  it('keeps a lone Preparation card open on promotion and labels its first queue Queued', () => {
    const task = makeJob('first-task', '1-preparation');
    const readyDetail = makeDetail(task.id, '2-ready');
    TestBed.inject(LanePagerService).capture(task.state, [task], task.taskKey);
    selection.triageLaneState = task.state;
    selection.selected.set(makeDetail(task.id, task.state));
    vi.spyOn(jobService, 'getDetail').mockReturnValue(of(readyDetail));
    vi.spyOn(jobService, 'applyOptimisticMove').mockReturnValue({} as never);
    const movePost = new Subject<object>();
    vi.spyOn(jobService, 'moveJob').mockReturnValue(movePost.asObservable());
    const undo = vi.spyOn(TestBed.inject(UndoController), 'offerLaneRevert');

    ctrl.move(task, { targetState: '2-ready', actionId: 'promote-ready' });
    expect(selection.selected()?.info.taskKey).toBe(task.taskKey);
    expect(undo).toHaveBeenCalledWith(expect.objectContaining({ actionLabel: 'Queued' }));
    movePost.next({});
    expect(selection.selected()?.info.state).toBe('2-ready');
  });

  it('keeps the selected escalated task tab on reissue to Ready', () => {
    const taskA = makeJob('task-a', '5e-escalated');
    const readyDetail = makeDetail('task-a', '2-ready');
    TestBed.inject(LanePagerService).capture('5e-escalated', [taskA], taskA.taskKey);
    selection.triageLaneState = '5e-escalated';
    selection.selected.set(makeDetail('task-a', '5e-escalated'));
    vi.spyOn(jobService, 'getDetail').mockReturnValue(of(readyDetail));
    vi.spyOn(jobService, 'applyOptimisticMove').mockReturnValue({} as never);
    const movePost = new Subject<object>();
    vi.spyOn(jobService, 'moveJob').mockReturnValue(movePost.asObservable());
    const undo = vi.spyOn(TestBed.inject(UndoController), 'offerLaneRevert');
    const notifications = TestBed.inject(NotificationService);

    ctrl.move(taskA, { targetState: '2-ready', actionId: 'reissue-escalated' });
    expect(selection.selected()?.info.taskKey).toBe(taskA.taskKey);
    expect(selection.selected()?.info.state).toBe('5e-escalated');
    expect(jobService.applyOptimisticMove).not.toHaveBeenCalled();
    expect(undo).not.toHaveBeenCalled();
    expect(notifications.notifications().some(n => n.message.includes('Reissuing'))).toBe(true);
    movePost.next({});
    expect(selection.selected()?.info).toMatchObject({ id: 'task-a', state: '2-ready' });
    expect(selection.triageLaneState).toBe('2-ready');
    expect(TestBed.inject(LanePagerService).snapshot()?.lane).toBe('2-ready');
    expect(jobService.applyOptimisticMove).toHaveBeenCalledOnce();
    expect(undo).toHaveBeenCalledOnce();
    expect(notifications.notifications().some(n => n.message.includes('Reissuing'))).toBe(false);
  });

  it('keeps pending reissue feedback after navigation and does not reopen the task on failure', () => {
    const taskA = makeJob('task-a', '5e-escalated');
    const taskB = makeJob('task-b', '2-ready');
    selection.selected.set(makeDetail('task-a', '5e-escalated'));
    const movePost = new Subject<object>();
    vi.spyOn(jobService, 'moveJob').mockReturnValue(movePost.asObservable());
    vi.spyOn(jobService, 'applyOptimisticMove').mockReturnValue({} as never);
    vi.spyOn(TestBed.inject(ErrorDialogService), 'show').mockImplementation(noop);
    const notifications = TestBed.inject(NotificationService);
    ctrl.move(taskA, { targetState: '2-ready', actionId: 'reissue-escalated' });
    selection.selected.set(makeDetail('task-b', '2-ready'));
    expect(notifications.notifications().some(n => n.message.includes('Reissuing'))).toBe(true);
    movePost.error({ status: 500, message: 'boom' });
    expect(selection.selected()?.info.taskKey).toBe(taskB.taskKey);
    expect(notifications.notifications().some(n => n.message.includes('Reissuing'))).toBe(false);
  });

  it('paints the prefetched core of the next peer synchronously without the legacy detail route', () => {
    const taskA = makeJob('task-a', '5-human-review');
    const taskB = makeJob('task-b', '5-human-review');
    TestBed.inject(ProjectLookupService).setWorkspaces(([{ projects: [
      { id: 'PROJ-P', displayName: 'p', shortCode: 'P', storageLocation: wp },
    ] }]) as unknown as RegistryWorkspaceListItem[]);
    const coreB = {
      state: 'ready', projectId: 'PROJ-P', id: 'task-b', taskKey: taskB.taskKey, key: null,
      title: 'task-b', lane: '5-human-review', coreVersion: '3', runtimeVersion: 'v1',
      runtime: { attemptId: null }, pins: {}, prompt: { text: null }, statusSummary: { text: null },
    } as unknown as TaskCore;
    // The pager lookahead already warmed B's core.
    const coreSpy = vi.spyOn(jobService, 'getCore').mockReturnValue(of(new HttpResponse({ status: 200, body: coreB })));
    prefetch.prefetchCores([{ project: 'PROJ-P', id: 'task-b', taskKey: taskB.taskKey }]);
    const detailSpy = vi.spyOn(jobService, 'getDetail');
    TestBed.inject(LanePagerService).capture('5-human-review', [taskA, taskB], taskA.taskKey);
    selection.triageLaneState = '5-human-review';
    (selection as unknown as { selected: ReturnType<typeof signal<TaskDetail | null>> }).selected
      = signal<TaskDetail | null>(makeDetail('task-a', '5-human-review'));
    const movePost = new Subject<object>();
    vi.spyOn(jobService, 'moveJob').mockReturnValue(movePost.asObservable());
    vi.spyOn(jobService, 'applyOptimisticMove').mockReturnValue({} as never);

    ctrl.move(taskA, { targetState: '6-completed', actionId: 'mark-done' });

    expect(selection.selectedCore()?.id).toBe('task-b');
    expect(selection.detailPreview()?.id).toBe('task-b');
    // The current lookahead core paints without another `/core` read; the
    // full-detail route stays unused.
    expect(coreSpy).toHaveBeenCalledTimes(1);
    expect(detailSpy).not.toHaveBeenCalled();
    movePost.complete();
  });

  it('reverts the optimistic move and navigates back when the POST errors', () => {
    const taskA = makeJob('task-a', '5-human-review');
    const taskB = makeJob('task-b', '5-human-review');
    const taskADetail = makeDetail('task-a', '5-human-review');
    const taskBDetail = makeDetail('task-b', '5-human-review');
    const pager = TestBed.inject(LanePagerService);

    vi.spyOn(jobService, 'getDetail').mockImplementation((id: string) => {
      return of(id === 'task-a' ? taskADetail : taskBDetail);
    });
    pager.capture('5-human-review', [taskA, taskB], taskA.taskKey);
    selection.triageLaneState = '5-human-review';
    (selection as unknown as { selected: ReturnType<typeof signal<TaskDetail | null>> }).selected
      = signal<TaskDetail | null>(taskADetail);

    const revertSpy = vi.spyOn(jobService, 'revertOptimisticMove').mockImplementation(noop);
    vi.spyOn(jobService, 'applyOptimisticMove').mockReturnValue(
      { fromLane: 'humanReview', before: [], toLane: 'completed', toBefore: [] } as never,
    );
    const movePost = new Subject<object>();
    vi.spyOn(jobService, 'moveJob').mockReturnValue(movePost.asObservable());

    // Suppress the error dialog so the test does not pop a modal.
    const errorDialog = TestBed.inject(ErrorDialogService);
    vi.spyOn(errorDialog, 'show').mockImplementation(noop);

    const beforePager = pager.snapshot();
    expect(sessionStorage.getItem(pagerStorageKey)).toBe(JSON.stringify(beforePager));

    ctrl.move(taskA, { targetState: '6-completed', actionId: 'mark-done' });
    expect(selection.selected()?.info.taskKey).toBe(taskB.taskKey);
    expect(pager.snapshot()?.jobs.map(job => job.taskKey)).toEqual([taskB.taskKey]);
    expect(sessionStorage.getItem(pagerStorageKey)).toBe(JSON.stringify(pager.snapshot()));
    movePost.error({ status: 500, message: 'boom' });

    expect(revertSpy).toHaveBeenCalled();
    expect(selection.selected()?.info.taskKey).toBe(taskA.taskKey);
    expect(pager.snapshot()).toEqual(beforePager);
    expect(sessionStorage.getItem(pagerStorageKey)).toBe(JSON.stringify(beforePager));
    expect(ctrl.moveRefusal()?.taskKey).toBe(taskA.taskKey);
  });

  /**
   * AGT-3096: a 409 run-attempt-missing is never a silent refresh. Its text
   * says "delivery evidence", which the integration refusal match also hits;
   * the explicit code wins, the card reopens (its overview carries the gap
   * notice) and a warning names the refusal.
   */
  it('names a run-attempt-missing refusal and reopens the card instead of refreshing silently', () => {
    const taskA = makeJob('task-a', '5-human-review');
    const taskB = makeJob('task-b', '5-human-review');
    vi.spyOn(jobService, 'getDetail').mockImplementation((id: string) =>
      of(makeDetail(id, '5-human-review')));
    TestBed.inject(LanePagerService).capture('5-human-review', [taskA, taskB], taskA.taskKey);
    selection.triageLaneState = '5-human-review';
    selection.selected.set(makeDetail('task-a', '5-human-review'));
    vi.spyOn(jobService, 'revertOptimisticMove').mockImplementation(noop);
    vi.spyOn(jobService, 'applyOptimisticMove').mockReturnValue({} as never);
    const refusal = "Acceptance refused: no run attempt in the current authority epoch (2) for 'AGT-3042'. "
      + 'Accept with an operator override and a written reason to record the acceptance against the delivery evidence.';
    vi.spyOn(jobService, 'moveJob').mockReturnValue(throwError(() => ({
      status: 409, error: { error: refusal, code: 'run-attempt-missing' },
    })));
    const refresh = vi.spyOn(jobService, 'refresh').mockImplementation(noop);
    const errorDialog = vi.spyOn(TestBed.inject(ErrorDialogService), 'show').mockImplementation(noop);
    const notify = vi.spyOn(TestBed.inject(NotificationService), 'notify');

    ctrl.move(taskA, { targetState: '6-completed', actionId: 'mark-done' });

    expect(selection.selected()?.info.taskKey).toBe(taskA.taskKey);
    // AGT-3873: docked below the toolbar, whose notice carries the override.
    expect(notify).toHaveBeenCalledWith(expect.objectContaining({
      message: refusal, title: 'Acceptance needs an operator override', position: 'below-toolbar' }));
    expect(refresh).not.toHaveBeenCalled();
    expect(errorDialog).not.toHaveBeenCalled();
  });

  /**
   * AGT-5128: the server refuses archiving a started Backlog card whose
   * delivery is not integrated. The dialog offers the archive override with a
   * written reason and no longer suggests a delete the server refuses.
   */
  it('offers Archive anyway in the dialog for a refused archive of a started card', async () => {
    const commit = { sha: 'e'.repeat(40), shortSha: 'ed17bc1', message: 'fix', at: '2026-12-01T10:00:00Z' };
    const card = { ...makeJob('agt-4856', '0-backlog'), key: 'AGT-4856', commit, commits: [commit],
      integration: { status: 'pending', integrationBranch: 'develop', deliveryRef: null, sha: null, detail: null } } as unknown as TaskInfo;
    selection.selected.set({ ...makeDetail('agt-4856', '0-backlog'), info: card });
    vi.spyOn(jobService, 'getDetail').mockReturnValue(of({ ...makeDetail('agt-4856', '0-backlog'), info: card }));
    vi.spyOn(jobService, 'revertOptimisticMove').mockImplementation(noop);
    vi.spyOn(jobService, 'applyOptimisticMove').mockReturnValue({} as never);
    vi.spyOn(jobService, 'moveJob').mockReturnValue(throwError(() => new HttpErrorResponse({ status: 409,
      error: { error: 'integration-pending: Complete integration before archive. Current status: pending.' } })));
    const archive = vi.spyOn(jobService, 'archiveWithOverride').mockReturnValue(of({}));
    vi.spyOn(jobService, 'refresh').mockImplementation(noop);
    const errorDialog = vi.spyOn(TestBed.inject(ErrorDialogService), 'show').mockImplementation(noop);

    ctrl.move(card, { targetState: '7-archive', actionId: 'archive' });

    expect(errorDialog).toHaveBeenCalledTimes(1);
    const refusal = errorDialog.mock.calls[0][1]!.refusal!;
    expect(refusal.nextAction).toBe('Integrate its work first, or archive it anyway with a written reason. '
      + 'The delivered commits stay on their branch for a limited time; the branch cleanup may delete them later.');
    expect(refusal.nextAction).not.toContain('delete the card');
    expect(refusal.override?.actionLabel).toBe('Archive anyway');
    expect(await refusal.override!.submit('Develop already contains this fix.')).toBeNull();
    expect(archive).toHaveBeenCalledWith('agt-4856', 'Develop already contains this fix.', wp);
  });

  /**
   * AGT-3704: an integration refusal of Accept used to refresh the board and
   * say nothing. It now names the refusal and keeps it for the toolbar, which
   * shows it next to Accept with the action that resolves it.
   */
  it('names an integration refusal of Accept and records it for the card', () => {
    const taskA = makeJob('task-a', '5-human-review');
    vi.spyOn(jobService, 'getDetail').mockImplementation((id: string) =>
      of(makeDetail(id, '5-human-review')));
    TestBed.inject(LanePagerService).capture('5-human-review', [taskA], taskA.taskKey);
    selection.triageLaneState = '5-human-review';
    vi.spyOn(jobService, 'revertOptimisticMove').mockImplementation(noop);
    vi.spyOn(jobService, 'applyOptimisticMove').mockReturnValue({} as never);
    const refusal = 'Acceptance refused: the delivery is not integrated into develop.';
    vi.spyOn(jobService, 'moveJob').mockReturnValue(throwError(() => ({
      status: 409, error: { error: refusal, code: 'integration-dead-end' },
    })));
    vi.spyOn(jobService, 'refresh').mockImplementation(noop);
    const errorDialog = vi.spyOn(TestBed.inject(ErrorDialogService), 'show').mockImplementation(noop);
    const notify = vi.spyOn(TestBed.inject(NotificationService), 'notify');
    vi.spyOn(selection, 'openDetail').mockImplementation(noop);

    ctrl.move(taskA, { targetState: '6-completed', actionId: 'mark-done' });

    // No override can admit an unintegrated delivery: the toast offers none.
    expect(notify).toHaveBeenCalledWith(expect.objectContaining({
      message: refusal, title: 'Accept refused', position: 'below-toolbar', actions: [] }));
    expect(TestBed.inject(AcceptanceRefusalStore).overrideRequest()).toBeNull();
    expect(TestBed.inject(AcceptanceRefusalStore).forTask(taskA.taskKey))
      .toEqual({ taskKey: taskA.taskKey, code: 'integration-dead-end', message: refusal });
    expect(errorDialog).not.toHaveBeenCalled();
  });

  it('shows a completion-content-gap refusal inline and keeps the task in review', () => {
    const taskA = makeJob('task-a', '5-human-review');
    selection.selected.set(makeDetail('task-a', '5-human-review'));
    TestBed.inject(LanePagerService).capture('5-human-review', [taskA], taskA.taskKey);
    selection.triageLaneState = '5-human-review';
    vi.spyOn(jobService, 'applyOptimisticMove').mockReturnValue({} as never);
    vi.spyOn(jobService, 'revertOptimisticMove').mockImplementation(noop);
    vi.spyOn(jobService, 'moveJob').mockReturnValue(throwError(() => ({
      status: 409, error: { code: 'completion-content-gap', error: 'Completion refused: no content verdict for the current brief.' },
    })));
    const dialog = vi.spyOn(TestBed.inject(ErrorDialogService), 'show').mockImplementation(noop);
    const warning = vi.spyOn(TestBed.inject(NotificationService), 'warning');
    selection.showTriageToast('Lane cleared.');

    ctrl.move(taskA, { targetState: '6-completed', actionId: 'mark-done' });

    // AGT-3830: no sticky notice over the header; the reopened card shows the
    // refusal with its next step. AGT-3873: an overridable refusal opens its
    // written-reason form in place, so focus stays on the card.
    expect(warning).not.toHaveBeenCalled();
    const refusals = TestBed.inject(AcceptanceRefusalStore);
    expect(refusals.forTask(taskA.taskKey)).toMatchObject({ code: 'completion-content-gap' });
    expect(refusals.overrideRequest()).toBe(taskA.taskKey);
    expect(selection.selected()?.info.taskKey).toBe(taskA.taskKey);
    expect(TestBed.inject(LanePagerService).snapshot()?.jobs[0].taskKey).toBe(taskA.taskKey);
    expect(ctrl.moveRefusal()?.message).toBe('Acceptance refused: no content verdict for the current brief. '
      + 'Accept it with a written reason, review it again against the current brief, '
      + 'or send a round to close the gap under Acceptance next steps.');
    // AGT-3873: the banner offers the override and the review itself.
    expect(ctrl.moveRefusal()?.overridable).toBe(true);
    expect(selection.triageToast()).toBeNull();
    expect(dialog).not.toHaveBeenCalled();
    // The recorded content refusal replaces plain Accept with Review again.
    expect(TestBed.inject(AcceptanceRefusalStore).forTask(taskA.taskKey)).toEqual({
      taskKey: taskA.taskKey, code: 'completion-content-gap',
      message: 'Acceptance refused: no content verdict for the current brief.',
    });
  });

  /**
   * AGT-3867, F10: a concern on the current brief was refused with a toast
   * about a brief mismatch, and nothing was recorded, so the toolbar offered
   * no override. The banner now carries the server's reason, the toolbar
   * keeps it, and the card's readiness is checked for the detail.
   */
  it('names the server reason of a content refusal and records it for the toolbar', () => {
    const taskA = makeJob('task-a', '5-human-review');
    selection.selected.set(makeDetail('task-a', '5-human-review'));
    TestBed.inject(LanePagerService).capture('5-human-review', [taskA], taskA.taskKey);
    selection.triageLaneState = '5-human-review';
    vi.spyOn(jobService, 'applyOptimisticMove').mockReturnValue({} as never);
    vi.spyOn(jobService, 'revertOptimisticMove').mockImplementation(noop);
    vi.spyOn(jobService, 'refresh').mockImplementation(noop);
    vi.spyOn(jobService, 'moveJob').mockReturnValue(throwError(() => ({
      status: 409, error: { code: 'completion-content-gap', error: 'Completion refused: requirement-fit verdict was concerns.' },
    })));
    const notify = vi.spyOn(TestBed.inject(NotificationService), 'notify');
    const check = vi.spyOn(TestBed.inject(AcceptanceReadinessStore), 'checkCard').mockResolvedValue();

    ctrl.move(taskA, { targetState: '6-completed', actionId: 'mark-done' });

    const toast = notify.mock.calls.map(call => call[0]).find(call => call.title === 'Accept refused')!;
    expect(toast).toMatchObject({ message: 'Acceptance refused: requirement-fit verdict was concerns.',
      position: 'below-toolbar' });
    expect(toast.actions?.map(action => action.label)).toEqual(['Accept with a written reason', 'Review again']);
    expect(JSON.stringify(notify.mock.calls)).not.toMatch(/does not match the current brief/);
    // AGT-3873: the refused Accept opens the toolbar's written-reason form in place.
    expect(TestBed.inject(AcceptanceRefusalStore).overrideRequest()).toBe(taskA.taskKey);
    expect(selection.selected()?.info.taskKey).toBe(taskA.taskKey);
    expect(ctrl.moveRefusal()?.message).toContain('Acceptance refused: requirement-fit verdict was concerns.');
    expect(ctrl.moveRefusal()?.message).not.toMatch(/operator override/);
    expect(TestBed.inject(AcceptanceRefusalStore).forTask(taskA.taskKey)).toEqual({
      taskKey: taskA.taskKey, code: 'completion-content-gap',
      message: 'Acceptance refused: requirement-fit verdict was concerns.' });
    expect(check).toHaveBeenCalledWith(taskA);
  });

  it('does not name an override for a missing report the override cannot replace', () => {
    const taskA = makeJob('task-a', '5-human-review');
    selection.selected.set(makeDetail('task-a', '5-human-review'));
    TestBed.inject(LanePagerService).capture('5-human-review', [taskA], taskA.taskKey);
    selection.triageLaneState = '5-human-review';
    vi.spyOn(jobService, 'applyOptimisticMove').mockReturnValue({} as never);
    vi.spyOn(jobService, 'revertOptimisticMove').mockImplementation(noop);
    vi.spyOn(jobService, 'refresh').mockImplementation(noop);
    vi.spyOn(jobService, 'moveJob').mockReturnValue(throwError(() => ({
      status: 409, error: { code: 'completion-content-gap', error: 'Completion refused: the required report is missing (results/report.md).' },
    })));
    vi.spyOn(TestBed.inject(AcceptanceReadinessStore), 'checkCard').mockResolvedValue();
    const notify = vi.spyOn(TestBed.inject(NotificationService), 'notify');

    ctrl.move(taskA, { targetState: '6-completed', actionId: 'mark-done' });

    expect(ctrl.moveRefusal()?.message).toBe('Acceptance refused: the required report is missing (results/report.md). '
      + 'Send a round to close the gap under Acceptance next steps; an override cannot replace the missing report.');
    // AGT-3873: no override is offered or opened; the toast says what to do instead.
    expect(ctrl.moveRefusal()?.overridable).toBe(false);
    expect(TestBed.inject(AcceptanceRefusalStore).overrideRequest()).toBeNull();
    // AGT-3830: with no form to open, the refusal's reason takes focus on the card.
    expect(TestBed.inject(AcceptanceRefusalStore).focusRequest()?.taskKey).toBe(taskA.taskKey);
    const toast = notify.mock.calls.map(call => call[0]).find(call => call.title === 'Accept refused')!;
    expect(toast.actions).toEqual([]);
    expect(toast.details?.join(' ')).toContain('an override cannot replace the missing report');
  });
});

/**
 * AGT-2069 — the planning-task spawn-contract accept guard (the AGT-1915 trap).
 *
 * Accepting a planning task into 6-completed must first pass through the
 * spawn-contract confirm dialog when the task spawned no follow-up cards and
 * carries no "no follow-up intended" declaration. The operator can override, but
 * never by accident. Coding tasks and contract-satisfied planning tasks move
 * straight through with no dialog.
 */
describe('TriageController · planning accept spawn-contract guard', () => {
  let ctrl: TriageController;
  let jobService: TaskService;
  let selection: TaskSelectionService;
  let confirmDialog: ConfirmDialogService;

  const wp = '/wp';

  const makePlanningJob = (contractSatisfied: boolean): TaskInfo =>
    ({
      id: 'plan-a',
      taskKey: `${wp}::plan-a`,
      title: 'Plan A',
      state: '5-human-review',
      order: 1,
      watchPath: wp,
      projectName: 'p',
      mode: 'planning',
      planningSpawn: {
        spawned: [],
        spawnedCount: 0,
        // A satisfied contract in this fixture comes from a deliberate
        // no-follow-up declaration; an unsatisfied one has neither spawns
        // nor declaration.
        noFollowUpDeclared: contractSatisfied,
        contractSatisfied,
      },
    }) as unknown as TaskInfo;

  const makeCodingJob = (): TaskInfo =>
    ({
      id: 'code-a',
      taskKey: `${wp}::code-a`,
      title: 'Code A',
      state: '5-human-review',
      order: 1,
      watchPath: wp,
      projectName: 'p',
      mode: 'coding',
    }) as unknown as TaskInfo;

  const makeCompletedJob = (status: 'integrated' | 'not-applicable' | 'pending' | 'no-branch' | null): TaskInfo =>
    ({
      id: 'done-a',
      taskKey: `${wp}::done-a`,
      title: 'Done A',
      state: '6-completed',
      order: 1,
      watchPath: wp,
      projectName: 'p',
      mode: 'coding',
      integration: status === null ? null : {
        status,
        deliveryRef: 'task/triage-fixture',
        sha: status === 'integrated' ? 'abc1234' : null,
        integrationBranch: 'develop',
        detail: status === 'integrated' ? 'Already integrated.' : 'Merge is still pending.',
      },
    }) as unknown as TaskInfo;

  // confirmPlanningAcceptThenMove awaits the confirm promise, so let queued
  // microtasks/macrotasks drain before asserting.
  const flush = (): Promise<void> => new Promise((r) => setTimeout(r, 0));

  beforeEach(async () => {
    await TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();

    ctrl = TestBed.inject(TriageController);
    jobService = TestBed.inject(TaskService);
    selection = TestBed.inject(TaskSelectionService);
    confirmDialog = TestBed.inject(ConfirmDialogService);

    // Neutralise the optimistic-move plumbing so whether performMove ran is
    // observable purely through moveJob().
    vi.spyOn(jobService, 'applyOptimisticMove').mockReturnValue({} as never);
    vi.spyOn(jobService, 'findLaneIndex').mockReturnValue(-1);
    vi.spyOn(jobService, 'moveJob').mockReturnValue(of({}));
    // AGT-2817: the archive guard resolves an absent verdict through the
    // per-card containment answer before it decides whether to speak.
    vi.spyOn(jobService, 'getDeliveryClaim').mockReturnValue(of({
      containmentStatus: 'integrated',
      integrated: true,
      deliveryRef: 'task/triage-fixture',
      integrationBranch: 'develop',
    }) as never);
    vi.spyOn(selection, 'advanceAfterMutation').mockReturnValue(true);
    vi.spyOn(selection, 'triageLanePeers').mockReturnValue([]);
  });

  it('pops the warning and does NOT move when the operator cancels', async () => {
    const job = makePlanningJob(false);
    const confirmSpy = vi.spyOn(confirmDialog, 'confirm').mockResolvedValue(false);

    ctrl.move(job, { targetState: '6-completed', actionId: 'mark-done' });
    await flush();

    expect(confirmSpy).toHaveBeenCalledTimes(1);
    const opts = confirmSpy.mock.calls[0][0];
    expect(opts.kind).toBe('danger');
    expect(String(opts.title)).toMatch(/planning/i);
    expect(jobService.moveJob).not.toHaveBeenCalled();
  });

  it('moves when the operator confirms "Accept anyway"', async () => {
    const job = makePlanningJob(false);
    vi.spyOn(confirmDialog, 'confirm').mockResolvedValue(true);

    ctrl.move(job, { targetState: '6-completed', actionId: 'mark-done' });
    await flush();

    expect(jobService.moveJob).toHaveBeenCalledWith('plan-a', '6-completed', wp, undefined, undefined, false, 'revoke', false, undefined);
  });

  it('moves a contract-satisfied planning task straight through with no warning', async () => {
    const job = makePlanningJob(true);
    const confirmSpy = vi.spyOn(confirmDialog, 'confirm').mockResolvedValue(true);

    ctrl.move(job, { targetState: '6-completed', actionId: 'mark-done' });
    await flush();

    expect(confirmSpy).not.toHaveBeenCalled();
    expect(jobService.moveJob).toHaveBeenCalledWith('plan-a', '6-completed', wp, undefined, undefined, false, 'revoke', false, undefined);
  });

  it('never gates a coding task', async () => {
    const job = makeCodingJob();
    const confirmSpy = vi.spyOn(confirmDialog, 'confirm').mockResolvedValue(true);

    ctrl.move(job, { targetState: '6-completed', actionId: 'mark-done' });
    await flush();

    expect(confirmSpy).not.toHaveBeenCalled();
    expect(jobService.moveJob).toHaveBeenCalled();
  });

  it('names what is lost and what the archive keeps for a genuinely unintegrated delivery', async () => {
    const job = makeCompletedJob('pending');
    const confirmSpy = vi.spyOn(confirmDialog, 'confirm').mockResolvedValue(false);

    ctrl.move(job, { targetState: '7-archive', actionId: 'archive' });
    await flush();

    expect(confirmSpy).toHaveBeenCalledTimes(1);
    const options = confirmSpy.mock.calls[0][0];
    expect(options.confirmLabel).toBe('Keep in Accepted');
    expect(String(options.message)).toContain('task/triage-fixture');
    expect(String(options.message)).toContain('develop');
    expect(String(options.message)).toContain('written override');
    // "pending" is only honest when something is genuinely waiting.
    expect(String(options.message)).not.toContain('status: pending');
    expect(jobService.moveJob).not.toHaveBeenCalled();
  });

  it('keeps a blocked delivery in Completed even when the notice is acknowledged', async () => {
    const job = makeCompletedJob('pending');
    vi.spyOn(confirmDialog, 'confirm').mockResolvedValue(true);

    ctrl.move(job, { targetState: '7-archive', actionId: 'archive' });
    await flush();

    expect(jobService.moveJob).not.toHaveBeenCalled();
  });

  /**
   * AGT-2706: the card carried no integration projection while its delivery
   * was contained in develop and in main. The guard now resolves the absence
   * instead of reporting it as a pending integration, so no dialog appears.
   */
  it('resolves an absent verdict through containment instead of warning', async () => {
    const job = makeCompletedJob(null);
    const confirmSpy = vi.spyOn(confirmDialog, 'confirm').mockResolvedValue(true);

    ctrl.move(job, { targetState: '7-archive', actionId: 'archive' });
    await flush();

    expect(jobService.getDeliveryClaim).toHaveBeenCalledWith('done-a', wp);
    expect(confirmSpy).not.toHaveBeenCalled();
    expect(jobService.moveJob).toHaveBeenCalledWith('done-a', '7-archive', wp, undefined, undefined, false, 'revoke', false, undefined);
  });

  it('archives an integrated Delivered task without a warning or a lookup', async () => {
    const job = makeCompletedJob('integrated');
    const confirmSpy = vi.spyOn(confirmDialog, 'confirm').mockResolvedValue(true);

    ctrl.move(job, { targetState: '7-archive', actionId: 'archive' });
    await flush();

    expect(confirmSpy).not.toHaveBeenCalled();
    expect(jobService.getDeliveryClaim).not.toHaveBeenCalled();
    expect(jobService.moveJob).toHaveBeenCalledWith('done-a', '7-archive', wp, undefined, undefined, false, 'revoke', false, undefined);
  });

  it('does not dialog when the card has nothing to integrate', async () => {
    const job = makeCompletedJob('not-applicable');
    const confirmSpy = vi.spyOn(confirmDialog, 'confirm').mockResolvedValue(true);

    ctrl.move(job, { targetState: '7-archive', actionId: 'archive' });
    await flush();

    expect(confirmSpy).not.toHaveBeenCalled();
    expect(jobService.moveJob).toHaveBeenCalled();
  });

  it('blocks a required code delivery with no branch', async () => {
    const job = makeCompletedJob('no-branch');
    vi.spyOn(confirmDialog, 'confirm').mockResolvedValue(true);
    ctrl.move(job, { targetState: '7-archive', actionId: 'archive' });
    await flush();
    expect(jobService.moveJob).not.toHaveBeenCalled();
  });
});
