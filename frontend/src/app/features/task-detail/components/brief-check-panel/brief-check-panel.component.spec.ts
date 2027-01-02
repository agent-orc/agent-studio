import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { AuthService } from '../../../../services/auth.service';
import { beforeEach, describe, expect, it } from 'vitest';
import type { BriefCheckRecord, TaskInfo } from '../../../../models/task.model';
import { BriefCheckPanelComponent, describeBriefCheck } from './brief-check-panel.component';

const FINDINGS: BriefCheckRecord = {
  status: 'findings',
  checkedAt: '2026-12-08T09:00:00Z',
  model: 'gpt-6.2-sol',
  thinkingLevel: 'medium',
  costUsd: 0.004,
  guideVersion: '1.0.0',
  findings: [
    { item: '3', quote: 'Use the column layout described in AGT-4500.', proposal: 'Write the columns into the brief.' },
    { item: '4', quote: 'The Excel export follows in a later card.', proposal: 'Name the follow-up card by key.' },
  ],
};

describe('BriefCheckPanelComponent', () => {
  const status = signal<{ user: { role: string } } | null>(null);
  beforeEach(() => {
    status.set(null);
    TestBed.configureTestingModule({
      imports: [BriefCheckPanelComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([]),
        { provide: AuthService, useValue: { status } }],
    });
  });

  function render(state: string, briefCheck: BriefCheckRecord | null) {
    const fixture = TestBed.createComponent(BriefCheckPanelComponent);
    fixture.componentRef.setInput('task', { id: 'AGT-9001', watchPath: '/test/project', state, briefCheck } as TaskInfo);
    fixture.detectChanges();
    return fixture;
  }

  it('renders nothing without a brief check', () => {
    expect(render('1-preparation', null).nativeElement.querySelector('[data-testid="brief-check-panel"]')).toBeNull();
  });

  it('leaves a passed check to the head of the tab', () => {
    const passed: BriefCheckRecord = { status: 'pass', model: 'claude-opus-5-5', checkedAt: '2026-12-28T00:09:00' };
    expect(render('2-ready', passed).nativeElement.querySelector('[data-testid="brief-check-panel"]')).toBeNull();
    expect(describeBriefCheck(passed)).toMatchObject({ label: 'Complete', note: 'checked by Opus 5.5, 28 Dec, 00:09' });
    expect(describeBriefCheck(FINDINGS)).toMatchObject({ label: 'Has gaps', note: '2 findings' });
  });

  it('shows the findings and releases the card with run anyway', () => {
    const fixture = render('1-preparation', FINDINGS);
    const element: HTMLElement = fixture.nativeElement;

    expect(element.querySelector('h2')?.textContent).toContain('2 findings');
    const items = element.querySelectorAll('[data-testid="brief-check-findings"] li');
    expect(items.length).toBe(2);
    expect(items[0].textContent).toContain('Checklist item 3');
    expect(items[0].textContent).toContain('Write the columns into the brief.');
    expect(element.querySelector('[data-testid="brief-check-meta"]')?.textContent).toContain('$0.0040');

    const reason = element.querySelector<HTMLInputElement>('[data-testid="brief-check-reason"]')!;
    reason.value = 'The layout is in the repository.';
    reason.dispatchEvent(new Event('input'));
    element.querySelector<HTMLButtonElement>('[data-testid="brief-check-run-anyway"]')!.click();

    const request = TestBed.inject(HttpTestingController).expectOne((candidate) =>
      candidate.url === '/api/tasks/AGT-9001/brief-check/run-anyway' && candidate.method === 'POST');
    expect(request.request.body).toEqual({ reason: 'The layout is in the repository.' });
    expect(request.request.params.get('watchPath')).toBe('/test/project');
    request.flush({ briefCheck: { ...FINDINGS, status: 'released' } });
    expect(fixture.componentInstance.pending()).toBeNull();
  });

  it('sends an owner disagreement only after a reason is entered', () => {
    status.set({ user: { role: 'owner' } });
    const fixture = render('1-preparation', {
      ...FINDINGS,
      findings: [{ item: 'Card steward', quote: '', proposal: 'Use project rules.',
        reason: 'Project decisions belong in project data.', sources: ['N-12'], teamMemberInstanceId: 'prs_steward' }],
    });
    const element: HTMLElement = fixture.nativeElement;
    const button = element.querySelector<HTMLButtonElement>('[data-testid="brief-check-disagree"]')!;
    expect(element.textContent).toContain('N-12');
    expect(button.disabled).toBe(true);
    fixture.componentInstance.reason.set('The scope is installation-wide.');
    fixture.detectChanges();
    button.click();
    const request = TestBed.inject(HttpTestingController).expectOne('/api/tasks/AGT-9001/brief-check/disagree?watchPath=/test/project');
    expect(request.request.body).toEqual({ reason: 'The scope is installation-wide.' });
    request.flush({ briefCheck: { status: 'released', actorAction: 'disagree' } });
  });

  it('offers only skip while the check holds a Ready card', () => {
    const fixture = render('2-ready', { status: 'pending', updatedAt: '2026-12-08T09:00:00Z' });
    const element: HTMLElement = fixture.nativeElement;

    expect(element.querySelector('h2')?.textContent).toContain('Brief check');
    expect(element.querySelector('[data-testid="brief-check-run-anyway"]')).toBeNull();
    element.querySelector<HTMLButtonElement>('[data-testid="brief-check-skip"]')!.click();
    TestBed.inject(HttpTestingController).expectOne('/api/tasks/AGT-9001/brief-check/skip?watchPath=/test/project')
      .flush({ briefCheck: { status: 'skipped' } });
  });

  it('names the reason of an unavailable check and offers no action', () => {
    const element: HTMLElement = render('2-ready', { status: 'unavailable', reason: 'timeout' }).nativeElement;

    expect(element.textContent).toContain('the check took longer than five minutes');
    expect(element.querySelector('[data-testid="brief-check-skip"]')).toBeNull();
  });
});
