import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { describe, expect, it, vi } from 'vitest';
import { BatchPanelComponent } from './batch-panel';
import { isolatedRedState, redHalvingState } from '../testing/batch-fixtures';
import { ModalStackService } from '@studio/ui/services/modal-stack.service';
import { BatchGateService } from '../../../services/batch-gate.service';
import { TaskReferenceNavigationService } from '../../../services/task-reference-navigation.service';
import { CreateTaskFormService } from '../../board';

describe('BatchPanelComponent', () => {
  it('shows both run artifact links when a refresh makes them available', async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(BatchPanelComponent);
    fixture.componentRef.setInput('project', 'Demo');
    fixture.componentRef.setInput('closed', vi.fn());
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    const stateUrl = '/api/projects/Demo/batch-gate/state?history=10';
    const batch = redHalvingState.batches[0];
    const runState = (evidenceAvailable: boolean) => ({ ...redHalvingState, batches: [{ ...batch,
      runs: [{ ...batch.runs[0], evidenceAvailable }],
    }] });
    http.expectOne(stateUrl).flush(runState(false));
    http.expectOne('/api/projects/Demo/batch-gate/failed-tests?windowDays=7').flush({ project: 'Demo', windowDays: 7, tests: [] });
    await Promise.resolve();
    fixture.detectChanges();
    await fixture.whenStable();
    const host = fixture.nativeElement as HTMLElement;
    const row = () => [...host.querySelectorAll('#batch-batch-7 li')]
      .find(item => item.textContent?.includes('agent-runner-01'))!;
    expect(row().textContent).toContain('Artifacts pending');
    expect(row().querySelectorAll('a')).toHaveLength(0);

    const refresh = TestBed.inject(BatchGateService).refresh('Demo');
    http.expectOne(stateUrl).flush(runState(true));
    await refresh;
    fixture.detectChanges();
    await fixture.whenStable();
    expect(row().textContent).not.toContain('Artifacts pending');
    expect([...row().querySelectorAll('a')].map(link => [link.textContent, link.getAttribute('href')])).toEqual([
      ['Evidence', '/api/projects/Demo/batch-gate/run-evidence?batchId=batch-7&runId=run-7'],
      ['Run log', '/api/projects/Demo/batch-gate/run-log?batchId=batch-7&runId=run-7'],
    ]);
    http.verify();
  });

  it('shows a held member Eject action that unlocks when isolation ends', async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(BatchPanelComponent);
    fixture.componentRef.setInput('project', 'Demo');
    fixture.componentRef.setInput('closed', vi.fn());
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    const active = { ...redHalvingState, pending: [{ ...redHalvingState.pending[0], taskKey: 'AGT-2' }],
      batches: redHalvingState.batches.map(batch => batch.batchId === 'batch-7'
        ? { ...batch, isolationActive: true } : batch) };
    http.expectOne('/api/projects/Demo/batch-gate/state?history=10').flush(active);
    http.expectOne('/api/projects/Demo/batch-gate/failed-tests?windowDays=7').flush({ project: 'Demo', windowDays: 7, tests: [] });
    await Promise.resolve();
    fixture.detectChanges();
    await fixture.whenStable();
    const eject = () => document.body.querySelector<HTMLButtonElement>('#batch-batch-7 [aria-label="Eject AGT-2"]');
    expect(eject()).not.toBeNull();
    expect(eject()?.disabled).toBe(true);
    const refresh = TestBed.inject(BatchGateService).refresh('Demo');
    http.expectOne('/api/projects/Demo/batch-gate/state?history=10').flush({ ...active,
      batches: active.batches.map(batch => batch.batchId === 'batch-7'
        ? { ...batch, isolationActive: false } : batch) });
    await refresh;
    fixture.detectChanges();
    await fixture.whenStable();
    expect(eject()?.disabled).toBe(false);
  });
  it('shows one next line for a red batch naming the actor, without a moving deadline (F13)', async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(BatchPanelComponent);
    fixture.componentRef.setInput('project', 'Demo');
    fixture.componentRef.setInput('closed', vi.fn());
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    const red = (nextAction: object) => ({ ...redHalvingState, batches: [{ ...redHalvingState.batches[0],
      isolationActive: false, isolationPending: true, nextAction }] });
    http.expectOne('/api/projects/Demo/batch-gate/state?history=10').flush(red({ actor: 'planner',
      action: 'No isolation flight is active; on its next tick the planner pauses this batch', dueAtUtc: null }));
    http.expectOne('/api/projects/Demo/batch-gate/failed-tests?windowDays=7').flush({ project: 'Demo', windowDays: 7, tests: [] });
    await Promise.resolve();
    fixture.detectChanges();
    await fixture.whenStable();
    const batch = () => document.body.querySelector('#batch-batch-7') as HTMLElement;
    const lines = () => [...batch().querySelectorAll('p')].filter(line => line.textContent!.trim().startsWith('Next'));
    expect(lines().length).toBe(1);
    expect(lines()[0].textContent).toContain('Next (planner): No isolation flight is active');
    expect(lines()[0].textContent).not.toContain(' by ');
    expect(batch().querySelector('[data-testid="batch-isolation-state"]')!.textContent)
      .toBe('Isolation has no active flight; awaiting recovery');
    const refresh = TestBed.inject(BatchGateService).refresh('Demo');
    http.expectOne('/api/projects/Demo/batch-gate/state?history=10').flush(red({ actor: 'owner',
      action: 'Triage the proven-red members on their cards', dueAtUtc: null, taskKeys: ['AGT-2'] }));
    await refresh;
    fixture.detectChanges();
    await fixture.whenStable();
    expect(lines().length).toBe(1);
    expect(lines()[0].textContent).toContain('Next (you): Triage the proven-red members on their cards');
    expect(lines()[0].querySelector('a')!.textContent).toBe('Open AGT-2');
    expect(lines()[0].querySelector('a')!.getAttribute('href')).toBe('#/tasks/AGT-2');
    http.verify();
  });
  it('lists the per-task handoff in queue order without counting it as batch waiting', async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(BatchPanelComponent);
    fixture.componentRef.setInput('project', 'Demo');
    fixture.componentRef.setInput('closed', vi.fn());
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/Demo/batch-gate/state?history=10').flush({ ...redHalvingState,
      batches: [{ ...redHalvingState.batches[0], phase: 'abandoned',
        phaseReason: 'paused-to-per-task-gate: fresh gate verdict required' }],
      pending: [redHalvingState.pending[0], { ...redHalvingState.pending[0], taskKey: 'AGT-2', reviewAttemptId: 'review-2' }],
      perTaskGates: [{ taskKey: 'AGT-1', reviewAttemptId: 'review-1', position: 1, total: 2,
        batchId: 'batch-9', reason: 'batch batch-9 paused: fresh gate verdict required', running: false,
        slotCapacity: 3, lastProgressAtUtc: '2026-11-10T12:00:00Z',
        startEstimateUnavailableReason: 'Full-suite duration is unknown.' },
        { taskKey: 'AGT-2', reviewAttemptId: 'review-2', position: 2, total: 2,
          batchId: 'batch-9', reason: 'batch batch-9 paused: fresh gate verdict required',
          running: true, host: 'gate-01', startedAtUtc: '2026-11-10T12:00:00Z' }],
    });
    http.expectOne('/api/projects/Demo/batch-gate/failed-tests?windowDays=7').flush({ project: 'Demo', windowDays: 7, tests: [] });
    await Promise.resolve();
    fixture.detectChanges();
    await fixture.whenStable();
    expect(fixture.nativeElement.querySelector('#batch-pending-title').textContent).toContain('Waiting cards (0)');
    const rows = [...fixture.nativeElement.querySelectorAll('[data-testid="batch-per-task-gate"]')] as HTMLElement[];
    expect(rows.map(row => row.querySelector('strong')?.textContent)).toEqual(['AGT-1', 'AGT-2']);
    expect(rows[0].textContent).toContain('Queued');
    expect(rows[0].textContent).toContain('3 per-task slots');
    expect(rows[0].textContent).toContain('Start estimate unavailable: Full-suite duration is unknown.');
    expect(rows[0].textContent).toContain('Last progress 10 Nov 2026, 12:00');
    expect(rows[1].textContent).toContain('since 10 Nov 2026, 12:00');
    expect(document.body.querySelector('[data-testid="batch-time-zone"]')?.textContent).toBe('Times in UTC');
    expect(rows[0].textContent).toContain('Red escalates the card; green integrates it.');
    expect(rows[1].textContent).toContain('Running on gate-01 since');
    expect(fixture.nativeElement.querySelector('[data-testid="batch-per-task-gates"]').textContent)
      .toContain('Red escalates the card; green integrates it.');
    expect(fixture.nativeElement.textContent).toContain('Moved to per-task gates after pause: fresh gate verdict required');
    const refresh = TestBed.inject(BatchGateService).refresh('Demo');
    http.expectOne('/api/projects/Demo/batch-gate/state?history=10').flush({ ...redHalvingState,
      perTaskGates: [{ taskKey: 'AGT-1', reviewAttemptId: 'review-1', position: 1, total: 1,
        batchId: 'batch-9', reason: 'batch batch-9 paused: fresh gate verdict required', running: true,
        host: 'gate-02', startedAtUtc: '2026-11-10T12:05:00Z', slotCapacity: 2,
        lastProgressAtUtc: '2026-11-10T12:05:00Z' }],
    });
    await refresh;
    fixture.detectChanges();
    const updated = fixture.nativeElement.querySelector('[data-testid="batch-per-task-gate"]') as HTMLElement;
    expect(updated.textContent).toContain('1 of 1');
    expect(updated.textContent).toContain('2 per-task slots');
    expect(updated.textContent).toContain('Running on gate-02');
    expect(updated.textContent).toContain('Last progress');
    http.verify();
  });
  it('lists formed batch members only under their batch', async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(BatchPanelComponent);
    fixture.componentRef.setInput('project', 'Demo');
    fixture.componentRef.setInput('closed', vi.fn());
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    const pending = [1, 2].map(index => ({ taskKey: `AGT-${index}`,
      reviewAttemptId: `r-${index}`, resultSha: 'a'.repeat(40), waitMinutes: 229.234388035, risk: 0.2 }));
    const batch = { ...redHalvingState.batches[1], phase: 'formed',
      lastProgressAtUtc: '2026-11-10T12:00:00Z',
      nextAction: { actor: 'planner', action: 'Start the formed batch', dueAtUtc: null },
      members: [{ taskKey: 'AGT-1', replay: 'applied', disposition: 'claimed', released: false }], runs: [] };
    http.expectOne('/api/projects/Demo/batch-gate/state?history=10').flush({ ...redHalvingState,
      oldestFormed: { batchId: batch.batchId, formedAtUtc: '2026-11-10T12:00:00Z', ageMinutes: 229 },
      pending, batches: [batch], members: {} });
    http.expectOne('/api/projects/Demo/batch-gate/failed-tests?windowDays=7').flush({ project: 'Demo', windowDays: 7, tests: [] });
    await Promise.resolve();
    fixture.detectChanges();
    await fixture.whenStable();
    const host = fixture.nativeElement as HTMLElement;
    const waiting = host.querySelector('[aria-labelledby="batch-pending-title"]')!;
    expect(waiting.textContent).toContain('Waiting cards (1)');
    expect(waiting.textContent).toContain('AGT-2 · 3 h 49 min');
    expect(waiting.textContent).not.toContain('AGT-1');
    expect(host.querySelector('#batch-batch-8')!.textContent).toContain('AGT-1');
    expect(host.querySelector('[data-testid="batch-oldest-formed"]')!.textContent).toContain('3 h 49 min');
    expect(host.querySelector('#batch-batch-8')!.textContent).toContain('Start the formed batch');
    expect(host.querySelector('#batch-batch-8')!.textContent).toContain('claimed');
    http.verify();
  });
  it('separates batch members from waiting cards and shows interrupted runs and detached flights', async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(BatchPanelComponent);
    fixture.componentRef.setInput('project', 'Demo');
    fixture.componentRef.setInput('closed', vi.fn());
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    const pending = [1, 2, 3, 4, 5].map(index => ({ taskKey: `AGT-${index}`,
      reviewAttemptId: `r-${index}`, resultSha: 'a'.repeat(40), waitMinutes: 229.234388035, risk: 0.2 }));
    const batch = { ...redHalvingState.batches[1], batchId: 'gate-host-01', phase: 'abandoned',
      phaseAtUtc: '2026-11-10T12:49:00Z', members: pending.slice(0, 4).map(item =>
        ({ taskKey: item.taskKey, replay: 'applied', released: false })),
      runs: [{ batchRunId: 'run-1', host: 'gate-host-01', startedAtUtc: '2026-11-10T09:00:00Z' }] };
    http.expectOne('/api/projects/Demo/batch-gate/state?history=10').flush({ ...redHalvingState, pending,
      batches: [batch], members: {}, detachedFlights: [{ batchId: batch.batchId, project: 'Demo',
        startedAtUtc: '2026-11-10T09:00:00Z', detachedAtUtc: '2026-11-10T12:49:00Z',
        deadlineMinutes: 90, reason: 'lease deadline' }] });
    http.expectOne('/api/projects/Demo/batch-gate/failed-tests?windowDays=7').flush({ project: 'Demo', windowDays: 7, tests: [] });
    await Promise.resolve();
    fixture.detectChanges();
    await fixture.whenStable();
    const host = fixture.nativeElement as HTMLElement;
    const waiting = host.querySelector('[aria-labelledby="batch-pending-title"]')!;
    expect(waiting.textContent).toContain('Waiting cards (5)');
    expect(waiting.textContent).toContain('AGT-1 · 3 h 49 min');
    expect(host.querySelector('#batch-gate-host-01')!.textContent!.replace(/\s+/g, ' '))
      .toContain('gate-host-01 · interrupted · 3 h 49 min');
    const settled = host.querySelector('#batch-gate-host-01')!;
    expect(settled.querySelector('[data-testid="batch-phase"] app-status-indicator [data-tone]')?.getAttribute('data-tone')).toBe('neutral');
    expect(settled.querySelector('li app-status-indicator [data-tone]')?.getAttribute('data-tone')).toBe('neutral');
    expect(host.querySelector('[data-testid="batch-detached-flights"]')!.textContent)
      .toContain('Batch gate-host-01 · detached');
    expect(host.querySelector('[data-testid="batch-detached-flights"]')!.textContent).toContain('deadline');
    expect(host.querySelector('[data-testid="batch-detached-flights"]')!.textContent).toContain('(1 h 30 min)');
    http.verify();
  });
  it('shows halving, advisor veto and fallback membership from the state contract', async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const fixture: ComponentFixture<BatchPanelComponent> = TestBed.createComponent(BatchPanelComponent);
    fixture.componentRef.setInput('project', 'Demo');
    fixture.componentRef.setInput('closed', vi.fn());
    await fixture.whenStable();
    expect(document.activeElement).toBe(fixture.nativeElement.querySelector('[aria-label="Close batch panel"]'));
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/Demo/batch-gate/state?history=10').flush(redHalvingState);
    http.expectOne('/api/projects/Demo/batch-gate/failed-tests?windowDays=7').flush({ project: 'Demo', windowDays: 7, tests: [] });
    await Promise.resolve();
    fixture.detectChanges();
    await fixture.whenStable();
    const text = fixture.nativeElement.textContent as string;
    expect(fixture.nativeElement.querySelector('[data-testid="batch-advisor"]').textContent).toContain('veto');
    expect(text).toContain('from batch-7');
    expect(text).toContain('red');
    expect(text).toContain('test-failure');
    expect(text).toContain('AGT-3 · overlap separate: src/shared.cs');
    expect(text).toContain('new batch: overlap separate from waiting batch batch-7, files src/shared.cs');
    expect(text).toContain('agent-runner-01');
    expect(fixture.nativeElement.querySelector('[data-testid="batch-gate-slot-usage"]').textContent)
      .toContain('2/3 busy');
    expect((fixture.nativeElement.querySelector('[data-testid="batch-gate-capacity"]').textContent as string).replace(/\s+/g, ' '))
      .toContain('3 slots · 6 processors per gate · 24 host cores');
    const key = new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true, cancelable: true });
    fixture.nativeElement.querySelector('.batch-panel__body').dispatchEvent(key);
    expect(key.defaultPrevented).toBe(true);
    http.verify();
  });

  it('requires page confirmation before ejecting a waiting card', async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(BatchPanelComponent);
    fixture.componentRef.setInput('project', 'Demo');
    fixture.componentRef.setInput('closed', vi.fn());
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/Demo/batch-gate/state?history=10').flush(redHalvingState);
    http.expectOne('/api/projects/Demo/batch-gate/failed-tests?windowDays=7').flush({ project: 'Demo', windowDays: 7, tests: [] });
    await Promise.resolve();
    fixture.detectChanges();
    fixture.nativeElement.querySelector('[aria-label="Eject AGT-1"]').click();
    fixture.detectChanges();
    await fixture.whenStable();
    expect(fixture.nativeElement.querySelector('[data-testid="batch-confirm"]')).toBeTruthy();
    expect(document.activeElement).toBe(fixture.nativeElement.querySelector('[data-testid="batch-eject-reason"]'));
    expect(http.match('/api/projects/Demo/batch-gate/members/AGT-1/eject')).toHaveLength(0);
    const reason = fixture.nativeElement.querySelector('[data-testid="batch-eject-reason"]') as HTMLTextAreaElement;
    expect((fixture.nativeElement.querySelector('[data-testid="batch-confirm"] button') as HTMLButtonElement).disabled).toBe(true);
    reason.value = 'Inspect separately';
    reason.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    fixture.nativeElement.querySelector('[data-testid="batch-confirm"] button').click();
    const eject = http.expectOne('/api/projects/Demo/batch-gate/members/AGT-1/eject');
    expect(eject.request.body).toEqual({ reason: 'Inspect separately' });
    eject.flush({}, { status: 202, statusText: 'Accepted' });
    http.expectOne('/api/projects/Demo/batch-gate/state?history=10').flush(redHalvingState);
    await fixture.whenStable();
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[data-testid="batch-eject-AGT-1"]').textContent)
      .toContain('Pending eject');
    http.verify();
  });

  it('confirms close-now and owns Escape above the task detail', async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const lower = vi.fn();
    const stack = TestBed.inject(ModalStackService);
    const dispose = stack.push('task-detail', lower);
    const closed = vi.fn();
    const fixture = TestBed.createComponent(BatchPanelComponent);
    fixture.componentRef.setInput('project', 'Demo');
    fixture.componentRef.setInput('closed', closed);
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/Demo/batch-gate/state?history=10').flush(redHalvingState);
    http.expectOne('/api/projects/Demo/batch-gate/failed-tests?windowDays=7').flush({ project: 'Demo', windowDays: 7, tests: [] });
    await Promise.resolve();
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.nativeElement.querySelector('[data-testid="batch-close-now"]').click();
    fixture.detectChanges();
    expect(http.match('/api/projects/Demo/batch-gate/close-now')).toHaveLength(0);
    fixture.nativeElement.querySelector('[data-testid="batch-confirm"] button').click();
    http.expectOne('/api/projects/Demo/batch-gate/close-now').flush({}, { status: 202, statusText: 'Accepted' });
    http.expectOne('/api/projects/Demo/batch-gate/state?history=10').flush(redHalvingState);
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    expect(closed).toHaveBeenCalledOnce();
    expect(lower).not.toHaveBeenCalled();
    fixture.destroy();
    dispose();
    http.verify();
  });

  it('ranks a flaky suspect and creates a prefilled backlog bug card without the legacy editor', async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const open = vi.spyOn(TestBed.inject(TaskReferenceNavigationService), 'openCreatedTask').mockImplementation(() => undefined);
    const closed = vi.fn();
    const fixture = TestBed.createComponent(BatchPanelComponent);
    fixture.componentRef.setInput('project', 'Demo');
    fixture.componentRef.setInput('closed', closed);
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/Demo/batch-gate/state?history=10').flush(redHalvingState);
    http.expectOne('/api/projects/Demo/batch-gate/failed-tests?windowDays=7').flush({ project: 'Demo', windowDays: 7, tests: [{
      testName: 'Product.Tests.Unstable', batches: 3, runs: 4, distinctMemberSets: 3,
      firstFailureUtc: '2026-11-01T12:00:00Z', lastFailureUtc: '2026-11-05T12:00:00Z',
      latestErrorExcerpt: 'Error Message: timed out', flakyRerunPassed: true,
      flakySuspect: true, batchIds: ['one', 'two', 'three'], failures: [{
        testName: 'Product.Tests.Unstable', batchId: 'one', runId: 'one-run', members: ['AGT-1'],
        atUtc: '2026-11-05T12:00:00Z', errorExcerpt: 'Error Message: timed out', flakyRerunPassed: true,
      }],
    }] });
    await Promise.resolve();
    fixture.detectChanges();
    await fixture.whenStable();
    expect(fixture.nativeElement.querySelector('[data-testid="batch-failed-tests"]').textContent)
      .toContain('3 batches · 4 runs · 3 member sets');
    expect(fixture.nativeElement.querySelector('[data-testid="batch-failed-tests"]').textContent)
      .toContain('Flaky suspect');
    fixture.nativeElement.querySelector('[aria-label="Create fix card for Product.Tests.Unstable"]').click();
    http.expectOne('/api/watch-paths').flush([{ name: 'Demo', path: '/tmp/demo' }]);
    const create = http.expectOne(request => request.method === 'POST' && request.url === '/api/tasks');
    expect(create.request.body).toEqual(expect.objectContaining({
      title: 'Fix flaky test: Product.Tests.Unstable', watchPath: '/tmp/demo',
      targetState: '0-backlog', taskType: 'bug', kind: 'task',
    }));
    expect(create.request.body.promptMarkdown).toContain('Batches: one, two, three.');
    expect(create.request.body.promptMarkdown).toContain('run one-run');
    expect(create.request.body.promptMarkdown).toContain('Error Message: timed out');
    create.flush({ id: 'fix-1' });
    await fixture.whenStable();
    const form = TestBed.inject(CreateTaskFormService);
    expect(form.visible()).toBe(false);
    expect(closed).toHaveBeenCalled();
    expect(open).toHaveBeenCalledWith('/tmp/demo', 'fix-1');
  });

  it('keeps the panel open and says so when the fix card cannot be created', async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const open = vi.spyOn(TestBed.inject(TaskReferenceNavigationService), 'openCreatedTask').mockImplementation(() => undefined);
    const closed = vi.fn();
    const fixture = TestBed.createComponent(BatchPanelComponent);
    fixture.componentRef.setInput('project', 'Demo');
    fixture.componentRef.setInput('closed', closed);
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/Demo/batch-gate/state?history=10').flush(redHalvingState);
    http.expectOne('/api/projects/Demo/batch-gate/failed-tests?windowDays=7').flush({ project: 'Demo', windowDays: 7, tests: [{
      testName: 'Product.Tests.Broken', batches: 1, runs: 1, distinctMemberSets: 1,
      firstFailureUtc: '2026-11-05T12:00:00Z', lastFailureUtc: '2026-11-05T12:00:00Z',
      latestErrorExcerpt: '', flakyRerunPassed: false, flakySuspect: false, batchIds: ['one'], failures: [],
    }] });
    await Promise.resolve();
    fixture.detectChanges();
    await fixture.whenStable();
    const button = () => fixture.nativeElement.querySelector('[aria-label="Create fix card for Product.Tests.Broken"]') as HTMLButtonElement;
    button().click();
    http.expectOne('/api/watch-paths').flush([{ name: 'Other', path: '/tmp/other' }]);
    await fixture.whenStable();
    expect(fixture.nativeElement.querySelector('[data-testid="batch-failed-tests"] [role="alert"]').textContent)
      .toContain('This project is no longer available for a fix card.');
    button().click();
    http.expectOne('/api/watch-paths').flush([{ name: 'Demo', path: '/tmp/demo' }]);
    http.expectOne(request => request.method === 'POST' && request.url === '/api/tasks')
      .flush({ error: 'disk full' }, { status: 500, statusText: 'Server Error' });
    await fixture.whenStable();
    expect(fixture.nativeElement.querySelector('[data-testid="batch-failed-tests"] [role="alert"]').textContent)
      .toContain('Could not create the fix card. Try again.');
    expect(button().disabled).toBe(false);
    expect(closed).not.toHaveBeenCalled();
    expect(open).not.toHaveBeenCalled();
  });

  it('marks a red no isolation child reproduced on the batch and in the ranking', async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(BatchPanelComponent);
    fixture.componentRef.setInput('project', 'Demo');
    fixture.componentRef.setInput('closed', vi.fn());
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    const state = {
      ...redHalvingState,
      dailySummary: { phaseMinutes: {}, sameCodeRerunMinutesByPurpose: { 'flaky-suspect-regate': 12.4, 'flaky-test-rerun': 1.5 } },
      batches: [{
        ...redHalvingState.batches[0],
        flakySuspect: { redRunId: 'run-7', failedTests: ['Product.Tests.Unstable'], markedAtUtc: '2026-11-16T03:00:00Z',
          active: true, regate: { regateBatchId: 'batch-9', memberKeys: ['AGT-2'], outcome: 'passed', minutes: 12.4,
            recordedAtUtc: '2026-11-16T03:13:00Z' } },
      }, { ...redHalvingState.batches[1], batchId: 'batch-9', sameCodeRerunOfRunId: 'run-7', phase: 'published' }],
    };
    http.expectOne('/api/projects/Demo/batch-gate/state?history=10').flush(state);
    http.expectOne('/api/projects/Demo/batch-gate/failed-tests?windowDays=7').flush({ project: 'Demo', windowDays: 7, tests: [{
      testName: 'Product.Tests.Unstable', batches: 1, runs: 1, distinctMemberSets: 1,
      firstFailureUtc: '2026-11-16T03:00:00Z', lastFailureUtc: '2026-11-16T03:00:00Z',
      latestErrorExcerpt: '', flakyRerunPassed: false, flakySuspect: true, flakySuspectRuns: 1, batchIds: ['batch-7'],
      failures: [{ testName: 'Product.Tests.Unstable', batchId: 'batch-7', runId: 'run-7', members: ['AGT-2'],
        atUtc: '2026-11-16T03:00:00Z', errorExcerpt: '', flakyRerunPassed: false, flakySuspectRun: true }],
    }] });
    await Promise.resolve();
    fixture.detectChanges();
    await fixture.whenStable();
    const element: HTMLElement = fixture.nativeElement;
    const mark = element.querySelector('#batch-batch-7 [data-testid="batch-flaky-suspect"]')!.textContent!;
    expect(mark).toContain('Flaky suspect');
    expect(mark).toContain('the same-code re-gate passed (12.4 min). No per-card suite ran.');
    expect(mark).toContain('Failing tests: Product.Tests.Unstable.');
    expect(element.querySelector('#batch-batch-9 [data-testid="batch-same-code-rerun"]')!.textContent)
      .toContain('Same-code re-gate of red run run-7');
    const ranking = element.querySelector('[data-testid="batch-failed-tests"]')!.textContent!;
    expect(ranking).toContain('1 run not reproduced on the same code');
    expect(ranking).toContain('Flaky suspect');
    expect(element.querySelector('[data-testid="batch-same-code-reruns"]')!.textContent)
      .toContain('Same-code reruns: 12.4 min flaky suspect re-gates · 1.5 min failed-test reruns.');
  });

  it('shows missing evidence as an incomplete ranking instead of an empty history', async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(BatchPanelComponent);
    fixture.componentRef.setInput('project', 'Demo');
    fixture.componentRef.setInput('closed', vi.fn());
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/Demo/batch-gate/state?history=10').flush(redHalvingState);
    http.expectOne('/api/projects/Demo/batch-gate/failed-tests?windowDays=7').flush({
      project: 'Demo', windowDays: 7, pendingEvidenceRuns: 1, tests: [],
    });
    await Promise.resolve();
    fixture.detectChanges();
    await fixture.whenStable();
    expect(fixture.nativeElement.querySelector('[data-testid="batch-failure-evidence-pending"]').textContent)
      .toContain('evidence for 1 batch run is temporarily unavailable');
    expect(fixture.nativeElement.querySelector('[data-testid="batch-failed-tests"]').textContent)
      .not.toContain('No failed tests in this window.');
    http.verify();
  });
  it('shows what the bisection proved per member and offers a fix card for a deterministic failure', async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    vi.spyOn(TestBed.inject(TaskReferenceNavigationService), 'openCreatedTask').mockImplementation(() => undefined);
    const fixture = TestBed.createComponent(BatchPanelComponent);
    fixture.componentRef.setInput('project', 'Demo');
    fixture.componentRef.setInput('closed', vi.fn());
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/Demo/batch-gate/state?history=10').flush(isolatedRedState);
    http.expectOne('/api/projects/Demo/batch-gate/failed-tests?windowDays=7').flush({ project: 'Demo', windowDays: 7, tests: [{
      testName: 'Checkout.Tests.TotalsIncludeShipping', batches: 1, runs: 3, distinctMemberSets: 3,
      firstFailureUtc: '2026-11-09T09:15:00Z', lastFailureUtc: '2026-11-09T09:51:00Z',
      latestErrorExcerpt: 'Error Message: Expected 12.50', flakyRerunPassed: false, flakySuspect: false,
      batchIds: ['batch-17'], failures: [{
        testName: 'Checkout.Tests.TotalsIncludeShipping', batchId: 'batch-17', runId: 'run-17', members: ['AGT-2'],
        atUtc: '2026-11-09T09:51:00Z', errorExcerpt: 'Error Message: Expected 12.50', flakyRerunPassed: false,
      }, {
        testName: 'Checkout.Tests.TotalsIncludeShipping', batchId: 'batch-14', runId: 'run-14',
        members: ['AGT-1', 'AGT-2', 'AGT-3', 'AGT-4'], atUtc: '2026-11-09T09:15:00Z', errorExcerpt: '', flakyRerunPassed: false,
      }],
    }] });
    await Promise.resolve();
    fixture.detectChanges();
    await fixture.whenStable();
    const host = fixture.nativeElement as HTMLElement;
    const isolation = host.querySelector('#batch-batch-14 [data-testid="batch-isolation"]')!;
    const rows = [...isolation.querySelectorAll<HTMLElement>('[data-testid="batch-isolation-member"]')];
    expect(rows.map(row => [row.dataset['taskKey'], row.querySelector('[data-testid="batch-isolation-status"]')!.textContent!.trim()]))
      .toEqual([['AGT-1', 'Proven green'], ['AGT-2', 'Proven red'], ['AGT-3', 'Proven green'], ['AGT-4', 'Proven green']]);
    const culprit = rows[1];
    expect([...culprit.querySelectorAll('[data-testid="batch-proven-red-test"]')].map(test => test.textContent))
      .toEqual(['Checkout.Tests.TotalsIncludeShipping', 'Checkout.Tests.EmptyCartHasNoTotal']);
    expect(culprit.querySelector('[data-testid="batch-proven-red-excerpt"]')!.textContent).toContain('Expected 12.50');
    expect(culprit.querySelector<HTMLAnchorElement>('[data-testid="batch-proven-red-evidence"]')!.getAttribute('href'))
      .toBe('/api/projects/Demo/batch-gate/isolation-evidence?parentBatchId=batch-14&taskKey=AGT-2');
    expect(culprit.textContent).toContain('Proved by batch batch-17, run run-17');
    // Child batches carry no isolation list of their own.
    expect(host.querySelector('#batch-batch-17 [data-testid="batch-isolation"]')).toBeNull();
    const runs = host.querySelector('[data-testid="batch-failure-runs"]')!.textContent!.replace(/\s+/g, ' ');
    expect(runs).toContain('batch-17 · run run-17 · members AGT-2 · proved AGT-2 red');
    expect(runs).toContain('batch-14 · run run-14 · members AGT-1, AGT-2, AGT-3, AGT-4');
    host.querySelector<HTMLButtonElement>('[aria-label="Create fix card for Checkout.Tests.TotalsIncludeShipping"]')!.click();
    http.expectOne('/api/watch-paths').flush([{ name: 'Demo', path: '/tmp/demo' }]);
    const create = http.expectOne(request => request.method === 'POST' && request.url === '/api/tasks');
    expect(create.request.body.title).toBe('Fix failing test: Checkout.Tests.TotalsIncludeShipping');
    expect(create.request.body.promptMarkdown).toContain('Batch isolation proved AGT-2 red in batch batch-17, run run-17.');
    create.flush({ id: 'fix-2' });
    await fixture.whenStable();
  });
  it('shows each formed batch at its flight queue position, oldest first', async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(BatchPanelComponent);
    fixture.componentRef.setInput('project', 'Demo');
    fixture.componentRef.setInput('closed', vi.fn());
    await fixture.whenStable();
    const formed = (batchId: string, taskKey: string) => ({ batchId, phase: 'formed', queuePosition: batchId === 'batch-old' ? 1 : 2,
      baseSha: 'b'.repeat(40), members: [{ taskKey, replay: 'pending' as const, released: false }], runs: [] });
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/Demo/batch-gate/state?history=10').flush({
      ...redHalvingState,
      batches: [formed('batch-new', 'AGT-6'), formed('batch-old', 'AGT-5')],
      flightQueue: [
        { batchId: 'batch-old', position: 1, queuedSinceUtc: '2026-11-10T03:47:00Z', size: 1, taskKeys: ['AGT-5'] },
        { batchId: 'batch-new', position: 2, queuedSinceUtc: '2026-11-10T04:50:00Z', size: 1, taskKeys: ['AGT-6'] },
      ],
    });
    http.expectOne('/api/projects/Demo/batch-gate/failed-tests?windowDays=7').flush({ project: 'Demo', windowDays: 7, tests: [] });
    await Promise.resolve();
    fixture.detectChanges();
    await fixture.whenStable();
    const queue = fixture.nativeElement.querySelector('[data-testid="batch-flight-queue"]') as HTMLElement;
    const rows = [...queue.querySelectorAll('li')].map(row => (row.textContent ?? '').replace(/\s+/g, ' ').trim());
    expect(rows[0]).toContain('Position 1 · batch-old');
    expect(rows[1]).toContain('Position 2 · batch-new');
    expect([...fixture.nativeElement.querySelectorAll('[data-testid="batch-queue-position"]')]
      .map(item => (item as HTMLElement).textContent?.trim()))
      .toEqual(['flight queue position 2 of 2', 'flight queue position 1 of 2']);
    http.verify();
  });
  it('F14: opens with the red batch and running batches before statistics and history', async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(BatchPanelComponent);
    fixture.componentRef.setInput('project', 'Demo');
    fixture.componentRef.setInput('closed', vi.fn());
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/Demo/batch-gate/state?history=10').flush({ ...isolatedRedState,
      gateSlots: { busy: 1, total: 3 },
      batches: [{ ...isolatedRedState.batches[0], batchId: 'batch-19', parentBatchId: null, phase: 'running' },
        ...isolatedRedState.batches] });
    http.expectOne('/api/projects/Demo/batch-gate/failed-tests?windowDays=7').flush({ project: 'Demo', windowDays: 7, tests: [] });
    await Promise.resolve();
    fixture.detectChanges();
    await fixture.whenStable();
    const body = document.body.querySelector('[data-testid="batch-panel-body"]') as HTMLElement;
    const active = body.querySelector('[data-testid="batch-active"]') as HTMLElement;
    expect(body.firstElementChild).toBe(active);
    expect(active.querySelector('h3')!.textContent).toBe('Red and running batches');
    expect([...active.querySelectorAll('article')].map(article => article.id)).toEqual(['batch-batch-14', 'batch-batch-19']);
    const slots = body.querySelector('[data-testid="batch-gate-slot-usage"]') as HTMLElement;
    expect(active.compareDocumentPosition(slots) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    const recent = body.querySelector('[data-testid="batch-recent"]') as HTMLElement;
    expect(recent.querySelector('h3')!.textContent).toBe('Recent batches');
    expect(recent.querySelector('#batch-batch-14')).toBeNull();
    expect(recent.querySelector('#batch-batch-18')).not.toBeNull();
    expect(document.body.querySelectorAll('#batch-batch-14')).toHaveLength(1);
  });
  it('names the current lane idle cause and the idle minutes per cause', async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(BatchPanelComponent);
    fixture.componentRef.setInput('project', 'Demo');
    fixture.componentRef.setInput('closed', vi.fn());
    await fixture.whenStable();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/Demo/batch-gate/state?history=10').flush({
      ...redHalvingState,
      laneIdle: {
        current: { cause: 'per-task-holder', detail: 'a direct per-task integration holds the project reservation',
          batchId: 'batch-old', sinceUtc: '2026-11-16T04:00:00Z', minutes: 12 },
        last24Hours: { perTaskHolderMinutes: 12, restartRecoveryMinutes: 3, plannerMinutes: 0 },
        last7Days: { perTaskHolderMinutes: 40, restartRecoveryMinutes: 9, plannerMinutes: 1 },
        intervals: [],
      },
    });
    http.expectOne('/api/projects/Demo/batch-gate/failed-tests?windowDays=7').flush({ project: 'Demo', windowDays: 7, tests: [] });
    await Promise.resolve();
    fixture.detectChanges();
    await fixture.whenStable();
    const text = (selector: string) => (fixture.nativeElement.querySelector(selector) as HTMLElement | null)
      ?.textContent?.replace(/\s+/g, ' ').trim();
    expect(text('[data-testid="batch-lane-idle-current"]')).toContain('Per-task holder');
    expect(text('[data-testid="batch-lane-idle-current"]')).toContain('a direct per-task integration holds the project reservation');
    expect(text('[data-testid="batch-lane-idle-totals"]')).toContain('per-task holder 12 min');
    expect(text('[data-testid="batch-lane-idle-totals"]')).toContain('restart recovery 3 min');
    http.verify();
  });
});
