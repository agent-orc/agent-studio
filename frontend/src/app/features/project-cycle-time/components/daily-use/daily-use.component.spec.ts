import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { beforeEach, describe, expect, it } from 'vitest';
import dailyResponse from '../../../../../../../testdata/daily-use.json';
import type { DailyHost } from '../../models/daily-use.model';
import { DailyUseComponent } from './daily-use.component';

describe('DailyUseComponent', () => {
  beforeEach(async () => {
    await TestBed.configureTestingModule({
      imports: [DailyUseComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();
  });

  function setup() {
    const fixture = TestBed.createComponent(DailyUseComponent);
    const http = TestBed.inject(HttpTestingController);
    const root: HTMLElement = fixture.nativeElement;
    fixture.detectChanges();
    return { fixture, http, root };
  }

  it('renders the response executed by DailyUseEndpoint through the report model', () => {
    const { fixture, http, root } = setup();
    http.expectOne('/api/cycle-time/run-time/daily-use?period=30d').flush(dailyResponse);
    fixture.detectChanges();
    const host: DailyHost = dailyResponse.days[0].host;
    expect(fixture.componentInstance.report()?.days[0].host).toEqual(host);
    expect(root.querySelector('[data-testid="daily-reading"]')?.textContent).toContain('0.08 h covered');
    root.querySelector<HTMLButtonElement>('button[aria-expanded]')!.click();
    fixture.detectChanges();
    const cells = root.querySelectorAll('tbody tr[aria-current="date"] td');
    expect(Array.from(cells, cell => cell.textContent?.trim())).toEqual([
      expect.stringMatching(/0\.08 h$/), expect.stringMatching(/22% \/ 22% \/ 22%$/),
      expect.stringMatching(/8\.0 GiB \/ 8\.0 GiB$/), expect.stringMatching(/4$/), expect.stringMatching(/1 \/ 1$/),
    ]);
    expect(root.textContent).toContain('2 / 2 / 2');
    http.verify();
  });

  it('leaves days empty, shows coverage and sampled runs, and replaces the period', () => {
    const { fixture, http, root } = setup();
    const machine = { id: 'm', name: 'Builder' };
    const host = { hours: 6, cpuMean: 25, cpuP95: 45, cpuMax: 50, memoryMeanBytes: 2 ** 30, memoryMaxBytes: 2 ** 31 };
    const runs = [{ kind: 'coding', total: 4, measured: 3, cgroup: 1, processTree: 2,
      cores: { count: 3, median: 1, p90: 2, max: 3 }, peakBytes: null }];
    http.expectOne('/api/cycle-time/run-time/daily-use?period=30d').flush({
      since: '2026-12-01', until: '2026-12-04', machines: [machine],
      days: [{ machine, day: '2026-12-02', host, runs }],
    });
    fixture.detectChanges();
    expect(root.querySelectorAll('[role="group"][aria-label$="by day"]')).toHaveLength(2);
    expect(root.querySelector('[data-testid="daily-reading"]')?.textContent).toContain('6 h covered');
    expect(root.querySelectorAll('button[data-date]')).toHaveLength(6);
    expect(root.querySelectorAll('[data-date] i')).toHaveLength(2);
    expect(root.querySelector('[data-date="2026-12-01"] i')).toBeNull();
    expect(root.textContent).toContain('2 sampled');
    expect(root.textContent).toContain('1 / 2 / 3');
    root.querySelector<HTMLButtonElement>('button[aria-expanded]')!.click();
    fixture.detectChanges();
    expect(root.querySelector('tbody')?.textContent).toContain('6 h');
    expect(root.querySelector('tbody')?.textContent).toContain('25% / 45% / 50%');
    const year = Array.from(root.querySelectorAll('button')).find(b => b.textContent?.trim() === '1 year');
    year!.click();
    fixture.detectChanges();
    http.expectOne('/api/cycle-time/run-time/daily-use?period=1y').flush({ machines: [], days: [] });
    fixture.detectChanges();
    expect(root.textContent).toContain('No completed days');
    expect(root.querySelectorAll('[role="group"][aria-label$="by day"]')).toHaveLength(0);
    http.verify();
  });

  it('reuses machine and day elements when snapshots reorder and values change', () => {
    const { fixture, http, root } = setup();
    const first = { id: 'one', name: 'Compiler' };
    const second = { id: 'two', name: 'Tester' };
    const day = '2026-12-01';
    const host = {
      hours: 2, cpuP95: 45, load1: 2, slotsMean: 1, slotsMax: 2, cpuMean: 25, cpuMax: 55,
      memoryMeanBytes: null, memoryMaxBytes: null,
    };
    const runs = [{ kind: 'coding' as const, total: 1, measured: 1, cgroup: 1, processTree: 0, cores: null, peakBytes: null }];
    const response = {
      since: day, until: '2026-12-03', machines: [first, second],
      days: [{ machine: first, day, host, runs }, { machine: second, day, host, runs }],
    };
    http.expectOne(r => r.params.get('period') === '30d').flush(response);
    fixture.detectChanges();
    const picker = root.querySelector('select')!;
    const option = picker.options[1];
    picker.value = second.id;
    picker.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    const row = root.querySelector('tbody tr');
    const bar = root.querySelector<HTMLButtonElement>('[data-date="2026-12-01"]')!;
    bar.click();
    fixture.detectChanges();
    expect(root.querySelector('[data-testid="daily-reading"]')?.textContent).toContain('2 h covered');
    fixture.componentInstance.report.set({
      ...response, machines: [second, first],
      days: [{ machine: second, day, host: { ...host, hours: 8 }, runs: [{ ...runs[0], total: 7 }] }],
    });
    fixture.detectChanges();
    expect(picker.options[0]).toBe(option);
    expect(picker.value).toBe(second.id);
    expect(root.querySelector('tbody tr')).toBe(row);
    expect(row?.textContent).toContain('1 / 7');
    expect(root.querySelector('[data-date="2026-12-01"]')).toBe(bar);
    expect(root.querySelector('[data-testid="daily-reading"]')?.textContent).toContain('8 h covered');
    http.verify();
  });

  it('cancels the superseded request and retries the failed period', () => {
    const { fixture, http, root } = setup();
    const old = http.expectOne(r => r.params.get('period') === '30d');
    const ninety = Array.from(root.querySelectorAll('button')).find(b => b.textContent?.trim() === '90 days');
    ninety!.click();
    fixture.detectChanges();
    expect(old.cancelled).toBe(true);
    http.expectOne(r => r.params.get('period') === '90d').error(new ProgressEvent('error'));
    fixture.detectChanges();
    const retry = root.querySelector<HTMLButtonElement>('[role="alert"] button')!;
    expect(retry.textContent).toContain('Retry');
    retry.click();
    fixture.detectChanges();
    expect(root.querySelector('[role="alert"]')).toBeNull();
    http.expectOne(r => r.params.get('period') === '90d').flush({ machines: [], days: [] });
    fixture.detectChanges();
    expect(root.textContent).toContain('No completed days');
    http.verify();
  });
});
