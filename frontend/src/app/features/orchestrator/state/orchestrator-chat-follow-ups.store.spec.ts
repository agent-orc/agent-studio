import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { JobsHubClient } from '../../../services/jobs-hub-client.service';
import type { OrchestratorChatTurnStreamEvent } from '../models/orchestrator.model';
import { OrchestratorChatActivityService } from './orchestrator-chat-activity.service';
import { OrchestratorChatFollowUpStore, type FollowUpSendBody } from './orchestrator-chat-follow-ups.store';
import { OrchestratorChatTurnStreamStore } from './orchestrator-chat-turn-stream.store';

const CONTEXT = 'project:Demo App';
const BASE = '/api/runner/project:Demo%20App/orchestrator-chat';
const FOLLOW_UPS = `${BASE}/follow-ups`;

function serverItem(id: string, text: string) {
  return { id, queuedAt: '2026-12-19T10:00:00Z', request: { text } };
}

function body(text: string): FollowUpSendBody {
  return { text, navigationContext: null, model: 'gpt-6.2-sol', thinkingLevel: null, selectionSource: 'inherited' };
}

function event(turnId: string, seq: number, type: OrchestratorChatTurnStreamEvent['type']): OrchestratorChatTurnStreamEvent {
  return { type, contextKey: CONTEXT, turnId, seq, at: `2026-12-19T10:00:0${seq}Z`, label: `event ${seq}` };
}

/** Stands in for the hub socket: tests push turn events by hand. */
class FakeHub {
  readonly handlers = new Set<(event: OrchestratorChatTurnStreamEvent) => void>();
  onOrchestratorChatTurnEvent(handler: (event: OrchestratorChatTurnStreamEvent) => void) {
    this.handlers.add(handler);
    return () => this.handlers.delete(handler);
  }
  onReconnected() { return () => undefined; }
  push(item: OrchestratorChatTurnStreamEvent) { for (const handler of this.handlers) handler(item); }
}

/**
 * CH-6: the composer's follow-up outputs reach the queue routes, the list
 * mirrors the server-side queue, and every turn the queue or Send now
 * starts is followed by the turn stream.
 */
describe('OrchestratorChatFollowUpStore', () => {
  let store: OrchestratorChatFollowUpStore;
  let turns: OrchestratorChatTurnStreamStore;
  let activity: OrchestratorChatActivityService;
  let http: HttpTestingController;
  let hub: FakeHub;

  beforeEach(() => {
    hub = new FakeHub();
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: JobsHubClient, useValue: hub },
      ],
    });
    store = TestBed.inject(OrchestratorChatFollowUpStore);
    turns = TestBed.inject(OrchestratorChatTurnStreamStore);
    activity = TestBed.inject(OrchestratorChatActivityService);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  it('reads a reply without a list as an empty queue', () => {
    store.load(CONTEXT);
    http.expectOne(FOLLOW_UPS).flush({ items: [serverItem('f1', 'Then the tests')], runningTurnId: null });
    expect(store.itemsFor(CONTEXT)).toHaveLength(1);

    store.load(CONTEXT);
    http.expectOne(FOLLOW_UPS).flush({});
    expect(store.itemsFor(CONTEXT)).toEqual([]);
  });

  function runTurn(turnId: string) {
    activity.start(CONTEXT);
    turns.begin(CONTEXT, turnId);
    http.expectOne(`${BASE}/turns/${turnId}/events?after=0`)
      .flush({ contextKey: CONTEXT, turnId, status: 'running', lastSeq: 0, droppedEvents: 0, events: [] });
  }

  function flushEventsOf(turnId: string) {
    http.expectOne(`${BASE}/turns/${turnId}/events?after=0`)
      .flush({ contextKey: CONTEXT, turnId, status: 'running', lastSeq: 0, droppedEvents: 0, events: [] });
  }

  it('posts a queued message, shows it as waiting, then as the stored item', () => {
    store.queue(CONTEXT, { id: 'fu-local-1', text: 'Also check the docs.' }, body('Also check the docs.'));
    expect(store.itemsFor(CONTEXT)).toEqual([
      expect.objectContaining({ id: 'fu-local-1', text: 'Also check the docs.', delivery: 'waiting' }),
    ]);

    const post = http.expectOne(FOLLOW_UPS);
    expect(post.request.method).toBe('POST');
    expect(post.request.body).toEqual(body('Also check the docs.'));
    post.flush({ contextKey: CONTEXT, item: serverItem('srv-1', 'Also check the docs.'), startedTurnId: null });

    expect(store.itemsFor(CONTEXT)).toEqual([
      { id: 'srv-1', text: 'Also check the docs.', queuedAt: '2026-12-19T10:00:00Z', delivery: 'queued' },
    ]);
  });

  it('follows the turn the queue route started when no turn ran any more', () => {
    store.queue(CONTEXT, { id: 'fu-local-1', text: 'Late message' }, body('Late message'));
    http.expectOne(FOLLOW_UPS)
      .flush({ contextKey: CONTEXT, item: serverItem('srv-1', 'Late message'), startedTurnId: 'turn-2' });

    expect(store.itemsFor(CONTEXT)).toEqual([]);
    expect(activity.pendingContextKeys().has(CONTEXT)).toBe(true);
    flushEventsOf('turn-2');
    expect(turns.running(CONTEXT)?.turnId).toBe('turn-2');
  });

  it('marks a refused message not delivered and posts it again, edited, on Send again', () => {
    store.queue(CONTEXT, { id: 'fu-local-1', text: 'Too many' }, body('Too many'));
    http.expectOne(FOLLOW_UPS).flush({ error: 'At most 20 messages can wait for one chat.' },
      { status: 409, statusText: 'Conflict' });
    expect(store.itemsFor(CONTEXT)).toEqual([expect.objectContaining({
      id: 'fu-local-1', delivery: 'not-delivered', reason: 'At most 20 messages can wait for one chat.',
    })]);

    store.edit(CONTEXT, { id: 'fu-local-1', text: 'Fewer now' });
    store.retry(CONTEXT, 'fu-local-1');

    const again = http.expectOne(FOLLOW_UPS);
    expect(again.request.body.text).toBe('Fewer now');
    again.flush({ contextKey: CONTEXT, item: serverItem('srv-2', 'Fewer now'), startedTurnId: null });
    expect(store.itemsFor(CONTEXT).map(item => item.id)).toEqual(['srv-2']);
  });

  it('edits and removes stored messages through their routes', () => {
    store.load(CONTEXT);
    http.expectOne(FOLLOW_UPS).flush({
      contextKey: CONTEXT, items: [serverItem('srv-1', 'First'), serverItem('srv-2', 'Second')], runningTurnId: null,
    });

    store.edit(CONTEXT, { id: 'srv-1', text: 'First, edited' });
    const put = http.expectOne(`${FOLLOW_UPS}/srv-1`);
    expect(put.request.method).toBe('PUT');
    expect(put.request.body).toEqual({ text: 'First, edited' });
    put.flush(serverItem('srv-1', 'First, edited'));

    store.remove(CONTEXT, 'srv-2');
    const remove = http.expectOne(`${FOLLOW_UPS}/srv-2`);
    expect(remove.request.method).toBe('DELETE');
    remove.flush(null, { status: 204, statusText: 'No Content' });

    expect(store.itemsFor(CONTEXT).map(item => [item.id, item.text])).toEqual([['srv-1', 'First, edited']]);
  });

  it('reads the queue again when removing a message that was already sent', () => {
    store.load(CONTEXT);
    http.expectOne(FOLLOW_UPS).flush({ contextKey: CONTEXT, items: [serverItem('srv-1', 'Gone')], runningTurnId: null });

    store.remove(CONTEXT, 'srv-1');
    http.expectOne(`${FOLLOW_UPS}/srv-1`).flush({ error: 'The queued message was already sent or removed.' },
      { status: 404, statusText: 'Not Found' });
    http.expectOne(FOLLOW_UPS).flush({ contextKey: CONTEXT, items: [], runningTurnId: 'turn-2' });

    expect(store.itemsFor(CONTEXT)).toEqual([]);
    flushEventsOf('turn-2');
  });

  it('Send now empties the queue and keeps the context busy across the stopped turn', () => {
    runTurn('turn-1');
    store.load(CONTEXT);
    http.expectOne(FOLLOW_UPS).flush({
      contextKey: CONTEXT, items: [serverItem('srv-1', 'Queued earlier'), serverItem('srv-2', 'Do this now')],
      runningTurnId: 'turn-1',
    });

    store.sendNow(CONTEXT, 'srv-2');
    const sendNow = http.expectOne(`${FOLLOW_UPS}/srv-2/send-now`);
    expect(sendNow.request.method).toBe('POST');
    sendNow.flush({ contextKey: CONTEXT, turnId: 'turn-2', status: 'running', stoppedTurnId: 'turn-1' });
    flushEventsOf('turn-2');
    expect(store.itemsFor(CONTEXT)).toEqual([]);

    // The stopped turn ends after the Send now turn started: the context stays busy.
    hub.push(event('turn-1', 1, 'turn.stopped'));
    http.expectOne(FOLLOW_UPS).flush({ contextKey: CONTEXT, items: [], runningTurnId: 'turn-2' });
    expect(turns.running(CONTEXT)?.turnId).toBe('turn-2');
    expect(activity.pendingContextKeys().has(CONTEXT)).toBe(true);

    hub.push(event('turn-2', 1, 'turn.finished'));
    http.expectOne(FOLLOW_UPS).flush({ contextKey: CONTEXT, items: [], runningTurnId: null });
    expect(activity.pendingContextKeys().has(CONTEXT)).toBe(false);
  });

  it('steers on Enter when the running turn reports a steering CLI session (TM-12)', () => {
    runTurn('turn-1');
    expect(store.canSteer(CONTEXT)).toBe(false);
    hub.push({ ...event('turn-1', 1, 'turn.session'), status: 'steer' });
    expect(store.canSteer(CONTEXT)).toBe(true);

    store.steer(CONTEXT, { id: 'fu-local-1', text: 'Also cover the tests' }, body('Also cover the tests'));
    expect(store.itemsFor(CONTEXT)).toEqual([expect.objectContaining({ id: 'fu-local-1', delivery: 'waiting' })]);
    const post = http.expectOne(`${FOLLOW_UPS}/steer`);
    expect(post.request.method).toBe('POST');
    expect(post.request.body).toEqual(body('Also cover the tests'));
    post.flush({ contextKey: CONTEXT, item: { ...serverItem('srv-1', 'Also cover the tests'), delivery: 'in-turn' },
      startedTurnId: null });
    expect(store.itemsFor(CONTEXT)).toEqual([expect.objectContaining({ id: 'srv-1', delivery: 'in-turn' })]);

    // The CLI read it: the backend moved it into the transcript.
    hub.push({ ...event('turn-1', 2, 'follow-up.updated'), stepId: 'srv-1', status: 'delivered' });
    http.expectOne(FOLLOW_UPS).flush({ contextKey: CONTEXT, items: [], runningTurnId: 'turn-1', steer: true });
    expect(store.itemsFor(CONTEXT)).toEqual([]);
    expect(store.canSteer(CONTEXT)).toBe(true);
  });

  it('shows an undelivered message with its reason and posts it again on Send again', () => {
    store.load(CONTEXT);
    http.expectOne(FOLLOW_UPS).flush({
      contextKey: CONTEXT, runningTurnId: null, steer: false,
      items: [{ ...serverItem('srv-1', 'Lost'), delivery: 'not-delivered', deliveryReason: 'session-closed' }],
    });
    expect(store.itemsFor(CONTEXT)).toEqual([expect.objectContaining({
      id: 'srv-1', delivery: 'not-delivered', reason: 'session-closed',
    })]);

    store.retry(CONTEXT, 'srv-1');
    const remove = http.expectOne(`${FOLLOW_UPS}/srv-1`);
    expect(remove.request.method).toBe('DELETE');
    remove.flush(null, { status: 204, statusText: 'No Content' });
    const again = http.expectOne(FOLLOW_UPS);
    expect(again.request.body.text).toBe('Lost');
    again.flush({ contextKey: CONTEXT, item: serverItem('srv-2', 'Lost'), startedTurnId: 'turn-3' });
    expect(store.itemsFor(CONTEXT)).toEqual([]);
    flushEventsOf('turn-3');
  });

  it('removes only the entry Send now handed to a steering session and shows its delivery state', () => {
    runTurn('turn-1');
    store.load(CONTEXT);
    http.expectOne(FOLLOW_UPS).flush({
      contextKey: CONTEXT, items: [serverItem('srv-1', 'Later'), serverItem('srv-2', 'Steer now')],
      runningTurnId: 'turn-1', steer: true,
    });
    store.sendNow(CONTEXT, 'srv-2');
    http.expectOne(`${FOLLOW_UPS}/srv-2/send-now`).flush({
      contextKey: CONTEXT, turnId: 'turn-1', status: 'running', stoppedTurnId: null, sessionSend: true,
    });
    expect(store.itemsFor(CONTEXT).map(item => item.id)).toEqual(['srv-1']);
    http.expectOne(FOLLOW_UPS).flush({
      contextKey: CONTEXT, runningTurnId: 'turn-1', steer: true,
      items: [serverItem('srv-1', 'Later'), { ...serverItem('srv-2', 'Steer now'), delivery: 'in-turn' }],
    });
    expect(store.itemsFor(CONTEXT)).toEqual([
      expect.objectContaining({ id: 'srv-1' }),
      expect.objectContaining({ id: 'srv-2', delivery: 'in-turn' }),
    ]);
    expect(activity.pendingContextKeys().has(CONTEXT)).toBe(true);
  });

  it('follows the next turn the backend started when the running turn ended', () => {
    const stored: string[] = [];
    store.questionStored.subscribe(key => stored.push(key));
    runTurn('turn-1');
    store.load(CONTEXT);
    http.expectOne(FOLLOW_UPS).flush({
      contextKey: CONTEXT, items: [serverItem('srv-1', 'Next please')], runningTurnId: 'turn-1',
    });

    hub.push(event('turn-1', 1, 'turn.finished'));
    http.expectOne(FOLLOW_UPS).flush({ contextKey: CONTEXT, items: [], runningTurnId: 'turn-2' });
    flushEventsOf('turn-2');

    expect(store.itemsFor(CONTEXT)).toEqual([]);
    expect(turns.running(CONTEXT)?.turnId).toBe('turn-2');
    expect(activity.pendingContextKeys().has(CONTEXT)).toBe(true);

    // Its first event means the backend stored the question: the host reads it.
    hub.push(event('turn-2', 1, 'step.started'));
    TestBed.tick();
    expect(stored).toEqual([CONTEXT]);
  });
});
