import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { By } from '@angular/platform-browser';
import { provideRouter } from '@angular/router';
import { ChatComponent } from 'coding-agent-chat/composer';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { OrchestratorComposerModelService } from '../../state/orchestrator-composer-model.service';
import { OrchestratorPanelStateService } from '../../state/orchestrator-panel-state.service';
import { OrchestratorSideSheetComponent } from './orchestrator-side-sheet.component';

const ALLOW_LIST = {
  entries: [
    { cliType: 'claude', models: ['claude-opus-5-5'], thinkingLevels: ['low'] },
    { cliType: 'gemini', models: ['gemini-4-argon'], thinkingLevels: [] },
  ],
  default: { cliType: 'claude', model: 'claude-opus-5-5', thinkingLevel: 'low' },
};

/** AGT-5437: the Artifact switch marks a message as an artifact request, per conversation. */
describe('OrchestratorSideSheetComponent Artifact switch', () => {
  beforeEach(() => sessionStorage.removeItem('atp.studio.orchestratorOpen.v1'));
  afterEach(() => TestBed.resetTestingModule());

  async function open() {
    await TestBed.configureTestingModule({
      imports: [OrchestratorSideSheetComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    }).compileComponents();
    const fixture = TestBed.createComponent(OrchestratorSideSheetComponent);
    fixture.componentRef.setInput('projects', ['alpha', 'beta']);
    fixture.componentInstance.activeProject.set('alpha');
    TestBed.inject(OrchestratorPanelStateService).setOpen(true);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/runner/orchestrator-chat/model-allow-list').flush(ALLOW_LIST);
    const load = async (project: string) => {
      fixture.detectChanges();
      http.expectOne(`/api/runner/project:${project}/orchestrator-chat`).flush({ project, turns: [] });
      fixture.detectChanges();
      await fixture.whenStable();
    };
    await load('alpha');
    const query = (id: string) => (fixture.nativeElement as HTMLElement).querySelector<HTMLElement>(`[data-testid="${id}"]`);
    const placeholder = () => (fixture.debugElement.query(By.directive(ChatComponent)).injector.get(ChatComponent)).placeholder();
    const send = async (project: string, text: string) => {
      void fixture.componentInstance.onSubmit({ text, attachments: [] });
      // The first send loads the lazy send-body chunk. On a busy host that takes longer than any fixed number of ticks.
      return vi.waitFor(() => {
        const [request] = http.match(item => item.method === 'POST' && item.url === `/api/runner/project:${project}/orchestrator-chat/turns`);
        if (!request) throw new Error('No send');
        return request.request.body as Record<string, unknown>;
      }, { timeout: 15_000, interval: 5 });
    };
    return { fixture, load, query, placeholder, send };
  }

  it('is off after opening and sends no artifact request', async () => {
    const { query, send } = await open();
    expect(query('orch-chat-artifact-switch')?.getAttribute('aria-pressed')).toBe('false');
    expect(await send('alpha', 'What changed?')).not.toHaveProperty('artifact');
  });

  it('marks messages while it is on and is off in another conversation and after the way back', async () => {
    const { fixture, load, query, placeholder, send } = await open();
    query('orch-chat-artifact-switch')!.click();
    fixture.detectChanges();
    expect(query('orch-chat-artifact-switch')?.getAttribute('aria-pressed')).toBe('true');
    expect(placeholder()).toBe('Describe the prototype, app or report');
    expect(await send('alpha', 'Build a timer')).toMatchObject({ text: 'Build a timer', artifact: true });
    fixture.detectChanges();
    expect(query('orch-chat-artifact-switch')?.getAttribute('aria-pressed')).toBe('true');

    for (const project of ['beta', 'alpha']) {
      fixture.componentInstance.setActiveProject(project);
      await load(project);
      expect(query('orch-chat-artifact-switch')?.getAttribute('aria-pressed')).toBe('false');
      expect(placeholder()).toContain('Ask about this project');
    }
  });

  it('is hidden and sends nothing for a CLI without a scratch folder', async () => {
    const { fixture, query, send } = await open();
    query('orch-chat-artifact-switch')!.click();
    TestBed.inject(OrchestratorComposerModelService)
      .commit({ cliType: 'gemini', model: 'gemini-4-argon', thinkingLevel: null });
    fixture.detectChanges();
    expect(query('orch-chat-artifact-switch')).toBeNull();
    expect(await send('alpha', 'Build a timer')).not.toHaveProperty('artifact');
  });
});
