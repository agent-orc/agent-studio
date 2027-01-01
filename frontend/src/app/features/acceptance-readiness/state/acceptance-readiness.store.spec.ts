import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { of, Subject, throwError } from 'rxjs';
import { AcceptanceReadinessStore } from './acceptance-readiness.store';
import { TaskService } from '../../../services/task.service';
import type { BatchMoveJobResponse } from '../../../models/task.model';
import type { AcceptanceReadinessReport } from '../models/acceptance-readiness.model';
import { readinessItem, reviewCard } from '../testing/acceptance-readiness.fixtures';

function batch(results: BatchMoveJobResponse['results']): BatchMoveJobResponse {
  return {
    id: 'batch-1', status: 'completed', total: results.length, completed: results.length,
    succeeded: results.filter(result => result.status === 'moved').length,
    failed: results.filter(result => result.status !== 'moved').length,
    results, message: null, createdAt: '', startedAt: '', finishedAt: '',
    metrics: {
      totalDurationMs: 0, itemMoveDurationMs: 0, laneLockAcquisitions: 0, laneLockWaitMs: 0, laneLockHeldMs: 0,
      scannerInvalidations: 0, scannerRefreshes: 0, scannerRefreshMs: 0, gitProcesses: 0, gitProcessMs: 0,
    },
  };
}

describe('AcceptanceReadinessStore', () => {
  const tasks = {
    startBatchMove: vi.fn(),
    getBatchMove: vi.fn(),
    continueJob: vi.fn(),
    refresh: vi.fn(),
  };
  let store: AcceptanceReadinessStore;
  let http: HttpTestingController;
  const cards = [reviewCard('a'), reviewCard('b'), reviewCard('c')];

  beforeEach(() => {
    Object.values(tasks).forEach(mock => mock.mockReset());
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: TaskService, useValue: tasks },
      ],
    });
    store = TestBed.inject(AcceptanceReadinessStore);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  async function answer(report: Partial<AcceptanceReadinessReport>): Promise<void> {
    const request = http.expectOne('/api/tasks/acceptance-readiness');
    request.flush({ checkedAtUtc: '2026-11-09T10:00:00Z', counts: {}, items: [], ...report });
    await Promise.resolve();
  }

  async function check(): Promise<void> {
    const done = store.refresh(cards);
    await answer({
      items: [readinessItem('a', 'ready'), readinessItem('b', 'review-concerns'), readinessItem('c', 'ready')],
    });
    await done;
  }

  it('asks the dry run for every Human Review card and groups the lane by its answer', async () => {
    const done = store.refresh([...cards, reviewCard('elsewhere', { state: '6-completed' })]);
    const request = http.expectOne('/api/tasks/acceptance-readiness');
    expect(request.request.method).toBe('POST');
    expect(request.request.body.items).toEqual(cards.map(card => ({ jobId: card.id, watchPath: card.watchPath })));
    request.flush({
      checkedAtUtc: '2026-11-09T10:00:00Z', counts: {},
      items: [readinessItem('a', 'ready'), readinessItem('b', 'review-concerns'), readinessItem('c', 'ready')],
    });
    await done;

    expect(store.checked()).toBe(true);
    expect(store.groupsFor(cards)?.map(group => [group.kind, group.jobs.length])).toEqual([['ready', 2], ['review-concerns', 1]]);
    expect(store.itemFor(cards[1])?.concern).toBe('The lane hides the reason.');
  });

  it('keeps the board order and names the failure when the check fails', async () => {
    const done = store.refresh(cards);
    http.expectOne('/api/tasks/acceptance-readiness').flush({ error: 'boom', message: 'Checks unavailable.' },
      { status: 500, statusText: 'Server Error' });
    await done;

    expect(store.groupsFor(cards)).toBeNull();
    expect(store.error()).toBe('Checks unavailable.');
  });

  it('keeps the latest lane when earlier checks succeed or fail late', async () => {
    const first = store.refresh([cards[0]]);
    const old = http.expectOne('/api/tasks/acceptance-readiness');
    const second = store.refresh([cards[1]]);
    const failed = http.expectOne('/api/tasks/acceptance-readiness');
    const current = store.refresh([cards[2]]);
    failed.flush('offline', { status: 503, statusText: 'Unavailable' });
    await second;
    expect.soft(store.loading()).toBe(true);
    expect.soft(store.error()).toBeNull();
    await answer({ items: [readinessItem('c', 'ready')] });
    await current;
    old.flush({ checkedAtUtc: '2026-11-09T08:00:00Z', items: [readinessItem('a', 'ready')] });
    await first;
    expect(store.readyAmong(cards)).toEqual([cards[2]]);
    expect(store.checkedAt()).toBe('2026-11-09T10:00:00Z');
  });

  it('clearing the lane supersedes a pending check even when its answer arrives last', async () => {
    const first = store.refresh(cards);
    await store.refresh([]);
    await answer({ items: [readinessItem('a', 'ready')] });
    await first;
    expect(store.readyAmong(cards)).toEqual([]);
    expect(store.loading()).toBe(false);
  });

  it('keeps a newer detail answer when the lane answers last and vice versa', async () => {
    const lane = store.refresh(cards);
    const oldLane = http.expectOne('/api/tasks/acceptance-readiness');
    const refusal = store.sequence();
    const detail = store.checkCard(cards[0]);
    await answer({ items: [readinessItem('a', 'ready')] });
    await detail;
    oldLane.flush({ checkedAtUtc: '2026-11-09T08:00:00Z', items: [
      readinessItem('a', 'review-concerns'), readinessItem('b', 'ready'),
    ] });
    await lane;
    expect.soft(store.readyAmong(cards).map(card => card.id)).toEqual(['a', 'b']);
    expect.soft(store.supersedes(cards[0], refusal)).toBe(true);

    const earlier = store.checkCard(cards[0]);
    const oldCard = http.expectOne('/api/tasks/acceptance-readiness');
    await check();
    oldCard.flush({ items: [readinessItem('a', 'review-concerns')] });
    await earlier;
    expect(store.itemFor(cards[0])?.readiness).toBe('ready');
  });

  it('settles both callers of the same card check only after the shared answer arrives', async () => {
    const first = store.checkCard(cards[0]);
    const read = vi.fn(() => store.itemFor(cards[0])?.readiness);
    const second = store.checkCard(cards[0]).then(read);
    await Promise.resolve();
    expect.soft(read).not.toHaveBeenCalled();
    await answer({ items: [readinessItem('a', 'ready')] });
    await first;
    expect(await second).toBe('ready');
  });

  it('shares only the replacement check when a card reopens after the lane clears', async () => {
    const first = store.checkCard(cards[0]);
    const old = http.expectOne('/api/tasks/acceptance-readiness');
    await store.refresh([]);
    const reopened = store.checkCard(cards[0]);
    const replacement = http.expectOne('/api/tasks/acceptance-readiness');
    old.flush({ items: [readinessItem('a', 'review-concerns')] });
    await first;
    expect(store.itemFor(cards[0])).toBeNull();

    const concurrent = store.checkCard(cards[0]);
    http.expectNone('/api/tasks/acceptance-readiness');
    replacement.flush({ items: [readinessItem('a', 'ready')] });
    await Promise.all([reopened, concurrent]);
    expect(store.itemFor(cards[0])?.readiness).toBe('ready');
  });

  it('checks a reopened card again when a lane answer superseded its pending activity check', async () => {
    const first = store.ensure(cards[0]);
    const old = http.expectOne('/api/tasks/acceptance-readiness');
    const lane = store.refresh([cards[1]]);
    await answer({ items: [readinessItem('b', 'ready')] });
    await lane;
    const reopened = store.ensure(cards[0]);
    await answer({ items: [readinessItem('a', 'ready')] });
    await reopened;
    old.flush({ items: [readinessItem('a', 'review-concerns')] });
    await first;
    expect(store.itemFor(cards[0])?.readiness).toBe('ready');
  });

  it('does not restore a card cleared by a more recent empty detail answer', async () => {
    const lane = store.refresh(cards);
    const old = http.expectOne('/api/tasks/acceptance-readiness');
    const detail = store.checkCard(cards[0]);
    await answer({ items: [] });
    await detail;
    old.flush({ checkedAtUtc: '2026-11-09T08:00:00Z', items: [readinessItem('a', 'ready')] });
    await lane;
    expect(store.itemFor(cards[0])).toBeNull();
  });

  it('keeps a slow batch status request alive across poll ticks', async () => {
    await check();
    vi.useFakeTimers();
    try {
      const progress = new Subject<BatchMoveJobResponse>();
      tasks.startBatchMove.mockReturnValue(of(batch([])));
      tasks.getBatchMove.mockReturnValue(progress);
      const done = store.acceptReady([cards[0]], [cards[0]]);
      await vi.advanceTimersByTimeAsync(800);
      expect(tasks.getBatchMove).toHaveBeenCalledTimes(1);
      expect(store.accepting()).toBe(true);
      progress.next(batch([{ index: 0, jobId: 'a', status: 'moved', message: null, durationMs: 1 }]));
      await done;
      expect(store.results()[0].accepted).toBe(true);
      expect(store.accepting()).toBe(false);
    } finally {
      vi.useRealTimers();
    }
  });

  it('accepts ready cards through the batch move and reports each result', async () => {
    await check();
    tasks.startBatchMove.mockReturnValue(of(batch([])));
    tasks.getBatchMove.mockReturnValue(of(batch([
      { index: 0, jobId: 'a', status: 'moved', message: null, durationMs: 1 },
      { index: 1, jobId: 'c', status: 'integration-failed', message: 'Acceptance refused: integrated-unverified.', durationMs: 1 },
    ])));

    const done = store.acceptReady(cards, cards);
    await vi.waitFor(() => expect(store.results().length).toBe(2));
    await answer({ items: [readinessItem('b', 'review-concerns'), readinessItem('c', 'integrated-unverified')] });
    await done;

    expect(tasks.startBatchMove).toHaveBeenCalledWith([
      { jobId: 'a', watchPath: '/tmp/watch', targetState: '6-completed' },
      { jobId: 'c', watchPath: '/tmp/watch', targetState: '6-completed' },
    ]);
    expect(store.results()).toEqual([
      { jobId: 'a', title: 'Card a', accepted: true, message: 'Moved to Accepted' },
      { jobId: 'c', title: 'Card c', accepted: false, message: 'Acceptance refused: integrated-unverified.' },
    ]);
    expect(store.itemFor(cards[2])?.readiness).toBe('integrated-unverified');
    expect(store.accepting()).toBe(false);
  });

  it('sends nothing when no shown card is ready', async () => {
    await check();
    await store.acceptReady([cards[1]], cards);
    expect(tasks.startBatchMove).not.toHaveBeenCalled();
  });

  it('reports every card as refused when the batch cannot start', async () => {
    await check();
    tasks.startBatchMove.mockReturnValue(throwError(() => ({ error: { message: 'attention-lease-required' } })));

    const done = store.acceptReady(cards, cards);
    await vi.waitFor(() => expect(store.results().length).toBe(2));
    await answer({ items: [] });
    await done;

    expect(store.results().every(result => !result.accepted && result.message === 'attention-lease-required')).toBe(true);
  });

  it('sends a round only after confirmation, with the edited prompt and the result ref', async () => {
    await check();
    store.openRound(cards[0]);
    expect(store.roundDraft()).toBeNull();

    store.openRound(cards[1]);
    expect(store.roundDraft()?.item.round?.baseRef).toBe('refs/heads/runner/r1/AGT-1');
    expect(tasks.continueJob).not.toHaveBeenCalled();

    tasks.continueJob.mockReturnValue(of({ status: 'queued' }));
    const sent = await store.sendRound('  Fix the reason line.  ', 'refs/heads/runner/r1/AGT-1');

    expect(sent).toBe(true);
    expect(tasks.continueJob).toHaveBeenCalledWith('b', 'Fix the reason line.', '/tmp/watch',
      undefined, undefined, undefined, undefined, undefined,
      'Close the gap that refused the acceptance of this card.', 'refs/heads/runner/r1/AGT-1');
    expect(store.roundDraft()).toBeNull();
  });

  it.each(['success', 'failure'])('isolates a replacement draft from a late round %s', async outcome => {
    const load = store.refresh(cards);
    await answer({ items: [readinessItem('a', 'review-concerns'), readinessItem('b', 'review-concerns')] });
    await load;
    const response = new Subject<void>();
    tasks.continueJob.mockReturnValue(response);
    store.openRound(cards[0]);
    const before = store.sequence();
    const sent = store.sendRound('Fix a.', '');
    store.closeRound();
    store.openRound(cards[1], 'detail');
    const replacement = store.roundDraft();
    expect(replacement?.job.id).toBe('b');
    if (outcome === 'success') response.next();
    else response.error(new Error('Card a was refused.'));

    expect(await sent).toBe(outcome === 'success');
    expect(store.roundDraft()).toBe(replacement);
    expect(store.roundError()).toBeNull();
    expect(store.supersedes(cards[0], before)).toBe(outcome === 'success');
    expect(store.supersedes(cards[1], before)).toBe(false);
  });

  it('keeps the draft open and shows the refusal when the continue route refuses', async () => {
    await check();
    store.openRound(cards[1]);
    tasks.continueJob.mockReturnValue(throwError(() => ({ error: { error: 'base-ref-not-on-card', message: 'base-ref-not-on-card: not a result ref of this card.' } })));

    expect(await store.sendRound('Fix it.', 'refs/heads/other')).toBe(false);
    expect(store.roundDraft()).not.toBeNull();
    expect(store.roundError()).toBe('base-ref-not-on-card: not a result ref of this card.');
  });

  it('checks one open card and merges its answer without touching the lane answers (AGT-3830)', async () => {
    await check();
    const lane = store.itemFor(cards[0]);
    const open = reviewCard('d');
    const done = store.checkCard(open);
    void store.checkCard(open);
    const request = http.expectOne('/api/tasks/acceptance-readiness');
    expect(request.request.body).toEqual({ items: [{ jobId: 'd', watchPath: '/tmp/watch' }] });
    request.flush({ checkedAtUtc: '2026-11-16T10:00:00Z', counts: {}, items: [readinessItem('d', 'review-concerns')] });
    await done;
    expect(store.itemFor(open)?.readiness).toBe('review-concerns');
    expect(store.itemFor(cards[0])).toBe(lane);
  });

  it('asks for the open card once per activity when no lane check covered it (F12)', async () => {
    const done = store.ensure(cards[0]);
    const request = http.expectOne('/api/tasks/acceptance-readiness');
    expect(request.request.body).toEqual({ items: [{ jobId: 'a', watchPath: '/tmp/watch' }] });
    request.flush({ checkedAtUtc: '2026-11-09T10:00:00Z', counts: {},
      items: [readinessItem('a', 'no-content-verdict', { headline: 'No content verdict' })] });
    await done;

    expect(store.itemFor(cards[0])?.readiness).toBe('no-content-verdict');
    // The lane grouping waits for its own check.
    expect(store.checked()).toBe(false);
    await store.ensure(cards[0]);
    http.expectNone('/api/tasks/acceptance-readiness');
  });

  it('asks a failed card again only after its next activity', async () => {
    const done = store.ensure(cards[1]);
    http.expectOne('/api/tasks/acceptance-readiness').flush('down', { status: 503, statusText: 'Unavailable' });
    await done;
    await store.ensure(cards[1]);
    http.expectNone('/api/tasks/acceptance-readiness');

    void store.ensure({ ...cards[1], lastActivity: '2026-11-09T11:00:00Z' });
    http.expectOne('/api/tasks/acceptance-readiness').flush([]);
    expect(store.itemFor(cards[1])).toBeNull();
  });

  it('does not ask for a card outside Human Review', async () => {
    await store.ensure(reviewCard('d', { state: '2-ready' }));
    http.expectNone('/api/tasks/acceptance-readiness');
  });

  it('does not check a card outside Human Review (AGT-3830)', async () => {
    await store.checkCard(reviewCard('e', { state: '2-ready' }));
    http.expectNone('/api/tasks/acceptance-readiness');
  });

  it('checks one card for its detail without grouping the lane (AGT-3867)', async () => {
    const done = store.checkCard(cards[1]);
    await answer({ items: [readinessItem('b', 'review-concerns')] });
    await done;
    expect(store.itemFor(cards[1])?.readiness).toBe('review-concerns');
    expect(store.checked()).toBe(false);
  });

  it('hands a round draft only to the host that opened it (AGT-3867)', async () => {
    await check();
    store.openRound(cards[1], 'detail');
    expect(store.draftFor('detail')?.job.id).toBe('b');
    expect(store.draftFor('board')).toBeNull();
  });
});
