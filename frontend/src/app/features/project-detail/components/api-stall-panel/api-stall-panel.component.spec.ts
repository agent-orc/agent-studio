import { provideZonelessChangeDetection } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting, HttpTestingController } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { afterEach, describe, expect, it } from 'vitest';
import type { ApiMemorySnapshot } from '../../../../models/api-memory.model';
import type { ApiStallSnapshot } from '../../../../models/api-stall.model';
import { ApiStallPanelComponent } from './api-stall-panel.component';

function snapshot(overrides: Partial<ApiStallSnapshot> = {}): ApiStallSnapshot {
  return {
    status: 'ok',
    checkedAtUtc: '2026-11-01T09:00:00Z',
    intervalMs: 500,
    warningThresholdMs: 1000,
    alarmThresholdMs: 5000,
    alarmWindowMinutes: 60,
    maxDelayMs: 0,
    recent: [],
    ...overrides,
  };
}

const GIB = 1024 ** 3;

function memory(overrides: Partial<ApiMemorySnapshot> = {}): ApiMemorySnapshot {
  return {
    status: 'ok',
    checkedAtUtc: '2026-12-06T22:01:54Z',
    startedAtUtc: '2026-12-06T21:57:25Z',
    intervalSeconds: 15,
    warningPercent: 70,
    criticalPercent: 85,
    usedBytes: 2 * GIB,
    limitBytes: 20 * GIB,
    limitSource: 'cgroup',
    percent: 10,
    gcHeapBytes: GIB,
    gcCommittedBytes: 2 * GIB,
    containerUsedBytes: 3 * GIB,
    peakBytes: 3 * GIB,
    peakAtUtc: '2026-12-06T21:59:49Z',
    startupPeakBytes: 3 * GIB,
    startupWindowMinutes: 10,
    lastCrossing: null,
    ...overrides,
  };
}

async function mount() {
  await TestBed.configureTestingModule({
    imports: [ApiStallPanelComponent],
    providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
  }).compileComponents();
  const fixture = TestBed.createComponent(ApiStallPanelComponent);
  const http = TestBed.inject(HttpTestingController);
  const request = http.expectOne('/api/diagnostics/api-stalls');
  const memoryRequest = http.expectOne('/api/diagnostics/api-memory');
  return { fixture, request, memoryRequest, host: fixture.nativeElement as HTMLElement };
}

describe('ApiStallPanelComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('stays quiet while no stall is recorded', async () => {
    const { fixture, request, memoryRequest, host } = await mount();
    memoryRequest.flush(memory());
    request.flush(snapshot());
    fixture.detectChanges();
    expect(host.querySelector('[data-testid="api-stall-status"]')?.textContent?.trim()).toBe('Responsive');
    expect(host.querySelector('[data-testid="api-stall-recent"]')).toBeNull();
    expect(host.textContent).toContain('No stall since the API started');
  });

  it('shows the alarm with the delay of each recent stall', async () => {
    const { fixture, request, memoryRequest, host } = await mount();
    memoryRequest.flush('unavailable', { status: 503, statusText: 'Unavailable' });
    request.flush(snapshot({
      status: 'alarm',
      maxDelayMs: 61_000,
      recent: [
        { detectedAtUtc: '2026-11-01T09:10:00Z', delayMs: 61_000, gcPauseMs: 58_200, threadPoolThreads: 1480, pendingWorkItems: 312, processThreads: 1530 },
        { detectedAtUtc: '2026-11-01T09:05:00Z', delayMs: 1_400, gcPauseMs: 0, threadPoolThreads: 40, pendingWorkItems: 2, processThreads: 90 },
      ],
    }));
    fixture.detectChanges();
    const panel = host.querySelector('[data-testid="api-stall-panel"]');
    expect(panel?.getAttribute('data-status')).toBe('alarm');
    expect(host.querySelector('[data-testid="api-stall-status"]')?.textContent?.trim()).toBe('Stalled');
    expect(host.querySelector('[data-testid="api-stall-summary"]')?.textContent).toContain('61.0 s');
    const rows = host.querySelectorAll('[data-testid="api-stall-recent"] tbody tr');
    expect(rows.length).toBe(2);
    expect(rows[0].getAttribute('data-alarm')).toBe('true');
    expect(rows[0].textContent).toContain('58.2 s');
    expect(rows[0].textContent).toContain('1480');
    expect(rows[1].getAttribute('data-alarm')).toBe('false');
  });

  it('shows the memory reading against the limit', async () => {
    const { fixture, request, memoryRequest, host } = await mount();
    request.flush(snapshot());
    memoryRequest.flush(memory());
    fixture.detectChanges();
    expect(host.querySelector('[data-testid="api-memory-status"]')?.textContent?.trim()).toBe('Memory normal');
    expect(host.querySelector('[data-testid="api-memory-summary"]')?.textContent).toContain('2.0 of 20.0 GiB');
    expect(host.querySelector('[data-testid="api-memory-crossing"]')).toBeNull();
  });

  it('names the warning crossing and the largest owners', async () => {
    const { fixture, request, memoryRequest, host } = await mount();
    request.flush(snapshot());
    memoryRequest.flush(memory({
      status: 'warning',
      usedBytes: 14.5 * GIB,
      percent: 72.5,
      lastCrossing: {
        detectedAtUtc: '2026-12-06T21:52:10Z',
        level: 'warning',
        usedBytes: 14.5 * GIB,
        limitBytes: 20 * GIB,
        percent: 72.5,
        gcHeapBytes: 13 * GIB,
        topConsumers: [
          { owner: 'TaskIndexCache', field: '_folderFacts', items: 4017, estimatedBytes: 300 * 1024 ** 2 },
          { owner: 'GitService', field: '_shaRangeCache', items: 512, estimatedBytes: 64 * 1024 ** 2 },
        ],
      },
    }));
    fixture.detectChanges();
    expect(host.querySelector('[data-testid="api-memory"]')?.getAttribute('data-status')).toBe('warning');
    expect(host.querySelector('[data-testid="api-memory-status"]')?.textContent?.trim()).toBe('Memory high');
    const crossing = host.querySelector('[data-testid="api-memory-crossing"]')?.textContent ?? '';
    expect(crossing).toContain('72.5');
    expect(crossing).toContain('TaskIndexCache._folderFacts about 300 MiB,');
    expect(crossing).toContain('GitService._shaRangeCache about 64 MiB.');
  });

  it('shows the allocation churn and its warning', async () => {
    const { fixture, request, memoryRequest, host } = await mount();
    request.flush(snapshot());
    memoryRequest.flush(memory({
      churnStatus: 'warning',
      allocationBytesPerSecond: 1229 * 1024 ** 2,
      gen2PerMinute: 12,
      gcPausePercent: 10.2,
      churnWindowSeconds: 300,
      churnWindowMinutes: 5,
      allocationWarningBytesPerSecond: 500 * 1024 ** 2,
      gen2WarningIntervalSeconds: 30,
      lastChurnCrossing: null,
    }));
    fixture.detectChanges();
    expect(host.querySelector('[data-testid="api-memory-churn"]')?.getAttribute('data-status')).toBe('warning');
    expect(host.querySelector('[data-testid="api-memory-churn-status"]')?.textContent?.trim()).toBe('Churn high');
    const summary = host.querySelector('[data-testid="api-memory-churn-summary"]')?.textContent?.replace(/\s+/g, ' ') ?? '';
    expect(summary).toContain('Allocation 1229 MiB/s, 12 gen2 collections per minute, 10.2 % of the time in GC pauses over the last 5.0 minutes.');
    expect(summary).toContain('5-minute average passes 500 MiB/s or one gen2 collection every 30 s.');
  });

  it('waits for a second reading before it shows a rate, and hides churn for an older host', async () => {
    const { fixture, request, memoryRequest, host } = await mount();
    request.flush(snapshot());
    memoryRequest.flush(memory({ churnStatus: 'ok', allocationBytesPerSecond: null, churnWindowMinutes: 5, allocationWarningBytesPerSecond: 500 * 1024 ** 2, gen2WarningIntervalSeconds: 30 }));
    fixture.detectChanges();
    expect(host.querySelector('[data-testid="api-memory-churn-status"]')?.textContent?.trim()).toBe('Churn normal');
    expect(host.querySelector('[data-testid="api-memory-churn-summary"]')?.textContent).toContain('appears after the second reading');

    fixture.componentInstance.memory.set(memory());
    fixture.detectChanges();
    expect(host.querySelector('[data-testid="api-memory"]')).not.toBeNull();
    expect(host.querySelector('[data-testid="api-memory-churn"]')).toBeNull();
  });

  it('shows no memory line for an answer that is not a memory reading', async () => {
    const { fixture, request, memoryRequest, host } = await mount();
    request.flush(snapshot());
    memoryRequest.flush([]);
    fixture.detectChanges();
    expect(host.querySelector('[data-testid="api-stall-panel"]')).not.toBeNull();
    expect(host.querySelector('[data-testid="api-memory"]')).toBeNull();
  });

  it('hides itself when the route cannot be read', async () => {
    const { fixture, request, memoryRequest, host } = await mount();
    memoryRequest.flush('forbidden', { status: 403, statusText: 'Forbidden' });
    request.flush('forbidden', { status: 403, statusText: 'Forbidden' });
    fixture.detectChanges();
    expect(host.querySelector('[data-testid="api-stall-panel"]')).toBeNull();
  });
});
