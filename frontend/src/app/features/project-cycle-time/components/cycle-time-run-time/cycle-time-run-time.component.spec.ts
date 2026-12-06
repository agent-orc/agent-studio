import { describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { CycleTimeRunTimeComponent } from './cycle-time-run-time.component';
import { runTimeFixture } from './run-time-fixtures';
import { dayColumns, formatHours, formatShare, shareSegments } from './run-time-format';

describe('CycleTimeRunTimeComponent', () => {
  async function mount(window: '7d' | '30d' = '7d') {
    await TestBed.configureTestingModule({
      imports: [CycleTimeRunTimeComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();
    const fixture = TestBed.createComponent(CycleTimeRunTimeComponent);
    fixture.componentRef.setInput('projectName', 'Demo');
    fixture.componentRef.setInput('window', window);
    fixture.detectChanges();
    await fixture.whenStable();
    return { fixture, http: TestBed.inject(HttpTestingController) };
  }

  it('requests the window and renders metrics, shares, days, checks, load buckets and groups', async () => {
    const { fixture, http } = await mount();
    const request = http.expectOne(r => r.url === '/api/projects/Demo/cycle-time/run-time');
    expect(request.request.params.get('window')).toBe('7d');
    request.flush(runTimeFixture());
    fixture.detectChanges();
    await fixture.whenStable();
    const root: HTMLElement = fixture.nativeElement;

    expect(root.querySelector('[data-testid="run-time-coverage"]')?.textContent).toContain('983');
    expect(root.querySelector('[data-metric="coding-model"] strong')?.textContent).toContain('14.3 %');
    expect(root.querySelector('[data-metric="review-median"] strong')?.textContent).toContain('13.3 min');
    const codingSegments = Array.from(root.querySelectorAll('[data-kind="coding"] [data-category]')).map(e => e.getAttribute('data-category'));
    expect(codingSegments).toEqual(['build', 'tests', 'lintGuards', 'e2e', 'other', 'model']);
    expect(root.querySelector('[data-testid="run-time-shares-table"] tr[data-category="build"]')?.textContent).toContain('415.3 h');
    expect(root.querySelectorAll('[data-testid="run-time-days-table"] tbody tr').length).toBe(7);
    const buildRow = root.querySelector('[data-testid="run-time-check-table"] tr[data-check="agent-check build"][data-host="all"]');
    expect(buildRow?.textContent).toContain('1522');
    expect(buildRow?.textContent).toContain('43.0 %');
    expect(root.querySelectorAll('[data-testid="run-time-load-chart"] [data-bucket]').length).toBe(5);
    expect(root.querySelector('[data-testid="run-time-load-table"] tr[data-bucket="above-8x"]')?.textContent).toContain('55.0 %');
    expect(root.querySelector('[data-testid="run-time-groups"]')?.textContent).toContain('claude');
    expect(root.querySelector('[data-testid="run-time-review-outcomes"]')?.textContent).toContain('Pass 395');
    http.verify();
  });

  it('switches the hours-per-day chart to reviews and shows the empty and error states', async () => {
    const { fixture, http } = await mount();
    http.expectOne(r => r.url === '/api/projects/Demo/cycle-time/run-time').flush(runTimeFixture());
    fixture.detectChanges();
    await fixture.whenStable();
    const root: HTMLElement = fixture.nativeElement;
    (root.querySelector('[data-testid="run-time-days-review"]') as HTMLButtonElement).click();
    fixture.detectChanges();
    await fixture.whenStable();
    const header = Array.from(root.querySelectorAll('[data-testid="run-time-days-table"] thead th')).map(e => e.textContent?.trim());
    expect(header).toContain('Workspace preparation');

    fixture.componentRef.setInput('window', '30d');
    fixture.detectChanges();
    await fixture.whenStable();
    const empty = runTimeFixture();
    empty.coverage = { ...empty.coverage, codingAttempts: 0, reviews: 0, integrationChecks: 0 };
    http.expectOne(r => r.params.get('window') === '30d').flush(empty);
    fixture.detectChanges();
    await fixture.whenStable();
    expect(root.querySelector('[data-testid="run-time-empty"]')).not.toBeNull();

    fixture.componentRef.setInput('window', '7d');
    fixture.detectChanges();
    await fixture.whenStable();
    http.expectOne(r => r.params.get('window') === '7d').flush({ error: 'boom' }, { status: 500, statusText: 'Server Error' });
    fixture.detectChanges();
    await fixture.whenStable();
    expect(root.querySelector('[data-testid="run-time-error"]')?.textContent).toContain('boom');
    http.verify();
  });
});

describe('run-time format', () => {
  it('formats shares and hours', () => {
    expect(formatShare(0.365)).toBe('36.5 %');
    expect(formatShare(null)).toBe('–');
    expect(formatHours(1800)).toBe('30 min');
    expect(formatHours(954 * 3600)).toBe('954.0 h');
  });

  it('orders segments by category and drops empty ones', () => {
    const segments = shareSegments([
      { category: 'model', label: 'Model', seconds: 10, share: 0.5 },
      { category: 'other', label: 'Other', seconds: 0, share: 0 },
      { category: 'build', label: 'Build', seconds: 10, share: 0.5 },
    ]);
    expect(segments.map(s => s.category)).toEqual(['build', 'model']);
  });

  it('scales day columns to the busiest day', () => {
    const columns = dayColumns([
      { day: '2026-12-01T00:00:00Z', kind: 'coding', seconds: { build: 100, model: 100 } },
      { day: '2026-12-02T00:00:00Z', kind: 'coding', seconds: { build: 100 } },
      { day: '2026-12-02T00:00:00Z', kind: 'review', seconds: { tests: 500 } },
    ], 'coding');
    expect(columns.map(c => c.heightPercent)).toEqual([100, 50]);
    expect(columns[0].short).toBe('1');
    expect(columns[0].segments.map(s => s.percent)).toEqual([50, 50]);
  });
});
