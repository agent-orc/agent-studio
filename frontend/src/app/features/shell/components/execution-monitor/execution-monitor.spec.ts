import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { ExecutionMonitorComponent } from './execution-monitor';

describe('ExecutionMonitorComponent', () => {
  it('mounts in the Operations surface', () => {
    TestBed.configureTestingModule({
      imports: [ExecutionMonitorComponent],
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    const fixture = TestBed.createComponent(ExecutionMonitorComponent);
    fixture.detectChanges();
    expect(fixture.componentInstance).toBeTruthy();
  });

  it('names a review that waits for a free Claude slot (AGT-5225)', () => {
    TestBed.configureTestingModule({
      imports: [ExecutionMonitorComponent],
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    const fixture = TestBed.createComponent(ExecutionMonitorComponent);
    fixture.componentInstance.loading.set(false);
    fixture.componentInstance.queue.set({
      observedAt: '2026-12-27T09:00:00Z', boardAvailable: true, waitingWorkTruncated: false,
      stallEpisodesTruncated: false, stallEpisodes: [],
      waitingWork: [{
        taskKey: 'demo::a', cardReference: 'DEM-1', project: 'demo', lane: '4-auto-review',
        laneEntryAt: '2026-12-27T08:00:00Z', attemptId: 'review_1', attemptCreatedAt: '2026-12-27T08:00:00Z',
        lastDeliveredClaim: null, cause: 'claude-parallel-cap', unfulfilledDependencyCount: null,
        refusals: [], coverage: [],
      }],
    });
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[data-testid="execution-wait"]')?.textContent)
      .toContain('Waiting for a free Claude slot');
  });
});
