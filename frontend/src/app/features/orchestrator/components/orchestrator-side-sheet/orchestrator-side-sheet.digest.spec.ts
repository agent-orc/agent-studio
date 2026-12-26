import { provideZonelessChangeDetection } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { By } from '@angular/platform-browser';
import { provideRouter } from '@angular/router';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { OrchestratorContextDigest } from '../../models/orchestrator.model';
import { OrchestratorSideSheetComponent } from './orchestrator-side-sheet.component';
import { of } from 'rxjs';
import { ChatArtifactsService } from '../../../../services/chat-artifacts.service';
import { OrchestratorChatWaitingComponent } from '../orchestrator-chat-waiting/orchestrator-chat-waiting.component';
import { ChatComponent } from 'coding-agent-chat/composer';

describe('OrchestratorSideSheetComponent · ORCH-1 context digest', () => {
  beforeEach(() => {
    sessionStorage.removeItem('atp.studio.orchestratorOpen.v1');
    // Keep the waiting child's interval from issuing a read during verify().
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] });
  });
  afterEach(() => {
    TestBed.resetTestingModule();
    vi.useRealTimers();
  });

  async function makeFixture() {
    await TestBed.configureTestingModule({
      imports: [OrchestratorSideSheetComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
        // AGT-5168: the artifact panel's list read is not part of these flows.
        { provide: ChatArtifactsService, useValue: { list: () => of({ project: '', folder: '', items: [] }) } },
      ],
    }).compileComponents();
    return TestBed.createComponent(OrchestratorSideSheetComponent);
  }

  // CH-10: the composer model service reads the chat model allow-list once,
  // and AGT-5166: the model switch of each conversation it opens.
  function flushChatModelAllowList(http: HttpTestingController) {
    for (const request of http.match('/api/runner/orchestrator-chat/model-allow-list')) {
      request.flush({ entries: [], default: { cliType: 'claude', model: 'claude-opus-5-5', thinkingLevel: 'low' } });
    }
    for (const request of http.match(request => request.url === '/api/orchestrator/sessions/chat-model')) {
      request.flush({ contextKey: request.request.params.get('contextKey'), override: null });
    }
  }

  // CH-6: opening a context and every turn end read its follow-up queue.
  function flushFollowUps(http: HttpTestingController) {
    for (const request of http.match(request => request.url.endsWith('/orchestrator-chat/follow-ups'))) {
      request.flush({ contextKey: '', items: [], runningTurnId: null });
    }
  }

  // AGT-2970: the chat usage header reads the project's chat-metadata default.
  // Whether the header has rendered yet depends on scheduling, so flush any
  // pending read without requiring one. A read for an earlier project can only
  // remain as a request the header cancelled on the project switch.
  function flushChatMetadataDefault(http: HttpTestingController, project: string) {
    const current = `/api/projects/${encodeURIComponent(project)}/chat-metadata`;
    const requests = http.match(request => /^\/api\/projects\/[^/]+\/chat-metadata$/.test(request.url));
    for (const request of requests) {
      expect(request.request.method).toBe('GET');
      if (request.request.url !== current) expect(request.cancelled).toBe(true);
      else if (!request.cancelled) request.flush({ chatMetadataEnabled: true });
    }
  }

  function digest(contextKey: string, text = 'lanes: ready=2'): OrchestratorContextDigest {
    return {
      contextKey,
      capturedAt: new Date().toISOString(),
      digest: text,
      sources: [
        { name: 'lanes', status: 'ok', capturedAt: new Date().toISOString(), detail: null },
      ],
    };
  }

  function expectSessionsRequest(http: HttpTestingController) {
    const request = http.expectOne('/api/v1/studio/orchestrator/sessions');
    expect(request.request.method).toBe('GET');
    return request;
  }

  it('shows Runner setup and blocks a first question until execution is ready', async () => {
    const fixture = await makeFixture();
    const component = fixture.componentInstance;
    component.activeProject.set('demo-project');
    component.executionReadiness.set({ ready: false, code: 'runner-not-configured', reason: 'No Runner is configured for this project.' });
    fixture.detectChanges();
    const setup = fixture.nativeElement.querySelector('[data-testid="orch-chat-runner-setup"]');
    expect(setup?.textContent).toContain('No Runner is configured');
    expect(setup?.querySelector('a')?.getAttribute('href')).toContain('linux-runner-host.md');
    const composer = fixture.debugElement.query(By.directive(ChatComponent)).componentInstance as ChatComponent;
    expect(composer.disabled()).toBe(true);
    component.executionReadiness.set({ ready: true, code: 'runner-ready', reason: null });
    component.loading.set(false);
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[data-testid="orch-chat-runner-setup"]')).toBeNull();
    expect(composer.disabled()).toBe(false);
    fixture.destroy();
  });

  it('shows the assigned runner and queued time while a remote turn waits', async () => {
    const fixture = await makeFixture();
    const component = fixture.componentInstance;
    const http = TestBed.inject(HttpTestingController);
    component.activeProject.set('Agent Studio');
    component.chatActivity.start('project:Agent Studio');
    fixture.detectChanges();
    expectSessionsRequest(http).flush({ sessions: [] });
    const waitingComponent = fixture.debugElement.query(By.directive(OrchestratorChatWaitingComponent))
      .componentInstance as OrchestratorChatWaitingComponent;
    waitingComponent.status.set({
      contextKey: 'project:Agent Studio', state: 'queued', runnerId: 'agent-runner-01',
      queuedAt: '2026-09-26T07:18:40Z', reason: 'Provider unavailable',
    });
    fixture.detectChanges();
    const waiting = fixture.nativeElement.querySelector('[data-testid="orchestrator-chat-waiting"]');
    expect(waiting?.textContent).toContain('agent-runner-01');
    expect(waiting?.textContent).toContain('Provider unavailable');
    expect(waiting?.textContent).toContain('since');
    waitingComponent.status.set({
      contextKey: 'project:Agent Studio', state: 'running', runnerId: 'agent-runner-01',
      queuedAt: '2026-09-26T07:18:40Z', reason: null,
    });
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[data-testid="orchestrator-chat-waiting"]')).toBeNull();
    fixture.destroy();
  });

  it('uses the visible Refresh action to force context, then reconcile chat and sessions', async () => {
    const fixture = await makeFixture();
    const component = fixture.componentInstance;
    const http = TestBed.inject(HttpTestingController);
    component.activeProject.set('Agent Studio');
    fixture.detectChanges();
    expectSessionsRequest(http).flush({ sessions: [] });

    component.contextDigestState.selectContext('project:Agent Studio');
    component.contextDigestState.digest.set(digest('project:Agent Studio'));
    fixture.detectChanges();
    (fixture.nativeElement.querySelector('[data-testid="orch-context-badge"]') as HTMLButtonElement).click();
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[data-testid="orch-context-scope"]')?.textContent.trim())
      .toBe('Project context');
    expect(fixture.nativeElement.querySelector('[data-testid="orch-context-freshness"]')?.textContent)
      .toContain('Context captured');

    (fixture.nativeElement.querySelector('[data-testid="orch-side-sheet-refresh"]') as HTMLButtonElement).click();
    const contextRequest = http.expectOne('/api/v1/studio/orchestrator/context/project:Agent%20Studio/refresh');
    expect(contextRequest.request.method).toBe('POST');
    const chatRequest = http.expectOne('/api/runner/project:Agent%20Studio/orchestrator-chat');
    expect(chatRequest.request.method).toBe('GET');
    const sessionsRequest = expectSessionsRequest(http);
    contextRequest.flush(digest('project:Agent Studio', 'lanes: progress=1'));
    chatRequest.flush({
      project: 'Agent Studio',
      turns: [],
    });
    http.expectNone('/api/v1/studio/orchestrator/sessions');
    sessionsRequest.flush({ sessions: [] });

    expect(component.contextDigestState.digest()?.digest).toBe('lanes: progress=1');
    expect(component.contextDigestState.error()).toBeNull();
    flushChatMetadataDefault(http, 'Agent Studio');
    flushFollowUps(http);
    flushChatModelAllowList(http);
    http.verify();
    fixture.destroy();
  });

  it('preserves the last good digest when a forced refresh fails', async () => {
    const fixture = await makeFixture();
    const component = fixture.componentInstance;
    const http = TestBed.inject(HttpTestingController);
    component.activeProject.set('demo-project');
    const previous = digest('project:demo-project');
    component.contextDigestState.selectContext('project:demo-project');
    component.contextDigestState.digest.set(previous);

    component.refreshCurrentContext();
    const contextRequest = http.expectOne('/api/v1/studio/orchestrator/context/project:demo-project/refresh');
    expect(contextRequest.request.method).toBe('POST');
    const chatRequest = http.expectOne('/api/runner/project:demo-project/orchestrator-chat');
    expect(chatRequest.request.method).toBe('GET');
    const sessionsRequest = expectSessionsRequest(http);
    contextRequest.flush(
      { error: 'quota probe unavailable' },
      { status: 503, statusText: 'Service Unavailable' },
    );
    chatRequest.flush({
      project: 'demo-project',
      turns: [],
    });
    http.expectNone('/api/v1/studio/orchestrator/sessions');
    sessionsRequest.flush({ sessions: [] });

    expect(component.contextDigestState.digest()).toBe(previous);
    expect(component.contextDigestState.error()).toBe('quota probe unavailable');
    expect(component.contextDigestState.statusText()).toContain('Refresh failed');
    flushFollowUps(http);
    flushChatModelAllowList(http);
    http.verify();
    fixture.destroy();
  });

  it('does not let an older background read overwrite a forced refresh', async () => {
    const fixture = await makeFixture();
    const component = fixture.componentInstance;
    const http = TestBed.inject(HttpTestingController);
    component.activeProject.set('demo-project');
    component.show();
    fixture.detectChanges();
    expectSessionsRequest(http).flush({ sessions: [] });
    const background = http.expectOne('/api/v1/studio/orchestrator/context/project:demo-project');
    expect(background.request.method).toBe('GET');
    const backgroundChat = http.expectOne('/api/runner/project:demo-project/orchestrator-chat');
    expect(backgroundChat.request.method).toBe('GET');
    backgroundChat.flush({
      project: 'demo-project',
      turns: [],
    });
    expectSessionsRequest(http).flush({ sessions: [] });
    http.expectNone('/api/v1/studio/orchestrator/sessions');

    component.refreshCurrentContext();
    const forcedContext = http.expectOne('/api/v1/studio/orchestrator/context/project:demo-project/refresh');
    expect(forcedContext.request.method).toBe('POST');
    const forcedChat = http.expectOne('/api/runner/project:demo-project/orchestrator-chat');
    expect(forcedChat.request.method).toBe('GET');
    const forcedSessions = expectSessionsRequest(http);
    forcedContext.flush(digest('project:demo-project', 'new forced digest'));
    forcedChat.flush({
      project: 'demo-project',
      turns: [],
    });
    http.expectNone('/api/v1/studio/orchestrator/sessions');
    forcedSessions.flush({ sessions: [] });
    background.flush(digest('project:demo-project', 'older background digest'));

    expect(component.contextDigestState.digest()?.digest).toBe('new forced digest');
    flushChatMetadataDefault(http, 'demo-project');
    flushFollowUps(http);
    flushChatModelAllowList(http);
    http.verify();
    fixture.destroy();
  });

  it('loads the global digest on open without enabling a global transcript', async () => {
    const fixture = await makeFixture();
    const component = fixture.componentInstance;
    const http = TestBed.inject(HttpTestingController);
    component.activeProject.set('previous-project');
    fixture.detectChanges();
    expectSessionsRequest(http).flush({ sessions: [] });

    component.selectChatContext('global');
    component.show();
    fixture.detectChanges();
    expect(component.effectiveProject()).toBeNull();
    expect(component.effectiveJobId()).toBeNull();
    http.expectOne('/api/v1/studio/orchestrator/context/global').flush(digest('global', 'workspace digest'));
    http.expectNone('/api/runner/global/orchestrator-chat');
    fixture.detectChanges();

    expect(component.contextDigestState.scopeLabel()).toBe('Global context');
    expect(fixture.nativeElement.querySelector('[data-testid="orchestrator-global-chat-empty"]'))
      .toBeTruthy();
    flushChatMetadataDefault(http, 'previous-project');
    flushFollowUps(http);
    flushChatModelAllowList(http);
    http.verify();
    fixture.destroy();
  });

  it('self-heals a stale selection and shares the spaced task key across digest, chat and send', async () => {
    const fixture = await makeFixture();
    const component = fixture.componentInstance;
    const http = TestBed.inject(HttpTestingController);
    fixture.componentRef.setInput('projects', ['Agent Studio']);
    fixture.componentRef.setInput('activeJobId', 'agent-studio-task');
    fixture.componentRef.setInput('activeJobTitle', 'Repair orchestrator context');
    fixture.componentRef.setInput('activeJobKey', 'AGT-2149');
    component.activeProject.set('Agent Studio');
    fixture.detectChanges();
    expectSessionsRequest(http).flush({ sessions: [] });

    component.selectedContextKey.set('task:old-project/AGT-1/invalid');
    fixture.detectChanges();
    expect(component.selectedContextKey()).toBeNull();
    expect(component.contextKey()).toBe('task:Agent Studio/AGT-2149');

    component.refreshCurrentContext();
    const contextRequest = http.expectOne('/api/v1/studio/orchestrator/context/task:Agent%20Studio/AGT-2149/refresh');
    expect(contextRequest.request.method).toBe('POST');
    const chatRequest = http.expectOne('/api/runner/task:Agent%20Studio/AGT-2149/orchestrator-chat');
    expect(chatRequest.request.method).toBe('GET');
    const sessionsRequest = expectSessionsRequest(http);
    contextRequest.flush(digest('task:Agent Studio/AGT-2149'));
    chatRequest.flush({ project: 'Agent Studio', turns: [] });
    http.expectNone('/api/v1/studio/orchestrator/sessions');
    sessionsRequest.flush({ sessions: [] });

    await component.onSubmit({ text: 'Please continue', attachments: [] });
    const send = http.expectOne('/api/runner/task:Agent%20Studio/AGT-2149/orchestrator-chat/turns');
    expect(send.request.method).toBe('POST');
    expect(send.request.body.navigationContext).toMatchObject({
      currentTaskId: 'agent-studio-task',
      currentTaskKey: 'AGT-2149',
    });
    expect(send.request.body.contextEnvelope.scope).toMatchObject({
      kind: 'task',
      contextKey: 'task:Agent Studio/AGT-2149',
      projectId: 'Agent Studio',
      taskKey: 'AGT-2149',
    });
    send.flush({ contextKey: 'task:Agent Studio/AGT-2149', turnId: 'turn-1', status: 'running' });
    expectSessionsRequest(http).flush({ sessions: [] });
    http.expectOne(request => request.url === '/api/runner/task:Agent%20Studio/AGT-2149/orchestrator-chat/turns/turn-1/events')
      .flush({
        contextKey: 'task:Agent Studio/AGT-2149', turnId: 'turn-1', status: 'completed', lastSeq: 1, droppedEvents: 0,
        events: [{
          type: 'turn.finished', contextKey: 'task:Agent Studio/AGT-2149', turnId: 'turn-1', seq: 1,
          at: '2026-12-14T08:00:01Z', label: 'Answer ready', status: 'completed', replyTurnId: 'reply',
        }],
      });
    const reconciliation = http.expectOne('/api/runner/task:Agent%20Studio/AGT-2149/orchestrator-chat');
    expect(reconciliation.request.method).toBe('GET');
    const activityReconciliation = expectSessionsRequest(http);
    reconciliation.flush({ project: 'Agent Studio', turns: [] });
    activityReconciliation.flush({ sessions: [] });

    flushChatMetadataDefault(http, 'Agent Studio');
    flushFollowUps(http);
    flushChatModelAllowList(http);
    http.verify();
    fixture.destroy();
  });
});
