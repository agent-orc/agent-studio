import { studioHint } from '../../../../../testing/studio-hint';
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
  const latencyRequest = http.expectOne('/api/diagnostics/api-latency');
  return { fixture, request, memoryRequest, latencyRequest, host: fixture.nativeElement as HTMLElement };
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

  it('shows the five highest hourly p95 routes and the independent warning states', async () => {
    const { fixture, request, memoryRequest, latencyRequest, host } = await mount();
    request.flush(snapshot());
    memoryRequest.flush(memory());
    const row = (route: string, p95Ms: number, maxMs: number, count: number) =>
      ({ method: 'GET', route, p50Ms: 1, p95Ms, maxMs, count });
    latencyRequest.flush({
      asOfUtc: '2026-12-10T20:30:00Z',
      checkedAtUtc: '2026-12-10T20:29:00Z',
      lastHour: [
        row('/api/very-busy', 2, 4, 90_000),
        row('/api/tasks/grouped', 2500, 3250, 12),
        row('/api/search', 100, 400, 40),
        row('/api/projects/{projectName}/test-runs', 9000, 17_765, 1),
        row('/api/usage/cockpit', 315, 568, 8),
        row('/api/tasks/archive', 800, 950, 10),
      ],
      last24Hours: [row('/api/older', 100_000, 110_000, 1)],
      warnings: [
        { method: 'GET', route: '/api/tasks/grouped', thresholdMs: 2000, minimumCount: 10, status: 'warning' },
        { method: 'POST', route: '/api/tasks/{jobId}/move', thresholdMs: 5000, minimumCount: 3, status: 'ok' },
      ],
    });
    fixture.detectChanges();

    const rows = Array.from(host.querySelectorAll('[data-testid="api-latency-routes"] tbody tr'));
    expect(rows).toHaveLength(5);
    expect(rows.map(element => element.querySelector('code')?.textContent?.trim())).toEqual([
      'GET /api/projects/{projectName}/test-runs', 'GET /api/tasks/grouped', 'GET /api/tasks/archive',
      'GET /api/usage/cockpit', 'GET /api/search',
    ]);
    expect(Array.from(rows[0].querySelectorAll('td')).map(cell => cell.textContent?.trim()))
      .toEqual(['GET /api/projects/{projectName}/test-runs', '9,000', '17,765', '1']);
    const warnings = Array.from(host.querySelectorAll('[data-testid="api-latency-warning"]'));
    expect(warnings.map(element => element.getAttribute('data-status'))).toEqual(['warning', 'ok']);
    expect(warnings[0].textContent).toContain('Board reads slow');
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

  it('lists the byte-budgeted caches with their entries, size and budget', async () => {
    const { fixture, request, memoryRequest, host } = await mount();
    request.flush(snapshot());
    const mib = 1024 ** 2;
    memoryRequest.flush(memory({
      caches: {
        estimatedBytes: 70.5 * mib,
        budgetBytes: 320 * mib,
        items: [
          { name: 'git-sha-range', owner: 'GitService', entries: 140, estimatedBytes: 12.25 * mib, budgetBytes: 64 * mib, estimateMethod: 'walked value graph' },
          { name: 'board-bodies', owner: 'BoardReadConcurrencyGate', entries: 6, estimatedBytes: 51 * mib, budgetBytes: 64 * mib, estimateMethod: 'body byte length' },
          { name: 'search-task-text', owner: 'GlobalSearchIndexes', entries: 3778, estimatedBytes: 7.25 * mib, budgetBytes: 128 * mib, estimateMethod: '2 bytes per char' },
          { name: 'git-head-keyed', owner: 'GitService', entries: 0, estimatedBytes: 0, budgetBytes: 64 * mib, estimateMethod: 'walked value graph' },
        ],
      },
    }));
    fixture.detectChanges();
    expect(host.querySelector('[data-testid="api-memory-caches-summary"]')?.textContent).toMatch(/70\.5\s+of\s+320\s+MiB/);
    const rows = Array.from(host.querySelectorAll('[data-testid="api-memory-caches"] tbody tr'));
    expect(rows.map(row => row.getAttribute('data-cache'))).toEqual(['git-sha-range', 'board-bodies', 'search-task-text', 'git-head-keyed']);
    expect(rows[1].textContent).toContain('Board bodies');
    expect(rows[1].textContent).toContain('51.0');
    expect(rows[2].textContent).toContain('3778');
    expect(rows[2].textContent).toContain('128');
    expect(studioHint(rows[0].querySelector('td'))).toBe('walked value graph');
  });

  it('shows no cache table for a host without cache readings', async () => {
    const { fixture, request, memoryRequest, host } = await mount();
    request.flush(snapshot());
    memoryRequest.flush(memory());
    fixture.detectChanges();
    expect(host.querySelector('[data-testid="api-memory"]')).not.toBeNull();
    expect(host.querySelector('[data-testid="api-memory-caches"]')).toBeNull();
  });

  it('shows the directories the file watchers cover', async () => {
    const { fixture, request, memoryRequest, host } = await mount();
    request.flush(snapshot());
    memoryRequest.flush(memory({
      fileWatches: {
        watchers: 3,
        watchedDirectories: 412,
        excludedSubtrees: 2100,
        owners: [
          { owner: 'task-folders', watchers: 1, watchedDirectories: 380, excludedSubtrees: 2100 },
          { owner: 'git-state', watchers: 2, watchedDirectories: 32, excludedSubtrees: 0 },
        ],
      },
    }));
    fixture.detectChanges();
    const line = host.querySelector('[data-testid="api-file-watches"]')?.textContent?.replace(/\s+/g, ' ') ?? '';
    expect(line).toContain('File watchers cover 412 directories.');
    expect(line).toContain('task-folders 380, git-state 32.');
    expect(line).toContain('Left out: 2100 folders such as archived cards');
  });

  it('shows no file watch line for an API without the count', async () => {
    const { fixture, request, memoryRequest, host } = await mount();
    request.flush(snapshot());
    memoryRequest.flush(memory());
    fixture.detectChanges();
    expect(host.querySelector('[data-testid="api-file-watches"]')).toBeNull();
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

  it('lists the largest bounded caches with their size and limit (AGT-4799)', async () => {
    const { fixture, request, memoryRequest, host } = await mount();
    request.flush(snapshot());
    memoryRequest.flush(memory({
      boundedCaches: [
        { owner: 'PipelineExecutionLog', cache: 'records', entries: 12, estimatedBytes: 1024 ** 2, limitBytes: 64 * 1024 ** 2, limitEntries: null, onMiss: 'file' },
        { owner: 'AgentMessageBusStore', cache: 'window:agent-taskboard', entries: 41250, estimatedBytes: 9.5 * 1024 ** 2, limitBytes: null, limitEntries: 50000, onMiss: 'day files' },
        { owner: 'AttemptAuthorityService', cache: 'review-subjects', entries: 0, estimatedBytes: 0, limitBytes: 64 * 1024 ** 2, limitEntries: null, onMiss: 'subject files' },
      ],
    }));
    fixture.detectChanges();
    const rows = Array.from(host.querySelectorAll('[data-testid="api-memory-bounded-caches"] tbody tr'))
      .map(row => Array.from(row.querySelectorAll('td')).map(cell => cell.textContent?.trim()));
    expect(rows).toEqual([
      ['AgentMessageBusStore window:agent-taskboard', '41,250', '9.5', '50,000 entries'],
      ['PipelineExecutionLog records', '12', '1.0', '64.0 MiB'],
      ['AttemptAuthorityService review-subjects', '0', '0.0', '64.0 MiB'],
    ]);
  });

  it('shows no cache table for a host without bounded caches', async () => {
    const { fixture, request, memoryRequest, host } = await mount();
    request.flush(snapshot());
    memoryRequest.flush(memory());
    fixture.detectChanges();
    expect(host.querySelector('[data-testid="api-memory-bounded-caches"]')).toBeNull();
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
