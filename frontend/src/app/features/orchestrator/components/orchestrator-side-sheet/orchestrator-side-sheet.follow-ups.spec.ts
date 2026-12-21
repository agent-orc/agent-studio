import { afterEach, describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { OrchestratorSideSheetComponent } from './orchestrator-side-sheet.component';
import { OrchestratorChatActivityService } from '../../state/orchestrator-chat-activity.service';
import { OrchestratorChatTurnStreamStore } from '../../state/orchestrator-chat-turn-stream.store';

const CONTEXT = 'project:demo-project';
const FOLLOW_UPS = '/api/runner/project:demo-project/orchestrator-chat/follow-ups';

/**
 * TM-12 (AGT-5167): the composer learns from the running turn whether Enter
 * steers, and a steered message goes to the steer route while Tab keeps the
 * queue route. Drives the component's public signals and handlers like the
 * pin spec, without a full host render.
 */
describe('OrchestratorSideSheetComponent · steer and queue follow-ups', () => {
  afterEach(() => TestBed.resetTestingModule());

  async function makeFixture() {
    await TestBed.configureTestingModule({
      imports: [OrchestratorSideSheetComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    }).compileComponents();
    const fixture = TestBed.createComponent(OrchestratorSideSheetComponent);
    fixture.componentInstance.activeProject.set('demo-project');
    return { component: fixture.componentInstance, http: TestBed.inject(HttpTestingController) };
  }

  function runTurn(http: HttpTestingController, status: 'steer' | 'queue') {
    TestBed.inject(OrchestratorChatActivityService).start(CONTEXT);
    TestBed.inject(OrchestratorChatTurnStreamStore).begin(CONTEXT, 'turn-1');
    http.expectOne(request => request.url.endsWith('/orchestrator-chat/turns/turn-1/events')).flush({
      contextKey: CONTEXT, turnId: 'turn-1', status: 'running', lastSeq: 1, droppedEvents: 0,
      events: [{ type: 'turn.session', contextKey: CONTEXT, turnId: 'turn-1', seq: 1, at: '2026-12-21T10:00:00Z',
        label: 'Session', status }],
    });
  }

  async function nextPost(http: HttpTestingController, url: string) {
    for (let attempt = 0; attempt < 50; attempt++) {
      const [request] = http.match(candidate => candidate.method === 'POST' && candidate.url === url);
      if (request) return request;
      await new Promise(resolve => setTimeout(resolve, 0));
    }
    throw new Error(`No POST to ${url}`);
  }

  it('offers steer only while the running turn reports a steering session', async () => {
    const { component, http } = await makeFixture();
    expect(component.followUpCapabilities()).toEqual({ steer: false, queue: true, interrupt: false });

    runTurn(http, 'steer');
    expect(component.followUpCapabilities()).toEqual({ steer: true, queue: true, interrupt: true });
  });

  it('keeps Enter on the queue when the running turn runs one-shot', async () => {
    const { component, http } = await makeFixture();
    runTurn(http, 'queue');
    expect(component.followUpCapabilities()).toEqual({ steer: false, queue: true, interrupt: true });
  });

  it('posts a steered message to the steer route and a queued one to the queue route', async () => {
    const { component, http } = await makeFixture();
    runTurn(http, 'steer');

    void component.onFollowUp({ id: 'fu-1', text: 'Also cover the tests' }, true);
    const steer = await nextPost(http, `${FOLLOW_UPS}/steer`);
    expect(steer.request.body.text).toBe('Also cover the tests');
    steer.flush({ contextKey: CONTEXT, item: { id: 'srv-1', queuedAt: '2026-12-21T10:00:01Z',
      request: { text: 'Also cover the tests' }, delivery: 'in-turn' }, startedTurnId: null });
    expect(component.queuedFollowUps()).toEqual([expect.objectContaining({ id: 'srv-1', delivery: 'in-turn' })]);

    void component.onFollowUp({ id: 'fu-2', text: 'After this turn' });
    const queue = await nextPost(http, FOLLOW_UPS);
    expect(queue.request.body.text).toBe('After this turn');
  });
});
