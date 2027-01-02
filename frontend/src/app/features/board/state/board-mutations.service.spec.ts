import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { delay, of, throwError, type Observable } from 'rxjs';
import { HttpErrorResponse, provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { BatchMoveJobResponse, TaskInfo } from '../../../models/task.model';
import { TaskState } from '../../../models/task.model';
import { ConfirmDialogService } from '@studio/ui/services/confirm-dialog.service';
import { ErrorDialogService } from '../../../services/error-dialog.service';
import { JobsHubClient, type JobsHubHandlers } from '../../../services/jobs-hub-client.service';
import { NotificationService } from '@studio/ui/services/notification.service';
import { TaskService } from '../../../services/task.service';
import { UndoController } from '../../../services/undo.service';
import { TaskSelectionService } from '../../task-detail/state/task-selection.service';
import { AcceptanceRefusalActions } from '../../task-detail/runtime';
import { BoardMutationsService } from './board-mutations.service';

function batch(
  status: BatchMoveJobResponse['status'],
  results: BatchMoveJobResponse['results'],
): BatchMoveJobResponse {
  const succeeded = results.filter((result) => result.status === 'moved').length;
  return {
    id: 'batch-123',
    status,
    total: 3,
    completed: results.length,
    succeeded,
    failed: results.length - succeeded,
    results,
    metrics: {
      totalDurationMs: 0,
      itemMoveDurationMs: 0,
      laneLockAcquisitions: 0,
      laneLockWaitMs: 0,
      laneLockHeldMs: 0,
      scannerInvalidations: 0,
      scannerRefreshes: 0,
      scannerRefreshMs: 0,
      gitProcesses: 0,
      gitProcessMs: 0,
    },
    message: null,
    createdAt: '2026-08-09T10:00:00Z',
    startedAt: status === 'queued' ? null : '2026-08-09T10:00:00Z',
    finishedAt: status === 'completed' ? '2026-08-09T10:00:01Z' : null,
  };
}

describe('BoardMutationsService archive job', () => {
  let service: BoardMutationsService;
  let notifications: NotificationService;
  let taskService: {
    startBatchMove: ReturnType<typeof vi.fn>;
    getBatchMove: ReturnType<typeof vi.fn>;
    applyOptimisticMove: ReturnType<typeof vi.fn>;
    refresh: ReturnType<typeof vi.fn>;
  };

  beforeEach(() => {
    vi.useFakeTimers();
    const queued = batch('queued', []);
    const first = batch('running', [
      { index: 0, jobId: 'alpha', status: 'moved', message: null, durationMs: 10 },
    ]);
    const finished = batch('completed', [
      ...first.results,
      { index: 1, jobId: 'beta', status: 'conflict', message: 'target exists', durationMs: 12 },
      { index: 2, jobId: 'gamma', status: 'moved', message: null, durationMs: 11 },
    ]);
    taskService = {
      startBatchMove: vi.fn(() => of(queued)),
      getBatchMove: vi.fn()
        .mockReturnValueOnce(of(first))
        .mockReturnValueOnce(of(finished)),
      applyOptimisticMove: vi.fn(),
      refresh: vi.fn(),
    };

    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        BoardMutationsService,
        NotificationService,
        { provide: TaskService, useValue: taskService },
        { provide: ErrorDialogService, useValue: { show: vi.fn() } },
        { provide: ConfirmDialogService, useValue: { confirm: vi.fn() } },
        { provide: TaskSelectionService, useValue: { selected: signal(null) } },
        { provide: UndoController, useValue: { offerLaneRevert: vi.fn(), cancelActive: vi.fn() } },
      ],
    });
    service = TestBed.inject(BoardMutationsService);
    notifications = TestBed.inject(NotificationService);
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it('finishes archiving when each progress read takes longer than the poll interval', async () => {
    const finished = batch('completed', [
      { index: 0, jobId: 'alpha', status: 'moved', message: null, durationMs: 10 },
    ]);
    const slowRead = of({ ...finished, total: 1 }).pipe(delay(400));
    taskService.getBatchMove.mockReset().mockReturnValue(slowRead);
    service.archiveAllCompleted([{ id: 'alpha', watchPath: '/workspace' } as TaskInfo]);

    await vi.advanceTimersByTimeAsync(800);
    expect(service.archiving()).toBe(false);
    expect(taskService.getBatchMove).toHaveBeenCalledOnce();
    expect(taskService.applyOptimisticMove).toHaveBeenCalledWith('alpha', '/workspace', '7-archive');
    expect(taskService.refresh).toHaveBeenCalledWith(true);
  });

  it('submits once, paints progress incrementally, and reports each partial failure', async () => {
    const tasks = [
      { id: 'alpha', title: 'Alpha', watchPath: '/workspace' },
      { id: 'beta', title: 'Beta', watchPath: '/workspace' },
      { id: 'gamma', title: 'Gamma', watchPath: '/workspace' },
    ] as TaskInfo[];

    service.archiveAllCompleted(tasks);

    expect(taskService.startBatchMove).toHaveBeenCalledOnce();
    expect(service.archiving()).toBe(true);
    expect(notifications.notifications()[0].message).toBe('Archiving 0 of 3 tasks...');

    await vi.advanceTimersByTimeAsync(1);
    expect(service.archiveProgress()?.completed).toBe(1);
    expect(taskService.applyOptimisticMove).toHaveBeenCalledWith('alpha', '/workspace', '7-archive');
    expect(notifications.notifications()[0].message).toBe('Archiving 1 of 3 tasks...');

    await vi.advanceTimersByTimeAsync(250);
    expect(service.archiving()).toBe(false);
    expect(taskService.applyOptimisticMove).toHaveBeenCalledTimes(2);
    expect(taskService.applyOptimisticMove).toHaveBeenLastCalledWith('gamma', '/workspace', '7-archive');
    expect(taskService.refresh).toHaveBeenCalledWith(true);

    const warning = notifications.notifications()[0];
    expect(warning.kind).toBe('warning');
    expect(warning.message).toBe('Archived 2 of 3 tasks. 1 needs attention.');
    expect(warning.details).toEqual(['beta: target exists']);
  });
});

describe('BoardMutationsService bulk move (AGT-3585)', () => {
  const tasks = [
    { id: 'alpha', taskKey: 'w::alpha', key: 'DEMO-1', title: 'Alpha', state: '5e-escalated', watchPath: '/workspace' },
    { id: 'beta', taskKey: 'w::beta', displayKey: 'DEMO-2', title: 'Beta', state: '5e-escalated', watchPath: '/workspace' },
  ] as TaskInfo[];

  function setup(confirmed: boolean, notices: [string | null, string | null] = [null, null]) {
    const done = { ...batch('completed', [
      { index: 0, jobId: 'alpha', status: 'moved', message: notices[0], durationMs: 1 },
      { index: 1, jobId: 'beta', status: 'moved', message: notices[1], durationMs: 1 },
    ]), total: 2 };
    const taskService = {
      startBatchMove: vi.fn(() => of(done)),
      getBatchMove: vi.fn(() => of(done)),
      applyOptimisticMove: vi.fn(),
      refresh: vi.fn(),
    };
    const confirm = vi.fn(async () => confirmed);
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        BoardMutationsService,
        NotificationService,
        { provide: TaskService, useValue: taskService },
        { provide: ErrorDialogService, useValue: { show: vi.fn() } },
        { provide: ConfirmDialogService, useValue: { confirm } },
        { provide: TaskSelectionService, useValue: { selected: signal(null) } },
        { provide: UndoController, useValue: { offerLaneRevert: vi.fn(), cancelActive: vi.fn() } },
      ],
    });
    return {
      service: TestBed.inject(BoardMutationsService),
      notifications: TestBed.inject(NotificationService),
      taskService,
      confirm,
    };
  }

  it('lists every card in the confirmation and leaves them in place on cancel', async () => {
    const { service, taskService, confirm } = setup(false);
    expect(await service.bulkMove(tasks, '2-ready', 'Continue (reissue)')).toBe(false);
    expect(confirm).toHaveBeenCalledWith(expect.objectContaining({
      title: 'Continue (reissue) for 2 cards?',
      items: ['DEMO-1 · Alpha', 'DEMO-2 · Beta'],
      confirmLabel: 'Continue (reissue) (2 cards)',
      cancelLabel: 'Leave as is',
      kind: 'primary',
    }));
    expect(taskService.startBatchMove).not.toHaveBeenCalled();
  });

  it('moves every card through one batch after confirmation', async () => {
    vi.useFakeTimers();
    try {
      const { service, notifications, taskService } = setup(true);
      expect(await service.bulkMove(tasks, '2-ready', 'Continue (reissue)')).toBe(true);
      expect(taskService.startBatchMove).toHaveBeenCalledWith([
        { jobId: 'alpha', watchPath: '/workspace', targetState: '2-ready' },
        { jobId: 'beta', watchPath: '/workspace', targetState: '2-ready' },
      ]);
      await vi.advanceTimersByTimeAsync(1);
      expect(taskService.applyOptimisticMove).toHaveBeenCalledWith('beta', '/workspace', '2-ready');
      expect(service.bulkMoving()).toBe(false);
      expect(service.archiving()).toBe(false);
      expect(notifications.notifications()[0].message).toBe('Moved 2 cards to Ready.');
      expect(notifications.notifications()).toHaveLength(1);
    } finally {
      vi.useRealTimers();
    }
  });

  it('names every card whose merge has started in one notice (AGT-5487)', async () => {
    vi.useFakeTimers();
    try {
      const sentence = 'This delivery is already being merged into develop. Moving the card does not stop it.';
      for (const [notices, title, details] of [
        [[sentence, null], 'DEMO-1', undefined],
        [[sentence, sentence], 'Applies to 2 cards', ['DEMO-1, DEMO-2']],
      ] as const) {
        TestBed.resetTestingModule();
        const { service, notifications } = setup(true, [notices[0], notices[1]]);
        await service.bulkMove(tasks, '2-ready', 'Continue (reissue)');
        await vi.advanceTimersByTimeAsync(1);
        const warnings = notifications.notifications().filter(item => item.kind === 'warning');
        expect(warnings).toHaveLength(1);
        expect(warnings[0]).toMatchObject({ title, message: sentence });
        expect(warnings[0].details).toEqual(details);
      }
    } finally {
      vi.useRealTimers();
    }
  });
});

describe('BoardMutationsService Ready queue edge (AGT-3588)', () => {
  const card = (id: string, watchPath = '/p/a') => ({ id, watchPath, title: id, state: '2-ready' }) as TaskInfo;
  const lane = [card('a1'), card('b1', '/p/b'), card('a2')];
  let taskService: Record<string, ReturnType<typeof vi.fn>>;
  let undo: { offerReorderRevert: ReturnType<typeof vi.fn>; offerLaneRevert: ReturnType<typeof vi.fn>; cancelActive: ReturnType<typeof vi.fn> };
  let errorDialog: { show: ReturnType<typeof vi.fn> };
  const keys = (...list: [string, string][]) => list.map(([jobId, watchPath]) => ({ jobId, watchPath }));

  function setup(reorderJobs: ReturnType<typeof vi.fn>): BoardMutationsService {
    taskService = {
      laneJobs: vi.fn(() => lane),
      applyOptimisticReorder: vi.fn(() => lane),
      revertOptimisticReorder: vi.fn(),
      beginOptimisticPersist: vi.fn(),
      endOptimisticPersist: vi.fn(),
      reorderJobs,
    };
    undo = { offerReorderRevert: vi.fn(), offerLaneRevert: vi.fn(), cancelActive: vi.fn() };
    errorDialog = { show: vi.fn() };
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        BoardMutationsService,
        NotificationService,
        { provide: TaskService, useValue: taskService },
        { provide: ErrorDialogService, useValue: errorDialog },
        { provide: ConfirmDialogService, useValue: { confirm: vi.fn() } },
        { provide: TaskSelectionService, useValue: { selected: signal(null) } },
        { provide: UndoController, useValue: undo },
      ],
    });
    return TestBed.inject(BoardMutationsService);
  }

  it('paints, persists the project queue, and offers an undo that replays it', () => {
    const service = setup(vi.fn(() => of(null)));
    service.moveToQueueEdge(card('a2'), 'top');

    expect(taskService['applyOptimisticReorder']).toHaveBeenCalledWith('2-ready',
      keys(['a2', '/p/a'], ['b1', '/p/b'], ['a1', '/p/a']));
    expect(taskService['reorderJobs']).toHaveBeenCalledWith(keys(['a2', '/p/a'], ['a1', '/p/a']));
    expect(undo.offerReorderRevert).toHaveBeenCalledWith(expect.objectContaining({
      jobId: 'a2',
      targetLaneLabel: 'top of Ready',
      laneState: '2-ready',
      prevOrder: keys(['a1', '/p/a'], ['a2', '/p/a']),
      paintOrder: keys(['a1', '/p/a'], ['b1', '/p/b'], ['a2', '/p/a']),
    }));
  });

  it('rolls the paint back and explains a failed reorder', () => {
    const service = setup(vi.fn(() => throwError(() => new Error('nope'))));
    service.moveToQueueEdge(card('a1'), 'bottom');

    expect(taskService['revertOptimisticReorder']).toHaveBeenCalledWith('2-ready', lane);
    expect(errorDialog.show).toHaveBeenCalled();
    expect(undo.offerReorderRevert).not.toHaveBeenCalled();
  });

  it('does nothing when the card already sits at that edge', () => {
    const service = setup(vi.fn(() => of(null)));
    service.moveToQueueEdge(card('a1'), 'top');
    expect(taskService['reorderJobs']).not.toHaveBeenCalled();
  });
});

describe('BoardMutationsService detail lane move', () => {
  function setup(execution: TaskInfo['execution'] = null) {
    const info = { id: 'AGT-1', taskKey: '/project::AGT-1', title: 'First task',
      watchPath: '/project', state: TaskState.Preparation, execution } as TaskInfo;
    const moved = { info: { ...info, state: TaskState.Ready } };
    const taskService = {
      findLaneIndex: vi.fn(() => 0), applyOptimisticMove: vi.fn(),
      beginOptimisticPersist: vi.fn(), endOptimisticPersist: vi.fn(),
      moveJob: vi.fn(() => of({})), getDetail: vi.fn(() => of(moved)),
    };
    const selection = {
      selected: signal(null), triageLaneState: TaskState.Preparation,
      advanceAfterMutation: vi.fn(() => false),
    };
    const undo = { offerLaneRevert: vi.fn(), cancelActive: vi.fn() };
    TestBed.configureTestingModule({ providers: [
      provideZonelessChangeDetection(), BoardMutationsService, NotificationService,
      { provide: TaskService, useValue: taskService },
      { provide: TaskSelectionService, useValue: selection },
      { provide: ErrorDialogService, useValue: { show: vi.fn() } },
      { provide: ConfirmDialogService, useValue: { confirm: vi.fn() } },
      { provide: UndoController, useValue: undo },
    ] });
    return { service: TestBed.inject(BoardMutationsService), info, moved, taskService, selection, undo };
  }

  it('keeps a lone Preparation card in detail after promotion and calls the first queue Queued', () => {
    const { service, info, moved, selection, undo } = setup();
    service.changeStateFromDetail(info, TaskState.Ready);
    expect(selection.advanceAfterMutation).toHaveBeenCalledWith(info.taskKey, true);
    expect(selection.selected()).toEqual(moved);
    expect(selection.triageLaneState).toBe(TaskState.Ready);
    expect(undo.offerLaneRevert).toHaveBeenCalledWith(expect.objectContaining({ actionLabel: 'Queued' }));
  });

  it('calls a return to Ready Requeued after a recorded execution', () => {
    const { service, info, undo } = setup({ status: 'completed' } as TaskInfo['execution']);
    service.changeStateFromDetail(info, TaskState.Ready);
    expect(undo.offerLaneRevert).toHaveBeenCalledWith(expect.objectContaining({ actionLabel: 'Requeued' }));
  });
});

describe('BoardMutationsService pending move', () => {
  const card = { id: 'alpha', watchPath: '/workspace', state: TaskState.Ready, title: 'Alpha' } as TaskInfo;
  const sibling = { ...card, id: 'beta', title: 'Beta' };
  let handlers: JobsHubHandlers;
  let tasks: TaskService;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [
      provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
      { provide: JobsHubClient, useValue: { connected: signal(true), stop: vi.fn(),
        start: (callbacks: JobsHubHandlers) => { handlers = callbacks; } } },
      { provide: ErrorDialogService, useValue: { show: vi.fn() } },
      { provide: TaskSelectionService, useValue: { selected: signal(null) } },
      { provide: UndoController, useValue: { offerLaneRevert: vi.fn(), cancelActive: vi.fn() } },
    ] });
    tasks = TestBed.inject(TaskService);
    http = TestBed.inject(HttpTestingController);
    tasks.startLiveUpdates();
    http.expectOne('/api/projects/settings?view=board').flush({});
    handlers.jobCreated?.({ ...card });
    handlers.jobCreated?.({ ...sibling });
  });

  afterEach(() => {
    tasks.stopLiveUpdates();
    http.verify();
  });

  function move(job: TaskInfo) {
    TestBed.inject(BoardMutationsService).moveJob({
      jobId: job.id, watchPath: job.watchPath, targetState: TaskState.Preparation,
    });
    return http.expectOne(request => request.url.endsWith('/' + job.id + '/move'));
  }

  it('keeps the live lane when a claim beats a refused move of the same card', () => {
    const pending = move(card);
    expect(tasks.grouped().preparation.map(job => job.id)).toEqual(['alpha']);
    handlers.jobUpdated?.({ ...card, state: TaskState.Progress });
    pending.flush({ error: 'lane-changed' }, { status: 409, statusText: 'Conflict' });
    expect(tasks.grouped().progress.map(job => job.id)).toEqual(['alpha']);
    expect(tasks.grouped().ready.map(job => job.id)).toEqual(['beta']);
    expect(tasks.grouped().preparation).toEqual([]);
  });

  it('rolls back only the refused move when a sibling move succeeds', () => {
    const pending = move(card);
    move(sibling).flush({});
    pending.flush({ error: 'locked' }, { status: 423, statusText: 'Locked' });
    expect(tasks.grouped().ready.map(job => job.id)).toEqual(['alpha']);
    expect(tasks.grouped().preparation.map(job => job.id)).toEqual(['beta']);
  });
});

describe('BoardMutationsService active batch move', () => {
  it('shows the refusal and retries only after explicit withdrawal confirmation', async () => {
    const job = { id: 'AGT-3609', taskKey: 'AGT-3609', title: 'Batch member',
      watchPath: '/project', state: '4-auto-review' } as TaskInfo;
    const refusal = { status: 409, error: { error: 'active-batch-member',
      message: 'AGT-3609 belongs to batch b06a726b (running). Other members: AGT-3574.' } };
    const moveJob = vi.fn()
      .mockReturnValueOnce(throwError(() => refusal))
      .mockReturnValueOnce(of({}));
    let accept!: (value: boolean) => void;
    const confirm = vi.fn(() => new Promise<boolean>(resolve => { accept = resolve; }));
    const errorDialog = { show: vi.fn() };
    const tasks = { jobs: signal([job]), moveJob, error: signal(''),
      applyOptimisticMove: vi.fn(() => ({ fromLane: [], toLane: [] })),
      revertOptimisticMove: vi.fn(), beginOptimisticPersist: vi.fn(),
      endOptimisticPersist: vi.fn() };
    TestBed.configureTestingModule({ providers: [
      provideZonelessChangeDetection(), BoardMutationsService, NotificationService,
      { provide: TaskService, useValue: tasks },
      { provide: ErrorDialogService, useValue: errorDialog },
      { provide: ConfirmDialogService, useValue: { confirm } },
      { provide: TaskSelectionService, useValue: { selected: signal(null) } },
      { provide: UndoController, useValue: { offerLaneRevert: vi.fn(), cancelActive: vi.fn() } },
    ] });
    TestBed.inject(BoardMutationsService).moveJob({ jobId: job.id,
      watchPath: job.watchPath, targetState: '0-backlog' });
    expect(confirm).toHaveBeenCalledWith(expect.objectContaining({
      message: refusal.error.message, eyebrow: 'Confirm withdrawal', confirmLabel: 'Withdraw and move',
    }));
    expect(moveJob).toHaveBeenCalledTimes(1);
    expect(errorDialog.show).not.toHaveBeenCalled();
    accept(true);
    await Promise.resolve();
    expect(moveJob).toHaveBeenCalledTimes(2);
    expect(moveJob).toHaveBeenLastCalledWith(job.id, '0-backlog', job.watchPath, undefined,
      expect.stringContaining('withdrew'), false, 'revoke', true, undefined, '4-auto-review');
  });

  it('sends the lane the board showed so a claim in between refuses the drag (AGT-5331)', () => {
    const job = { id: 'AGT-5310', taskKey: 'AGT-5310', title: 'Just claimed',
      watchPath: '/project', state: '2-ready' } as TaskInfo;
    const refusal = new HttpErrorResponse({ status: 409,
      error: { error: 'lane-changed', message: 'The card left 2-ready.', state: '3-progress' } });
    const moveJob = vi.fn(() => throwError(() => refusal));
    const errorDialog = { show: vi.fn() };
    const tasks = { jobs: signal([job]), moveJob, error: signal(''),
      applyOptimisticMove: vi.fn(() => ({ fromLane: [], toLane: [] })),
      revertOptimisticMove: vi.fn(), beginOptimisticPersist: vi.fn(),
      endOptimisticPersist: vi.fn() };
    TestBed.configureTestingModule({ providers: [
      provideZonelessChangeDetection(), BoardMutationsService, NotificationService,
      { provide: TaskService, useValue: tasks },
      { provide: ErrorDialogService, useValue: errorDialog },
      { provide: ConfirmDialogService, useValue: { confirm: vi.fn() } },
      { provide: TaskSelectionService, useValue: { selected: signal(null) } },
      { provide: UndoController, useValue: { offerLaneRevert: vi.fn(), cancelActive: vi.fn() } },
    ] });
    TestBed.inject(BoardMutationsService).moveJob({ jobId: job.id,
      watchPath: job.watchPath, targetState: '0-backlog' });
    expect(moveJob).toHaveBeenCalledWith(job.id, '0-backlog', job.watchPath, undefined,
      undefined, false, 'revoke', false, undefined, '2-ready');
    expect(tasks.revertOptimisticMove).toHaveBeenCalled();
    expect(errorDialog.show).toHaveBeenCalledWith(refusal, expect.objectContaining({
      refusal: expect.objectContaining({ sentence: 'The card moved to In Progress since the board last refreshed.' }),
    }));
  });
});

/**
 * AGT-3873: Accept from the board lane (card menu or drag) that the server
 * refuses for a reason the owner may override opens the card with the
 * written-reason form focused; any other refusal keeps the dialog, which says
 * what to do instead.
 */
describe('BoardMutationsService refused Accept (AGT-3873)', () => {
  const job = { id: 'agt-3534', taskKey: 'wp::agt-3534', title: 'Large board', watchPath: '/project',
    state: '5-human-review', integration: { status: 'integrated', integrationBranch: 'develop' } } as TaskInfo;

  function setup(error: unknown, handled: boolean) {
    const errorDialog = { show: vi.fn() };
    const acceptRefusedOnBoard = vi.fn(() => handled);
    const tasks = { jobs: signal([job]), moveJob: vi.fn(() => throwError(() => error)), error: signal(''),
      applyOptimisticMove: vi.fn(() => ({ fromLane: [], toLane: [] })), findLaneIndex: vi.fn(() => 0),
      revertOptimisticMove: vi.fn(), beginOptimisticPersist: vi.fn(), endOptimisticPersist: vi.fn() };
    TestBed.configureTestingModule({ providers: [
      provideZonelessChangeDetection(), BoardMutationsService, NotificationService,
      { provide: TaskService, useValue: tasks },
      { provide: ErrorDialogService, useValue: errorDialog },
      { provide: ConfirmDialogService, useValue: { confirm: vi.fn() } },
      { provide: TaskSelectionService, useValue: { selected: signal(null) } },
      { provide: UndoController, useValue: { offerLaneRevert: vi.fn(), cancelActive: vi.fn() } },
      { provide: AcceptanceRefusalActions, useValue: { acceptRefusedOnBoard } },
    ] });
    return { service: TestBed.inject(BoardMutationsService), errorDialog, acceptRefusedOnBoard, tasks };
  }

  afterEach(() => TestBed.resetTestingModule());

  it('opens the card with the override when the refusal may be overridden', () => {
    const refusal = { status: 409, error: { code: 'completion-content-gap',
      error: 'Completion refused: requirement-fit verdict was concerns.' } };
    const { service, errorDialog, acceptRefusedOnBoard, tasks } = setup(refusal, true);

    service.changeStateFromDetail(job, '6-completed', false);

    expect(acceptRefusedOnBoard).toHaveBeenCalledWith(job, refusal);
    expect(tasks.revertOptimisticMove).toHaveBeenCalled();
    expect(errorDialog.show).not.toHaveBeenCalled();
  });

  it('keeps the plain-words dialog for a refusal no override can admit', () => {
    const refusal = new HttpErrorResponse({ status: 409, error: { code: 'completion-content-gap',
      error: 'Completion refused: the required report is missing (results/report.md).' } });
    const { service, errorDialog, acceptRefusedOnBoard } = setup(refusal, false);

    service.changeStateFromDetail(job, '6-completed', false);

    expect(acceptRefusedOnBoard).toHaveBeenCalled();
    expect(errorDialog.show).toHaveBeenCalledWith(refusal, expect.objectContaining({
      title: 'Cannot move to Accepted',
      refusal: expect.objectContaining({
        nextAction: 'Open the card and send the round that writes the report; an override cannot replace it.' }),
    }));
  });

  it('never routes a refused move to another lane through the override', () => {
    const refusal = { status: 409, error: { code: 'integration-dead-end', error: 'Not in develop.' } };
    const { service, acceptRefusedOnBoard } = setup(refusal, true);
    service.changeStateFromDetail(job, '7-archive', false);
    expect(acceptRefusedOnBoard).not.toHaveBeenCalled();
  });
});

/**
 * AGT-5128: a started Backlog card whose single commit is not integrated
 * reaches the move-refused dialog from the card menu, and the dialog archives
 * it with a written reason through the existing archive override.
 */
describe('BoardMutationsService archive anyway (AGT-5128)', () => {
  const commit = { sha: 'e'.repeat(40), shortSha: 'ed17bc1', message: 'fix: documents', at: '2026-12-01T10:00:00Z' };
  const job = { id: 'agt-4856', key: 'AGT-4856', taskKey: 'wp::agt-4856', title: 'Workbench documents',
    watchPath: '/project', state: TaskState.Backlog, commit, commits: [commit],
    integration: { status: 'pending', integrationBranch: 'develop', deliveryRef: null, sha: null, detail: null },
  } as unknown as TaskInfo;

  function setup(archive: () => Observable<unknown> = () => of({})) {
    const errorDialog = { show: vi.fn() };
    const tasks = { jobs: signal([job]), moveJob: vi.fn(), archiveWithOverride: vi.fn(archive), refresh: vi.fn(),
      applyOptimisticMove: vi.fn(), error: signal('') };
    TestBed.configureTestingModule({ providers: [
      provideZonelessChangeDetection(), BoardMutationsService, NotificationService,
      { provide: TaskService, useValue: tasks },
      { provide: ErrorDialogService, useValue: errorDialog },
      { provide: ConfirmDialogService, useValue: { confirm: vi.fn() } },
      { provide: TaskSelectionService, useValue: { selected: signal(null) } },
      { provide: UndoController, useValue: { offerLaneRevert: vi.fn(), cancelActive: vi.fn() } },
      { provide: AcceptanceRefusalActions, useValue: { acceptRefusedOnBoard: vi.fn(() => false) } },
    ] });
    const notifications = TestBed.inject(NotificationService);
    vi.spyOn(notifications, 'success');
    return { service: TestBed.inject(BoardMutationsService), errorDialog, tasks, notifications };
  }

  function shownRefusal(errorDialog: { show: ReturnType<typeof vi.fn> }) {
    expect(errorDialog.show).toHaveBeenCalledTimes(1);
    return errorDialog.show.mock.calls[0][1].refusal;
  }

  afterEach(() => TestBed.resetTestingModule());

  it('opens the move-refused dialog with Archive anyway and no delete hint', () => {
    const { service, errorDialog, tasks } = setup();
    service.changeStateFromDetail(job, TaskState.Archive, false);
    expect(tasks.moveJob).not.toHaveBeenCalled();
    const refusal = shownRefusal(errorDialog);
    expect(errorDialog.show.mock.calls[0][1].title).toBe('Cannot move to Archive');
    expect(refusal.nextAction).not.toContain('delete the card');
    expect(refusal.override).toEqual(expect.objectContaining({ actionLabel: 'Archive anyway', minReasonLength: 8 }));
  });

  it('archives with the written reason, announces it and refreshes the board', async () => {
    const { service, errorDialog, tasks, notifications } = setup();
    service.moveJob({ jobId: job.id, watchPath: job.watchPath!, targetState: TaskState.Archive });
    const result = await shownRefusal(errorDialog).override.submit('Develop already contains this fix.');
    expect(result).toBeNull();
    expect(tasks.archiveWithOverride).toHaveBeenCalledWith('agt-4856', 'Develop already contains this fix.', '/project');
    expect(notifications.success).toHaveBeenCalledWith('AGT-4856 was archived.');
    expect(tasks.refresh).toHaveBeenCalled();
  });

  it('sends nothing for a reason below the server minimum', async () => {
    const { service, errorDialog, tasks } = setup();
    service.changeStateFromDetail(job, TaskState.Archive, false);
    expect(await shownRefusal(errorDialog).override.submit('short')).toMatch(/at least 8 characters/);
    expect(tasks.archiveWithOverride).not.toHaveBeenCalled();
  });

  it('answers a missing override permission in plain words', async () => {
    const forbidden = new HttpErrorResponse({ status: 403, error: { error: 'operator-authority-required',
      message: 'Archiving undelivered work requires project.cards.override.', permission: 'project.cards.override' } });
    const { service, errorDialog, tasks } = setup(() => throwError(() => forbidden));
    service.changeStateFromDetail(job, TaskState.Archive, false);
    expect(await shownRefusal(errorDialog).override.submit('Develop already contains this fix.'))
      .toBe('Only the Owner or an Admin can archive a card with undelivered work.');
    expect(tasks.refresh).not.toHaveBeenCalled();
  });
});
