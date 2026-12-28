import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { NEVER, Subject, of, throwError } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { JobsHubClient } from '../../../../services/jobs-hub-client.service';
import { TaskService } from '../../../../services/task.service';
import { OrchestratorChatActivityService, OrchestratorChatTurnStreamStore, type LiveChatTurn } from '../../../orchestrator';
import { RoundAskService } from './round-ask.service';

const CHAT = 'project:P';
const member = { id: 'TMI-1', name: 'Jordan', page: 'quality-lead', pageTitle: 'Morning round: Jordan, Quality lead' };
const body = { text: 'Why?', recipient: { instanceId: 'TMI-1' } };
const queued = { id: 'q1', queuedAt: '2026-12-28T08:00:00Z', request: { text: 'Why?' } };
const answered = { id: 'r1', role: 'orchestrator', ts: '2026-12-28T08:02:00Z', text: 'So.', mark: { mark: 'unknown', sources: [] } };

describe('RoundAskService', () => {
  const ended = new Subject<LiveChatTurn>();
  const connected = signal(false);
  const tasks = {
    listOrchestratorChatFollowUps: vi.fn(), queueOrchestratorChatFollowUp: vi.fn(), sendOrchestratorChatByContext: vi.fn(),
    removeOrchestratorChatFollowUp: vi.fn(), sendOrchestratorChatFollowUpNow: vi.fn(), getOrchestratorChatByContext: vi.fn(),
  };
  const stream = { ended, begin: vi.fn(), stop: vi.fn(), replayRunning: vi.fn(), turnsFor: () => [] };
  const activity = { start: vi.fn() };
  let service: RoundAskService;
  const first = () => service.of(CHAT, member.page)[0];
  const second = () => vi.advanceTimersByTimeAsync(1_000);
  const queue = (runningTurnId: string | null, items = [queued]) => tasks.listOrchestratorChatFollowUps.mockReturnValue(of({ contextKey: CHAT, items, runningTurnId }));
  const chat = (...turns: object[]) => tasks.getOrchestratorChatByContext.mockReturnValue(of({ project: 'P', turns }));
  const end = (status: string, more: object = {}) => ended.next({ contextKey: CHAT, turnId: 't1', status, steps: [], messages: ['Written.'], draft: '', replyTurnId: 'r1', error: null, ...more } as unknown as LiveChatTurn);

  beforeEach(() => {
    vi.useFakeTimers();
    vi.resetAllMocks();
    connected.set(false);
    tasks.sendOrchestratorChatByContext.mockReturnValue(of({ contextKey: CHAT, turnId: 't1', status: 'running' }));
    tasks.queueOrchestratorChatFollowUp.mockReturnValue(of({ contextKey: CHAT, item: queued, startedTurnId: null }));
    queue(null, []);
    chat(answered);
    TestBed.configureTestingModule({ providers: [
      provideZonelessChangeDetection(), RoundAskService, { provide: TaskService, useValue: tasks }, { provide: JobsHubClient, useValue: { connected } },
      { provide: OrchestratorChatTurnStreamStore, useValue: stream }, { provide: OrchestratorChatActivityService, useValue: activity },
    ] });
    service = TestBed.inject(RoundAskService);
  });
  afterEach(() => {
    TestBed.resetTestingModule();
    vi.useRealTimers();
  });

  it('starts a turn of the project chat and reads its stored answer', async () => {
    await service.ask(CHAT, member, body);
    expect(tasks.sendOrchestratorChatByContext).toHaveBeenCalledWith(CHAT, body);
    expect(activity.start).toHaveBeenCalledWith(CHAT);
    expect(stream.begin).toHaveBeenCalledWith(CHAT, 't1');
    await service.ask(CHAT, member, body);
    expect(service.of(CHAT, member.page), 'one open question per page').toHaveLength(1);
    end('completed');
    await second();
    expect(first()).toMatchObject({ state: 'answered', reply: answered, unread: false });
  });

  it('reads the events without a live connection, and seldom with one', async () => {
    await service.ask(CHAT, member, body);
    await second();
    expect(stream.replayRunning).toHaveBeenCalledTimes(1);
    connected.set(true);
    stream.replayRunning.mockClear();
    for (let at = 0; at < 5; at++) await second();
    expect(stream.replayRunning).toHaveBeenCalledTimes(1);
    end('completed');
    stream.replayRunning.mockClear();
    for (let at = 0; at < 10; at++) await second();
    expect(stream.replayRunning, 'nothing is read when no question is open').not.toHaveBeenCalled();
  });

  it('says that the mark is unread when the chat cannot be read, and reads it again', async () => {
    await service.ask(CHAT, member, body);
    tasks.getOrchestratorChatByContext.mockReturnValue(throwError(() => ({ status: 500 })));
    end('completed');
    await second();
    expect(first()).toMatchObject({ state: 'answered', reply: null, unread: true });
    chat(answered);
    await service.readAgain(first());
    expect(first()).toMatchObject({ reply: answered, unread: false });
  });

  it('shows the words of the chat for a failed turn', async () => {
    await service.ask(CHAT, member, body);
    chat({ ...answered, errorMessage: 'The model is busy.' });
    end('failed', { error: 'exit 1' });
    await second();
    expect(first()).toMatchObject({ state: 'failed', error: 'The model is busy.' });
  });

  it('queues behind a running answer and follows its own turn', async () => {
    queue('t0');
    await service.ask(CHAT, member, body);
    expect(tasks.sendOrchestratorChatByContext).not.toHaveBeenCalled();
    expect(first()).toMatchObject({ state: 'waiting', stuck: false });
    await second();
    expect(first().state).toBe('waiting');
    queue('t1', []);
    chat();
    await second();
    expect(stream.begin).toHaveBeenCalledWith(CHAT, 't1');
    expect(first().state).toBe('running');
  });

  it('calls the queue stuck only after a second read without a running turn', async () => {
    queue('t0');
    await service.ask(CHAT, member, body);
    queue(null);
    await second();
    expect(first().stuck).toBe(false);
    await second();
    expect(first().stuck).toBe(true);
    tasks.sendOrchestratorChatFollowUpNow.mockReturnValue(of({ contextKey: CHAT, turnId: 't1', status: 'running', stoppedTurnId: null }));
    await service.sendNow(first());
    expect(first()).toMatchObject({ state: 'running', stuck: false, turnId: 't1' });
  });

  it('says when a waiting question vanished', async () => {
    queue('t0');
    await service.ask(CHAT, member, body);
    queue(null, []);
    chat();
    await second();
    expect(first().state).toBe('waiting');
    await second();
    expect(first()).toMatchObject({ state: 'failed', error: 'The question is no longer in the queue of the chat.' });
  });

  it('gives the text back when the person takes the question back', async () => {
    queue('t0');
    await service.ask(CHAT, member, body);
    tasks.removeOrchestratorChatFollowUp.mockReturnValue(throwError(() => ({ status: 500, error: { error: 'Not now.' } })));
    await service.takeBack(first());
    expect(first()).toMatchObject({ state: 'waiting', error: 'Not now.' });
    tasks.removeOrchestratorChatFollowUp.mockReturnValue(of(null));
    await service.takeBack(first());
    expect(service.of(CHAT, member.page)).toEqual([]);
    expect(service.draft(CHAT, member.page)).toBe('Why?');
  });

  it('keeps a refused question to try it again', async () => {
    tasks.sendOrchestratorChatByContext.mockReturnValueOnce(throwError(() => ({ status: 409, error: { error: 'Used up.' } })));
    await service.ask(CHAT, member, body);
    expect(first()).toMatchObject({ state: 'unsent', error: 'Used up.' });
    service.again(first());
    await second();
    expect(service.of(CHAT, member.page).map(ask => ask.state)).toEqual(['running']);
  });

  it('stops reading when the person leaves the round', async () => {
    await service.ask(CHAT, member, body);
    tasks.getOrchestratorChatByContext.mockReturnValue(NEVER);
    TestBed.resetTestingModule();
    await second();
    expect(stream.replayRunning).not.toHaveBeenCalled();
  });
});
