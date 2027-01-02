import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting, type TestRequest } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { OrchestratorSideSheetComponent } from './orchestrator-side-sheet.component';

const CONTEXT = 'project:demo-project';
const ROUTE = '/api/runner/project:demo-project/orchestrator-chat';

/** CH-9: a stored question renders as option buttons and a click is sent as the next message. */
describe('OrchestratorSideSheetComponent structured questions', () => {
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
    fixture.componentInstance.turns.set([
      { id: 'u1', ts: '2026-12-21T10:00:00Z', role: 'user', text: 'Deploy the demo' },
      {
        id: 'reply-1', ts: '2026-12-21T10:00:02Z', role: 'orchestrator', text: 'Two targets fit.',
        question: {
          id: 'deploy-target', question: 'Where should it run?', allowOther: true,
          options: [
            { id: 'staging', label: 'Staging', detail: 'Safe first stop.', recommended: true },
            { id: 'production', label: 'Production', recommended: false },
          ],
        },
      },
    ]);
    fixture.detectChanges();
    await fixture.whenStable();
    return fixture;
  }

  it('renders the options with the recommended one marked and sends a click with its structured answer', async () => {
    const fixture = await makeFixture();
    const http = TestBed.inject(HttpTestingController);
    const root = fixture.nativeElement as HTMLElement;

    const options = [...root.querySelectorAll<HTMLButtonElement>('[data-testid="option-question-option"]')];
    expect(options.map(option => option.dataset['optionId'])).toEqual(['staging', 'production']);
    expect(options[0].classList).toContain('question__option--recommended');
    expect(root.querySelector('[data-testid="option-question-free-text"]')).not.toBeNull();

    options[0].click();
    let send!: TestRequest;
    await vi.waitFor(() => { send = http.expectOne(`${ROUTE}/turns`); }, { timeout: 15_000, interval: 5 });
    expect(send.request.body.text).toBe('Answer to question `deploy-target`: Staging (option `staging`)');
    expect(send.request.body.answer).toEqual({ questionId: 'deploy-target', optionId: 'staging' });
    send.flush({ contextKey: CONTEXT, turnId: 'turn-1', status: 'running' });
    fixture.detectChanges();

    expect(root.querySelector('[data-testid="option-question-answer"]')?.textContent).toContain('Staging');
    expect(root.querySelector('[data-testid="option-question-option"]')).toBeNull();
  });

  it('sends Continue with @handle as a confirmation of the member handover offer (AGT-5102)', async () => {
    const fixture = await makeFixture();
    fixture.componentInstance.turns.set([
      { id: 'u1', ts: '2026-12-21T10:00:00Z', role: 'user', text: 'Why does the check fail?' },
      {
        id: 'reply-1', ts: '2026-12-21T10:00:02Z', role: 'orchestrator', text: 'Reliability owns the probe.',
        memberInstanceId: 'quality', memberHandle: '@quinn-alpha', memberName: 'Quinn',
        handover: {
          fromInstanceId: 'quality', toInstanceId: 'reliability', reason: 'The check is a deploy probe.', summary: 'Times out.',
          fromHandle: '@quinn-alpha', toHandle: '@rhea-alpha', toName: 'Rhea',
        },
      },
    ]);
    fixture.detectChanges();
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    const root = fixture.nativeElement as HTMLElement;

    const option = root.querySelector<HTMLButtonElement>('[data-testid="option-question-option"]');
    expect(option?.textContent).toContain('Continue with @rhea-alpha');
    option!.click();
    let send!: TestRequest;
    await vi.waitFor(() => { send = http.expectOne(`${ROUTE}/turns`); }, { timeout: 15_000, interval: 5 });
    expect(send.request.body.text).toBe('Continue with @rhea-alpha.');
    expect(send.request.body.handover).toEqual({ turnId: 'reply-1' });
    expect(send.request.body.recipient).toBeUndefined();
    send.flush({ contextKey: CONTEXT, turnId: 'turn-1', status: 'running' });
  });
});
