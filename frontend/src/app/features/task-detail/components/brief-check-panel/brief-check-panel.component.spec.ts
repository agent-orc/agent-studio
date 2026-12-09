import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { beforeEach, describe, expect, it } from 'vitest';
import type { BriefCheckRecord, TaskInfo } from '../../../../models/task.model';
import { BriefCheckPanelComponent } from './brief-check-panel.component';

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
  beforeEach(() => TestBed.configureTestingModule({
    imports: [BriefCheckPanelComponent],
    providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
  }));

  function render(state: string, briefCheck: BriefCheckRecord | null) {
    const fixture = TestBed.createComponent(BriefCheckPanelComponent);
    fixture.componentRef.setInput('task', { id: 'AGT-9001', watchPath: '/test/project', state, briefCheck } as TaskInfo);
    fixture.detectChanges();
    return fixture;
  }

  it('renders nothing without a brief check', () => {
    expect(render('1-preparation', null).nativeElement.querySelector('[data-testid="brief-check-panel"]')).toBeNull();
  });

  it('shows the findings and releases the card with run anyway', () => {
    const fixture = render('1-preparation', FINDINGS);
    const element: HTMLElement = fixture.nativeElement;

    expect(element.querySelector('[data-testid="brief-check-state"]')?.textContent).toContain('2 findings');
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

  it('offers only skip while the check holds a Ready card', () => {
    const fixture = render('2-ready', { status: 'pending', updatedAt: '2026-12-08T09:00:00Z' });
    const element: HTMLElement = fixture.nativeElement;

    expect(element.querySelector('[data-testid="brief-check-state"]')?.textContent).toContain('Brief check');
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
