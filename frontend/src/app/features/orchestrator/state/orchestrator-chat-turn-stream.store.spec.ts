import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { JobsHubClient } from '../../../services/jobs-hub-client.service';
import type { OrchestratorChatTurnStreamEvent } from '../models/orchestrator.model';
import { OrchestratorChatActivityService } from './orchestrator-chat-activity.service';
import {
  OrchestratorChatTurnStreamStore,
  UNKNOWN_TURN_ERROR,
  reduceTurnEvent,
  type LiveChatTurn,
} from './orchestrator-chat-turn-stream.store';

const CONTEXT = 'task:Demo App/DEMO-9';
const EVENTS_URL = '/api/runner/task:Demo%20App/DEMO-9/orchestrator-chat/turns/turn-1/events';
const STOP_URL = '/api/runner/task:Demo%20App/DEMO-9/orchestrator-chat/turns/turn-1/stop';

function event(seq: number, type: OrchestratorChatTurnStreamEvent['type'], extra: Partial<OrchestratorChatTurnStreamEvent> = {}):
  OrchestratorChatTurnStreamEvent {
  return {
    type, contextKey: CONTEXT, turnId: 'turn-1', seq,
    at: `2026-12-14T08:00:0${seq}Z`, label: `event ${seq}`, ...extra,
  };
}

function page(events: OrchestratorChatTurnStreamEvent[], status = 'running') {
  return { contextKey: CONTEXT, turnId: 'turn-1', status, lastSeq: events.at(-1)?.seq ?? 0, droppedEvents: 0, events };
}

/** Stands in for the hub socket: tests push events and reconnects by hand. */
class FakeHub {
  readonly eventHandlers = new Set<(event: OrchestratorChatTurnStreamEvent) => void>();
  readonly reconnectHandlers = new Set<() => void>();
  onOrchestratorChatTurnEvent(handler: (event: OrchestratorChatTurnStreamEvent) => void) {
    this.eventHandlers.add(handler);
    return () => this.eventHandlers.delete(handler);
  }
  onReconnected(handler: () => void) {
    this.reconnectHandlers.add(handler);
    return () => this.reconnectHandlers.delete(handler);
  }
  push(item: OrchestratorChatTurnStreamEvent) { for (const handler of this.eventHandlers) handler(item); }
  reconnect() { for (const handler of this.reconnectHandlers) handler(); }
}

describe('OrchestratorChatTurnStreamStore', () => {
  let store: OrchestratorChatTurnStreamStore;
  let http: HttpTestingController;
  let hub: FakeHub;
  let activity: OrchestratorChatActivityService;
  let ended: LiveChatTurn[];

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
    store = TestBed.inject(OrchestratorChatTurnStreamStore);
    http = TestBed.inject(HttpTestingController);
    activity = TestBed.inject(OrchestratorChatActivityService);
    ended = [];
    store.ended.subscribe(turn => ended.push(turn));
  });

  afterEach(() => http.verify());

  function begin(initial: OrchestratorChatTurnStreamEvent[] = []) {
    activity.start(CONTEXT);
    store.begin(CONTEXT, 'turn-1');
    const replay = http.expectOne(request => request.url === EVENTS_URL);
    expect(replay.request.params.get('after')).toBe('0');
    replay.flush(page(initial));
  }

  it('replays what the turn emitted before the hub caught up', () => {
    begin([event(1, 'step.started', { stepId: 'item_1', kind: 'read', label: 'Read board digest' })]);

    const turn = store.running(CONTEXT)!;
    expect(turn.lastSeq).toBe(1);
    expect(turn.steps).toEqual([expect.objectContaining({ stepId: 'item_1', label: 'Read board digest', status: 'running' })]);
  });

  it('applies hub events in order and ignores a duplicate seq', () => {
    begin([event(1, 'step.started', { stepId: 'item_1', kind: 'read' })]);

    hub.push(event(1, 'step.started', { stepId: 'item_1', kind: 'read' }));
    hub.push(event(2, 'step.completed', { stepId: 'item_1', kind: 'read', status: 'completed', label: 'Read board digest' }));
    hub.push(event(3, 'text.completed', { text: 'Five cards moved.' }));

    const turn = store.running(CONTEXT)!;
    expect(turn.steps).toHaveLength(1);
    expect(turn.steps[0]).toEqual(expect.objectContaining({ status: 'done', finishedAt: '2026-12-14T08:00:02Z' }));
    expect(turn.messages).toEqual(['Five cards moved.']);
    expect(turn.lastSeq).toBe(3);
  });

  it('reads the replay route when a hub event skips a seq, without duplicate rows', () => {
    begin();

    hub.push(event(1, 'step.started', { stepId: 'item_1' }));
    hub.push(event(3, 'step.started', { stepId: 'item_2' }));
    const replay = http.expectOne(request => request.url === EVENTS_URL);
    expect(replay.request.params.get('after')).toBe('1');
    replay.flush(page([event(2, 'step.completed', { stepId: 'item_1', status: 'completed' }), event(3, 'step.started', { stepId: 'item_2' })]));
    hub.push(event(3, 'step.started', { stepId: 'item_2' }));

    expect(store.running(CONTEXT)!.steps.map(step => step.stepId)).toEqual(['item_1', 'item_2']);
  });

  it('recovers a dropped hub connection through the replay route on reconnect', () => {
    begin([event(1, 'step.started', { stepId: 'item_1' })]);

    hub.reconnect();
    const replay = http.expectOne(request => request.url === EVENTS_URL);
    expect(replay.request.params.get('after')).toBe('1');
    replay.flush(page([
      event(2, 'text.completed', { text: 'Answer' }),
      event(3, 'turn.finished', { status: 'completed', replyTurnId: 'reply-1' }),
    ], 'completed'));

    expect(store.running(CONTEXT)).toBeNull();
    expect(ended).toHaveLength(1);
    expect(ended[0]).toEqual(expect.objectContaining({ status: 'completed', replyTurnId: 'reply-1' }));
    expect(ended[0].steps[0].status).toBe('done');
    expect(activity.pendingContextKeys().has(CONTEXT)).toBe(false);
  });

  it('replays a long answer once after a failed reconnect and a repeated delta', () => {
    const text = 'Transcript line\n'.repeat(16_384);
    begin([event(1, 'text.delta', { text: 'Start' })]);
    hub.reconnect();
    http.expectOne(request => request.url === EVENTS_URL).flush(null, { status: 503, statusText: 'Offline' });
    hub.reconnect();
    const replay = http.expectOne(request => request.url === EVENTS_URL);
    expect(replay.request.params.get('after')).toBe('1');
    replay.flush(page([
      event(1, 'text.delta', { text: 'Start' }),
      event(2, 'text.completed', { text }),
      event(3, 'turn.finished', { status: 'completed', replyTurnId: 'reply-1' }),
    ], 'completed'));
    expect(ended).toHaveLength(1);
    expect(ended[0].messages).toEqual([text]);
    expect(ended[0].draft).toBe('');
  });

  it('releases the composer when stopped before the first answer text', () => {
    begin([event(1, 'turn.stopped', { status: 'stopped' })]);
    expect(ended).toEqual([expect.objectContaining({ status: 'stopped', messages: [], draft: '' })]);
    expect(activity.pendingContextKeys().has(CONTEXT)).toBe(false);
  });

  it('stops through the stop route and ends on the stopped terminal event', () => {
    begin([event(1, 'text.completed', { text: 'Partial' })]);

    store.stop(CONTEXT);
    store.stop(CONTEXT);
    expect(store.running(CONTEXT)!.stopRequested).toBe(true);
    const stop = http.expectOne(STOP_URL);
    expect(stop.request.method).toBe('POST');
    stop.flush({ contextKey: CONTEXT, turnId: 'turn-1', status: 'stopped' });
    http.expectOne(request => request.url === EVENTS_URL)
      .flush(page([event(2, 'turn.stopped', { status: 'stopped', replyTurnId: 'reply-1' })], 'stopped'));

    expect(ended.map(turn => turn.status)).toEqual(['stopped']);
    expect(store.turnsFor(CONTEXT)[0].messages).toEqual(['Partial']);
  });

  it('ends a turn the backend no longer knows as failed', () => {
    begin();

    hub.reconnect();
    http.expectOne(request => request.url === EVENTS_URL)
      .flush({ error: 'Unknown chat turn.' }, { status: 404, statusText: 'Not Found' });

    expect(ended).toEqual([expect.objectContaining({ status: 'failed', error: UNKNOWN_TURN_ERROR })]);
  });

  it('ignores hub events of turns this browser did not start', () => {
    hub.push({ ...event(1, 'step.started'), turnId: 'other' });
    expect(store.turnsFor(CONTEXT)).toEqual([]);
  });

  it('announces a second-opinion change without treating it as a turn event (AGT-5103)', () => {
    begin();
    const updated: string[] = [];
    store.opinionUpdated.subscribe(key => updated.push(key));
    hub.push(event(0, 'opinion.updated', { turnId: 'DEC-DF-1' }));
    expect(updated).toEqual([CONTEXT]);
    expect(store.running(CONTEXT)?.lastSeq).toBe(0);
  });
});

describe('reduceTurnEvent', () => {
  const turn: LiveChatTurn = {
    contextKey: CONTEXT, turnId: 'turn-1', status: 'running', lastSeq: 0, acceptedAt: '2026-12-14T08:00:00Z',
    steps: [], messages: [], draft: '', textAt: null, replyTurnId: null, error: null, endedAt: null, stopRequested: false,
  };

  it('adds a step that Codex reports only once, as completed', () => {
    const next = reduceTurnEvent(turn, event(1, 'step.completed', { stepId: 'item_1', status: 'failed', kind: 'command' }));
    expect(next.steps).toEqual([expect.objectContaining({ stepId: 'item_1', status: 'failed', kind: 'command' })]);
  });

  it('shows a stored artifact version as a finished step row', () => {
    const next = reduceTurnEvent(turn, event(1, 'artifact.version', {
      stepId: 'artifact:pomodoro/v2', kind: 'artifact', status: 'completed', label: 'wrote pomodoro/v2',
    }));
    expect(next.steps).toEqual([expect.objectContaining({
      stepId: 'artifact:pomodoro/v2', label: 'wrote pomodoro/v2', kind: 'artifact', status: 'done',
    })]);
  });

    it('collects text deltas until the completed message replaces them', () => {
    const delta = reduceTurnEvent(turn, event(1, 'text.delta', { text: 'Fi' }));
    expect(delta.draft).toBe('Fi');
    const done = reduceTurnEvent(delta, event(2, 'text.completed', { text: 'Five' }));
    expect(done).toEqual(expect.objectContaining({ draft: '', messages: ['Five'], textAt: '2026-12-14T08:00:01Z' }));
  });

  it('records whether the turn runs in a CLI session that steers (TM-12)', () => {
    expect(reduceTurnEvent(turn, event(1, 'turn.session', { status: 'steer' })).canSteer).toBe(true);
    expect(reduceTurnEvent(turn, event(1, 'turn.session', { status: 'queue' })).canSteer).toBe(false);
    const update = reduceTurnEvent(turn, event(1, 'follow-up.updated', { stepId: 'fu-1', status: 'delivered' }));
    expect(update).toEqual({ ...turn, lastSeq: 1 });
  });

  it('settles running steps as failed when the turn failed', () => {
    const running = reduceTurnEvent(turn, event(1, 'step.started', { stepId: 'item_1' }));
    const failed = reduceTurnEvent(running, event(2, 'turn.failed', { status: 'failed', error: 'CLI error' }));
    expect(failed).toEqual(expect.objectContaining({ status: 'failed', error: 'CLI error' }));
    expect(failed.steps[0].status).toBe('failed');
  });
});
