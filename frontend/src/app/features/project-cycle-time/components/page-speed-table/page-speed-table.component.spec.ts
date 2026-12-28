import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, describe, expect, it } from 'vitest';
import { pageSpeedChange, type PageSpeedMetric, type PageSpeedResponse, type PageSpeedRow } from '../../models/page-speed.model';
import { PageSpeedTableComponent } from './page-speed-table.component';

function metrics(readable: number | null, change: number | null): PageSpeedMetric[] {
  return [
    { id: 'readable', unit: 's', value: readable, limit: 2, change, over: (readable ?? 0) > 2 },
    { id: 'idle-main-thread', unit: 's', value: readable && 0.12, limit: 0.5, change: readable && 0, over: false },
    { id: 'data', unit: 'MB', value: readable && 2.31, limit: 5, change: readable && -0.4, over: false },
  ];
}

const ROWS: PageSpeedRow[] = [
  { id: 'overview', title: 'Overview', state: 'within', reason: null, metrics: metrics(1.4, null) },
  { id: 'board', title: 'Board', state: 'over', reason: null, metrics: metrics(2.64, 0.82) },
  { id: 'running-card', title: 'Running card', state: 'not-measured', reason: 'No card was running.', metrics: metrics(null, null) },
];

const RESPONSE: PageSpeedResponse = {
  setUp: true, deploy: { id: 'Deploy 100', version: 'v0.9.6' }, measuredAtUtc: '2026-12-28T09:06:00Z', notice: null, pages: ROWS,
};

describe('PageSpeedTableComponent (AGT-5639)', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  async function mount(answer: PageSpeedResponse | null) {
    TestBed.configureTestingModule({
      imports: [PageSpeedTableComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    const fixture = TestBed.createComponent(PageSpeedTableComponent);
    const http = TestBed.inject(HttpTestingController);
    const root = fixture.nativeElement as HTMLElement;
    const flush = async (body: PageSpeedResponse | null) => {
      const request = http.expectOne({ method: 'GET', url: '/api/diagnostics/page-speed' });
      if (body) request.flush(body); else request.flush('warming', { status: 503, statusText: 'Unavailable' });
      await fixture.whenStable();
    };
    await fixture.whenStable();
    await flush(answer);
    const text = (testid: string) => root.querySelector(`[data-testid="${testid}"]`)?.textContent?.replace(/\s+/g, ' ').trim() ?? null;
    return { root, flush, text };
  }

  it('shows each page with its values, limits, change and state', async () => {
    const { root, text } = await mount(RESPONSE);
    const rows = Array.from(root.querySelectorAll('[data-testid="page-speed-row"]'));
    const cells = rows.map(row => Array.from(row.querySelectorAll('td')).map(cell => cell.textContent!.replace(/\s+/g, ' ').trim()));

    expect(Array.from(root.querySelectorAll('th')).map(head => head.textContent!.trim())).toEqual([
      'Page', 'State', 'Readable after (limit 2 s)', 'Busy in 10 idle seconds (limit 0.5 s)', 'Data (limit 5 MB)',
    ]);
    expect(cells[0]).toEqual(['Overview', 'Within limit', '1.4 s First value', '0.12 s No change', '2.31 MB −0.4 MB']);
    expect(cells[1].slice(0, 3)).toEqual(['Board', 'Over limit', '2.64 s +0.82 s']);
    expect(cells[2]).toEqual(['Running card No card was running.', 'Not measured', '–', '–', '–']);
    expect(text('page-speed-deploy')).toContain('Measured after Deploy 100');
  });

  it('marks a page over its limit with an icon and the word', async () => {
    const { root } = await mount(RESPONSE);
    const state = root.querySelectorAll('[data-testid="page-speed-state"]')[1];
    expect(state.textContent).toContain('Over limit');
    expect(state.querySelector('svg')).not.toBeNull();
    expect(root.querySelectorAll('[data-testid="page-speed-over"]')).toHaveLength(1);
  });

  it('says that the measurement is not set up, or that no deploy was measured yet', async () => {
    const { root, text } = await mount({ ...RESPONSE, setUp: false, deploy: null });
    expect(text('page-speed-not-set-up')).toContain('PageSpeed:StudioUrl');
    expect(text('page-speed-empty')).toBeNull();
    expect(root.querySelector('table')).toBeNull();
  });

  it('shows the notice of a running measurement', async () => {
    const { text } = await mount({ ...RESPONSE, deploy: null, notice: 'The pages of Deploy 100 are being measured.' });
    expect(text('page-speed-notice')).toBe('The pages of Deploy 100 are being measured.');
    expect(text('page-speed-empty')).toBeNull();
  });

  it('reads the table again after a failed read', async () => {
    const { root, flush, text } = await mount(null);
    expect(text('page-speed-failed')).toContain('Could not read the speed of the pages.');
    root.querySelector<HTMLButtonElement>('[data-testid="page-speed-retry"]')!.click();
    await flush({ ...RESPONSE, deploy: null });
    expect(text('page-speed-failed')).toBeNull();
    expect(text('page-speed-empty')).toContain('No deploy was measured yet.');
  });
});

describe('pageSpeedChange', () => {
  it('rounds a tiny difference to no change', () => {
    expect(pageSpeedChange({ id: 'data', unit: 'MB', value: 1, limit: 5, change: 0.004, over: false })).toBe('No change');
  });
});
