import { describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { CycleTimeTaskRunTimeComponent } from './cycle-time-task-run-time.component';
import type { RunTimeBreakdown } from '../../models/project-run-time.model';

describe('CycleTimeTaskRunTimeComponent', () => {
  async function mount(collapsible: boolean) {
    await TestBed.configureTestingModule({
      imports: [CycleTimeTaskRunTimeComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();
    const fixture = TestBed.createComponent(CycleTimeTaskRunTimeComponent);
    fixture.componentRef.setInput('projectName', 'Demo');
    fixture.componentRef.setInput('taskKey', 'AGT-1');
    fixture.componentRef.setInput('collapsible', collapsible);
    fixture.detectChanges();
    await fixture.whenStable();
    return { fixture, http: TestBed.inject(HttpTestingController) };
  }

  it('card detail: loads the attempts only when the disclosure opens', async () => {
    const { fixture, http } = await mount(true);
    http.expectNone('/api/projects/Demo/cycle-time/run-time/tasks/AGT-1');
    const root: HTMLElement = fixture.nativeElement;
    const toggle = root.querySelector('[data-testid="task-run-time-toggle"]') as HTMLButtonElement;
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
    toggle.click();
    fixture.detectChanges();
    await fixture.whenStable();
    http.expectOne('/api/projects/Demo/cycle-time/run-time/tasks/AGT-1').flush({
      project: 'Demo', taskKey: 'AGT-1', capturedAt: '2026-12-06T12:00:00Z', attempts: [attempt('run_2', true), attempt('run_1', false)],
    });
    fixture.detectChanges();
    await fixture.whenStable();
    const rows = Array.from(root.querySelectorAll('[data-testid="task-run-time-table"] tbody tr'));
    expect(rows.map(r => r.getAttribute('data-attempt'))).toEqual(['run_2', 'run_1']);
    expect(rows[0].textContent).toContain('model 25.0 %');
    expect(rows[0].textContent).toContain('2 (1 timed out, 0 failed)');
    expect(rows[1].textContent).toContain('did not finish');
    http.verify();
  });

  it('drill-down: loads at once and shows the empty state', async () => {
    const { fixture, http } = await mount(false);
    http.expectOne('/api/projects/Demo/cycle-time/run-time/tasks/AGT-1').flush({ project: 'Demo', taskKey: 'AGT-1', capturedAt: '', attempts: [] });
    fixture.detectChanges();
    await fixture.whenStable();
    expect((fixture.nativeElement as HTMLElement).textContent).toContain('No measured attempt for this card yet.');
    http.verify();
  });
});

function attempt(id: string, finished: boolean): RunTimeBreakdown {
  return {
    kind: 'coding', attemptId: id, taskKey: 'AGT-1', startedAt: '2026-12-01T08:00:00Z', finishedAt: finished ? '2026-12-01T08:40:00Z' : null,
    finished, host: 'agent-runner-01', cli: 'codex', model: 'gpt-5.5', thinkingLevel: 'high', outcome: 'SuccessfulCompletion',
    wallSeconds: 2400, categories: { build: 1200, tests: 600, model: 600 }, hasCommandEvents: true, commandCount: 12,
    commandUnionSeconds: 1800, commandSumSeconds: 1900, aspectUnionSeconds: null, preparationSeconds: 40, cpuSeconds: 1800,
    cpuQuotaPercent: 300, aspects: null,
    checks: [
      { name: 'agent-check build', category: 'build', startedAt: '2026-12-01T08:01:00Z', seconds: 1200, exitCode: 124, timedOut: true, finished: true, failed: false, load1: 40, cpuCores: 12 },
      { name: 'agent-check test', category: 'tests', startedAt: '2026-12-01T08:21:00Z', seconds: 600, exitCode: 0, timedOut: false, finished: true, failed: false, load1: 20, cpuCores: 12 },
    ],
  };
}
