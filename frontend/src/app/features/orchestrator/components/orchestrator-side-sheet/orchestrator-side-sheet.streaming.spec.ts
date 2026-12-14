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
