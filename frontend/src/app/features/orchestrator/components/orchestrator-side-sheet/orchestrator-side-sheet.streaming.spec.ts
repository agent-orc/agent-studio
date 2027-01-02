import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import type { ChatSubmitEvent } from 'coding-agent-chat/core';
import { beforeEach, describe, expect, it } from 'vitest';
import type { OrchestratorChatTurnStreamEvent } from '../../models/orchestrator.model';
import { OrchestratorSideSheetComponent } from './orchestrator-side-sheet.component';

const CONTEXT = 'project:demo-project';
const ROUTE = '/api/runner/project:demo-project/orchestrator-chat';

function event(seq: number, type: OrchestratorChatTurnStreamEvent['type'], extra: Partial<OrchestratorChatTurnStreamEvent> = {}):
  OrchestratorChatTurnStreamEvent {
  return { type, contextKey: CONTEXT, turnId: 'turn-1', seq, at: `2026-12-14T08:00:0${seq}Z`, label: 'Answer', ...extra };
}

function page(events: OrchestratorChatTurnStreamEvent[], status = 'running') {
  return { contextKey: CONTEXT, turnId: 'turn-1', status, lastSeq: events.at(-1)?.seq ?? 0, droppedEvents: 0, events };
}

/** CH-3: the side sheet sends through the CH-1 turns route and renders the stream. */
describe('OrchestratorSideSheetComponent streamed turns', () => {
  beforeEach(() => sessionStorage.removeItem('atp.studio.orchestratorOpen.v1'));

  async function makeFixture() {
    await TestBed.configureTestingModule({
      imports: [OrchestratorSideSheetComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(OrchestratorSideSheetComponent);
    fixture.componentRef.setInput('projects', ['demo-project']);
    fixture.componentRef.setInput('composerContext', { project: 'demo-project', surface: 'Board' });
    fixture.componentInstance.activeProject.set('demo-project');
    fixture.detectChanges();
    return fixture;
  }

  it('shows live steps and text, offers Stop, and keeps a Stopped marker with the partial answer', async () => {
    const fixture = await makeFixture();
    const http = TestBed.inject(HttpTestingController);
    const component = fixture.componentInstance;
    const root = fixture.nativeElement as HTMLElement;

    await component.onSubmit({ text: 'Which cards are escalated?' } as ChatSubmitEvent);
    const send = http.expectOne(`${ROUTE}/turns`);
    expect(send.request.method).toBe('POST');
    expect(send.request.body.text).toBe('Which cards are escalated?');
    send.flush({ contextKey: CONTEXT, turnId: 'turn-1', status: 'running' });
    http.expectOne(request => request.url === `${ROUTE}/turns/turn-1/events`).flush(page([
      event(1, 'step.started', { stepId: 'item_1', kind: 'read', label: 'Read board digest' }),
      event(2, 'text.completed', { text: 'Five cards moved to Escalated' }),
    ]));
    fixture.detectChanges();
    await fixture.whenStable();

    expect(component.sending()).toBe(true);
    expect(root.querySelector('[data-testid="chat-stop"]')?.textContent).toContain('Stop');
    const step = root.querySelector('[data-testid="tool-burst-chip"]')!;
    expect(step.getAttribute('data-status')).toBe('running');
    // The library keeps the row collapsed; its details name the step.
    step.querySelector<HTMLButtonElement>('[data-testid="tool-burst-row"]')!.click();
    fixture.detectChanges();
    expect(step.querySelector('[data-testid="tool-burst-details"]')?.textContent).toContain('Read board digest');
    expect(root.querySelector('[data-testid="orchestrator-conversation"]')?.textContent).toContain('Five cards moved to Escalated');

    root.querySelector<HTMLButtonElement>('[data-testid="chat-stop"]')!.click();
    const stop = http.expectOne(`${ROUTE}/turns/turn-1/stop`);
    expect(stop.request.method).toBe('POST');
    stop.flush({ contextKey: CONTEXT, turnId: 'turn-1', status: 'stopped' });
    http.expectOne(request => request.url === `${ROUTE}/turns/turn-1/events`)
      .flush(page([event(3, 'turn.stopped', { status: 'stopped', replyTurnId: 'reply-1', label: 'Stopped' })], 'stopped'));
    http.expectOne(request => request.url === ROUTE && request.method === 'GET').flush({
      project: 'demo-project',
      turns: [
        { id: 'u1', ts: '2026-12-14T08:00:00Z', role: 'user', text: 'Which cards are escalated?' },
        { id: 'reply-1', ts: '2026-12-14T08:00:03Z', role: 'orchestrator', text: 'Five cards moved to Escalated' },
      ],
    });
    fixture.detectChanges();
    await fixture.whenStable();

    expect(component.sending()).toBe(false);
    expect(root.querySelector('[data-testid="chat-stop"]')).toBeNull();
    expect(root.querySelector('[data-testid="conversation-system-status"]')?.textContent).toContain('Stopped');
    expect(root.querySelector('[data-testid="orchestrator-conversation"]')?.textContent).toContain('Five cards moved to Escalated');
  });

  const question = { id: 'u1', ts: new Date(Date.now() - 60_000).toISOString(), role: 'user', text: 'Status?' };
  const answer = { id: 'reply-1', ts: new Date(Date.now() - 59_000).toISOString(), role: 'orchestrator', text: 'All clear' };

  function history(http: HttpTestingController) {
    return http.expectOne(request => request.url === ROUTE && request.method === 'GET');
  }

  async function endTurn(component: OrchestratorSideSheetComponent, http: HttpTestingController,
    type: 'turn.finished' | 'turn.stopped' = 'turn.finished') {
    await component.onSubmit({ text: question.text } as ChatSubmitEvent);
    http.expectOne(`${ROUTE}/turns`).flush({ contextKey: CONTEXT, turnId: 'turn-1', status: 'running' });
    const status = type === 'turn.stopped' ? 'stopped' : 'completed';
    http.expectOne(request => request.url === `${ROUTE}/turns/turn-1/events`).flush(page([
      event(1, 'text.completed', { text: answer.text }),
      event(2, type, { status, replyTurnId: answer.id }),
    ], status));
    return history(http);
  }

  it('keeps the newest transcript when a poll that started before the answer returns last', async () => {
    const component = (await makeFixture()).componentInstance;
    const http = TestBed.inject(HttpTestingController);
    component.refresh(true);
    const poll = history(http);
    const finished = await endTurn(component, http);
    finished.flush({ turns: [question, answer] });
    poll.flush({ turns: [] });
    expect(component.conversationEvents().map(row => row.id)).toEqual([question.id, answer.id]);
  });

  it('keeps the question beside the streamed answer across a failed history read until retry', async () => {
    const component = (await makeFixture()).componentInstance;
    const http = TestBed.inject(HttpTestingController);
    const finished = await endTurn(component, http);
    finished.flush(null, { status: 503, statusText: 'Offline' });
    expect(component.conversationEvents().map(row => row.kind)).toEqual(['message.user', 'message.orchestrator']);
    component.refresh();
    history(http).flush({ turns: [question, answer] });
    expect(component.conversationEvents().map(row => row.id)).toEqual([question.id, answer.id]);
  });

  it('keeps a second send when the stopped turn reads back its partial reply late', async () => {
    const component = (await makeFixture()).componentInstance;
    const http = TestBed.inject(HttpTestingController);
    const stopped = await endTurn(component, http, 'turn.stopped');
    await component.onSubmit({ text: 'Check the release' } as ChatSubmitEvent);
    http.expectOne(`${ROUTE}/turns`).flush({ contextKey: CONTEXT, turnId: 'turn-2', status: 'running' });
    stopped.flush({ turns: [question, answer] });
    expect(component.conversationEvents().at(-1)).toMatchObject({ kind: 'message.user', body: 'Check the release' });
  });

  it('keeps both identical prompts around a stopped reply when history arrives during the retry', async () => {
    const component = (await makeFixture()).componentInstance;
    const http = TestBed.inject(HttpTestingController);
    const stopped = await endTurn(component, http, 'turn.stopped');
    await component.onSubmit({ text: question.text } as ChatSubmitEvent);
    http.expectOne(`${ROUTE}/turns`).flush({ contextKey: CONTEXT, turnId: 'turn-2', status: 'running' });
    stopped.flush({ turns: [question, answer] });

    expect(component.conversationEvents()).toMatchObject([
      { id: question.id, body: question.text },
      { id: answer.id, body: answer.text },
      { kind: 'system.status', label: 'Stopped' },
      { kind: 'message.user', body: question.text },
    ]);

    http.expectOne(request => request.url === `${ROUTE}/turns/turn-2/events`).flush({
      ...page([event(1, 'turn.finished', { turnId: 'turn-2', status: 'completed', replyTurnId: 'reply-2' })], 'completed'),
      turnId: 'turn-2',
    });
    const retry = { ...question, id: 'u2', ts: new Date().toISOString() };
    const finalAnswer = { ...answer, id: 'reply-2', ts: retry.ts, text: 'Checked again' };
    history(http).flush({ turns: [question, answer, retry, finalAnswer] });
    expect(component.conversationEvents().map(row => row.id)).toEqual([
      question.id, answer.id, 'live:turn-1:stopped', retry.id, finalAnswer.id,
    ]);
  });

  it('keeps both questions in order when the same prompt is sent again and refused', async () => {
    const component = (await makeFixture()).componentInstance;
    const http = TestBed.inject(HttpTestingController);
    component.refresh();
    history(http).flush({ turns: [question, answer] });
    await component.onSubmit({ text: question.text } as ChatSubmitEvent);
    http.expectOne(`${ROUTE}/turns`).flush({ error: 'Quota refused' }, { status: 503, statusText: 'Unavailable' });
    expect(component.conversationEvents().map(row => row.kind)).toEqual([
      'message.user', 'message.orchestrator', 'message.user',
    ]);
  });

  it('keeps a draft in its thread while an answer arrives in another project', async () => {
    const fixture = await makeFixture();
    const component = fixture.componentInstance;
    const http = TestBed.inject(HttpTestingController);
    const open = async (project: string, turns: typeof question[] = []) => {
      fixture.componentRef.setInput('thread', {
        contextKey: `project:${project}`, kind: 'project', title: project, scopeLabel: project,
      });
      fixture.detectChanges();
      http.expectOne(request => request.url === `/api/runner/project:${project}/orchestrator-chat`).flush({ turns });
      fixture.detectChanges();
      await fixture.whenStable();
      return (fixture.nativeElement as HTMLElement).querySelector<HTMLTextAreaElement>('[data-testid="chat-input"]')!;
    };
    const input = await open('demo-project');
    await component.onSubmit({ text: question.text } as ChatSubmitEvent);
    http.expectOne(`${ROUTE}/turns`).flush({ contextKey: CONTEXT, turnId: 'turn-1', status: 'running' });
    const replay = http.expectOne(request => request.url === `${ROUTE}/turns/turn-1/events`);
    input.value = 'Unsent follow-up';
    input.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    expect((await open('other')).value).toBe('');
    replay.flush(page([event(1, 'text.completed', { text: answer.text }),
      event(2, 'turn.finished', { status: 'completed', replyTurnId: answer.id })], 'completed'));
    expect(component.conversationEvents()).toEqual([]);
    expect((await open('demo-project', [question, answer])).value).toBe('Unsent follow-up');
    expect(component.conversationEvents().map(row => row.kind)).toEqual(['message.user', 'message.orchestrator']);
  });

  it('keeps the context picker locked while a turn runs', async () => {
    const fixture = await makeFixture();
    const http = TestBed.inject(HttpTestingController);
    const component = fixture.componentInstance;

    await component.onSubmit({ text: 'Status?' } as ChatSubmitEvent);
    http.expectOne(`${ROUTE}/turns`).flush({ contextKey: CONTEXT, turnId: 'turn-1', status: 'running' });
    http.expectOne(request => request.url === `${ROUTE}/turns/turn-1/events`).flush(page([]));
    fixture.detectChanges();

    const root = fixture.nativeElement as HTMLElement;
    expect(root.querySelector<HTMLButtonElement>('[data-testid="chat-context-attachment-add"]')?.disabled).toBe(true);
  });
});
