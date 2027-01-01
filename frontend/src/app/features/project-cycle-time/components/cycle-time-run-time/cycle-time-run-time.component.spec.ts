import { describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { CycleTimeRunTimeComponent } from './cycle-time-run-time.component';
import { runTimeCardsFixture, runTimeDocsOnlyFixture, runTimeFixture } from './run-time-fixtures';
import { dayColumns, formatHours, formatShare, shareSegments } from './run-time-format';

function flushDailyUse(http: HttpTestingController): void {
  for (const request of http.match(r => r.url === '/api/cycle-time/run-time/daily-use')) {
    if (!request.cancelled) request.flush({ since: '2026-01-01', until: '2026-01-02', machines: [], days: [] });
  }
}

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
    http.expectOne(r => r.url === '/api/projects/Demo/cycle-time/run-time/cards').flush(runTimeCardsFixture());
    http.expectOne(r => r.url === '/api/projects/Demo/cycle-time/run-time/docs-only').flush(runTimeDocsOnlyFixture());
    fixture.detectChanges();
    await fixture.whenStable();
    const root: HTMLElement = fixture.nativeElement;

    expect(root.querySelector('[data-testid="run-time-coverage"]')?.textContent).toContain('983');
    expect(root.querySelector('[data-metric="coding-model"] strong')?.textContent).toContain('14.3 %');
    expect(root.querySelector('[data-metric="review-median"] strong')?.textContent).toContain('13.3 min');
    expect(root.querySelectorAll('[data-testid="run-time-resources"] tbody')).toHaveLength(3);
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
    expect(root.querySelector('[data-metric="high-load"] strong')?.textContent).toContain('52.3 %');
    expect(root.querySelector('[data-testid="run-time-load-pressure-table"] tr[data-source="coding"][data-category="build"]')?.textContent).toContain('80.9 %');
    flushDailyUse(http);
    http.verify();
  });

  it('hides the resource section for older responses with no host readings field', async () => {
    const { fixture, http } = await mount();
    const legacy = runTimeFixture();
    delete legacy.workerResources;
    http.expectOne(r => r.url.endsWith('/run-time')).flush(legacy);
    http.expectOne(r => r.url.endsWith('/cards')).flush(runTimeCardsFixture());
    http.expectOne(r => r.url.endsWith('/docs-only')).flush(runTimeDocsOnlyFixture());
    fixture.detectChanges();
    await fixture.whenStable();
    const root: HTMLElement = fixture.nativeElement;
    expect(root.querySelector('[data-testid="run-time-resources"]')).toBeNull();
    expect(root.querySelector('[data-metric="cpu"] strong')?.textContent).toContain('1,830 s');
    flushDailyUse(http);
    http.verify();
  });

  it('renders builds per card by stage, waits from the cycle-time report and the per-card table', async () => {
    const { fixture, http } = await mount();
    http.expectOne(r => r.url === '/api/projects/Demo/cycle-time/run-time').flush(runTimeFixture());
    const cards = http.expectOne(r => r.url === '/api/projects/Demo/cycle-time/run-time/cards');
    expect(cards.request.params.get('window')).toBe('7d');
    cards.flush(runTimeCardsFixture());
    http.expectOne(r => r.url === '/api/projects/Demo/cycle-time/run-time/docs-only').flush(runTimeDocsOnlyFixture());
    fixture.detectChanges();
    await fixture.whenStable();
    const root: HTMLElement = fixture.nativeElement;

    const coding = root.querySelector('[data-testid="run-time-builds-table"] tr[data-stage="coding"]')?.textContent ?? '';
    expect(coding).toContain('323 of 330');
    expect(coding).toContain('1522');
    expect(coding).toContain('17');
    expect(root.querySelector('[data-testid="run-time-reviews-per-card"]')?.textContent).toContain('mean 2.8');
    const reviewSlot = root.querySelector('[data-testid="run-time-waits-table"] tr[data-wait="reviewSlot"]')?.textContent ?? '';
    expect(reviewSlot).toContain('5.9 h');
    expect(reviewSlot).toContain('66.0 %');
    expect(root.querySelector('[data-testid="run-time-waits-table"] tr[data-wait="humanWait"]')).not.toBeNull();
    expect(root.querySelectorAll('[data-testid="run-time-card-days-chart"] [data-day]').length).toBe(6);
    expect(root.querySelectorAll('[data-testid="run-time-card-days-table"] tbody tr').length).toBe(6);

    const rows = () => root.querySelectorAll('[data-testid="run-time-card-table"] tbody tr').length;
    expect(rows()).toBe(25);
    (root.querySelector('[data-testid="run-time-cards-toggle"]') as HTMLButtonElement).click();
    fixture.detectChanges();
    await fixture.whenStable();
    expect(rows()).toBe(30);

    const opened: { jobId: string; watchPath: string }[] = [];
    fixture.componentInstance.openTask.subscribe(e => opened.push(e));
    (root.querySelector('[data-testid="run-time-card-table"] tr[data-task="CYC-101"] button') as HTMLButtonElement).click();
    expect(opened).toEqual([{ jobId: 'CYC-101', watchPath: '/srv/demo' }]);
    flushDailyUse(http);
    http.verify();
  });

  it('shows a cards error without hiding the run-time numbers', async () => {
    const { fixture, http } = await mount();
    http.expectOne(r => r.url === '/api/projects/Demo/cycle-time/run-time').flush(runTimeFixture());
    http.expectOne(r => r.url === '/api/projects/Demo/cycle-time/run-time/cards')
      .flush({ error: 'cards failed' }, { status: 500, statusText: 'Server Error' });
    http.expectOne(r => r.url === '/api/projects/Demo/cycle-time/run-time/docs-only').flush(runTimeDocsOnlyFixture());
    fixture.detectChanges();
    await fixture.whenStable();
    const root: HTMLElement = fixture.nativeElement;
    expect(root.querySelector('[data-testid="run-time-cards-error"]')?.textContent).toContain('cards failed');
    expect(root.querySelector('[data-metric="coding-model"]')).not.toBeNull();
    flushDailyUse(http);
    http.verify();
  });

  it('renders the documentation-only cards with their time sinks and opens a card', async () => {
    const { fixture, http } = await mount();
    http.expectOne(r => r.url === '/api/projects/Demo/cycle-time/run-time').flush(runTimeFixture());
    http.expectOne(r => r.url === '/api/projects/Demo/cycle-time/run-time/cards').flush(runTimeCardsFixture());
    const docs = http.expectOne(r => r.url === '/api/projects/Demo/cycle-time/run-time/docs-only');
    expect(docs.request.params.get('window')).toBe('7d');
    expect(docs.request.params.get('limit')).toBe('20');
    docs.flush(runTimeDocsOnlyFixture());
    fixture.detectChanges();
    await fixture.whenStable();
    const root: HTMLElement = fixture.nativeElement;

    expect(root.querySelector('[data-testid="run-time-docs-only-coverage"]')?.textContent).toContain('36 changed a path outside');
    expect(root.querySelector('[data-metric="claim-to-integrated"] strong')?.textContent).toContain('40.0 min');
    expect(root.querySelector('[data-metric="sinks"] strong')?.textContent).toContain('Ready before claim, Coding round');
    const largest = Array.from(root.querySelectorAll('[data-testid="run-time-docs-only-stages"] tr.rtd__largest'))
      .map(e => e.getAttribute('data-stage'));
    expect(largest).toEqual(['ready', 'coding']);
    const card = root.querySelector('[data-testid="run-time-docs-only-cards"] tr[data-task="DOC-3"]')?.textContent ?? '';
    expect(card).toContain('gpt-5.4-mini');
    expect(card).toContain('$1.90');

    const opened: { jobId: string; watchPath: string }[] = [];
    fixture.componentInstance.openTask.subscribe(e => opened.push(e));
    (root.querySelector('[data-testid="run-time-docs-only-cards"] tr[data-task="DOC-1"] button') as HTMLButtonElement).click();
    expect(opened).toEqual([{ jobId: 'DOC-1', watchPath: '/srv/demo' }]);
    flushDailyUse(http);
    http.verify();
  });

  it('switches the hours-per-day chart to reviews and shows the empty and error states', async () => {
    const { fixture, http } = await mount();
    http.expectOne(r => r.url === '/api/projects/Demo/cycle-time/run-time').flush(runTimeFixture());
    http.expectOne(r => r.url === '/api/projects/Demo/cycle-time/run-time/cards').flush(runTimeCardsFixture());
    http.expectOne(r => r.url === '/api/projects/Demo/cycle-time/run-time/docs-only').flush(runTimeDocsOnlyFixture());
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
    http.expectOne(r => r.url.endsWith('/run-time') && r.params.get('window') === '30d').flush(empty);
    http.expectOne(r => r.url.endsWith('/cards') && r.params.get('window') === '30d').flush(runTimeCardsFixture());
    http.expectOne(r => r.url.endsWith('/docs-only') && r.params.get('window') === '30d').flush(runTimeDocsOnlyFixture());
    fixture.detectChanges();
    await fixture.whenStable();
    expect(root.querySelector('[data-testid="run-time-empty"]')).not.toBeNull();

    fixture.componentRef.setInput('window', '7d');
    fixture.detectChanges();
    await fixture.whenStable();
    http.expectOne(r => r.url.endsWith('/run-time') && r.params.get('window') === '7d').flush({ error: 'boom' }, { status: 500, statusText: 'Server Error' });
    http.expectOne(r => r.url.endsWith('/cards') && r.params.get('window') === '7d').flush(runTimeCardsFixture());
    http.expectOne(r => r.url.endsWith('/docs-only') && r.params.get('window') === '7d').flush(runTimeDocsOnlyFixture());
    fixture.detectChanges();
    await fixture.whenStable();
    expect(root.querySelector('[data-testid="run-time-error"]')?.textContent).toContain('boom');
    flushDailyUse(http);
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
