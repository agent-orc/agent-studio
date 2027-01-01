import { studioHint } from '../../../../testing/studio-hint';
import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { describe, expect, it, vi } from 'vitest';
import { BatchGateService } from '../../../services/batch-gate.service';
import { redHalvingState } from '../testing/batch-fixtures';
import { BatchMemberComponent } from './batch-member';
import { batchEjectionLabel } from '../../../models/batch-gate.model';

describe('BatchMemberComponent', () => {
  it('gives every recorded fallback rule a readable label', () => {
    for (const rule of ['planner-per-task', 'documentation-scope', 'batch-disabled',
      'batch-paused', 'batch-ejected', 'unattributable-replay', 'operator-eject',
      'already-integrated', 'emergency-admission', 'interrupted-gate']) {
      const label = batchEjectionLabel(rule);
      expect(label).toBeTruthy();
      expect(label).not.toContain(rule);
    }
  });
  it('names a red batch and its reason on the member card', async () => {
    const state = signal({ ...redHalvingState, members: { 'AGT-2': {
      status: 'in-batch' as const, batchId: 'batch-7', phase: 'red', position: 1, size: 2,
    } } });
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), {
      provide: BatchGateService, useValue: { state: () => state.asReadonly(), watch: () => vi.fn() },
    }] });
    const fixture = TestBed.createComponent(BatchMemberComponent);
    fixture.componentRef.setInput('project', 'Demo');
    fixture.componentRef.setInput('taskKey', 'AGT-2');
    await fixture.whenStable();
    const badge = fixture.nativeElement.querySelector('[data-testid="batch-member-badge"]') as HTMLElement;
    expect(badge.textContent).toContain('in a red batch: Suite failed; isolate the culprit');
    expect(studioHint(badge)).toBe('Suite failed; isolate the culprit');
  });
  it('shows a review fix wait on the card', async () => {
    const state = signal({ ...redHalvingState, members: { ...redHalvingState.members,
      'CARD-7': { status: 'review-fix' as const, reason: 'actionable review concern',
        reasonDetail: 'Fix round 1 of 1 must finish before batch admission.' },
    } });
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), {
      provide: BatchGateService, useValue: { state: () => state.asReadonly(), watch: () => vi.fn() },
    }] });
    const fixture = TestBed.createComponent(BatchMemberComponent);
    fixture.componentRef.setInput('project', 'Demo');
    fixture.componentRef.setInput('taskKey', 'CARD-7');
    await fixture.whenStable();
    const badge = fixture.nativeElement.querySelector('[data-testid="batch-member-badge"]') as HTMLElement;
    expect(badge.textContent).toContain('Review fix before batch');
    expect(studioHint(badge)).toContain('before batch admission');
  });
  it('shows a fallback badge from state membership without reading the board card', async () => {
    const state = signal(redHalvingState);
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), {
      provide: BatchGateService,
      useValue: { state: () => state.asReadonly(), watch: () => vi.fn() },
    }] });
    const fixture = TestBed.createComponent(BatchMemberComponent);
    fixture.componentRef.setInput('project', 'Demo');
    fixture.componentRef.setInput('taskKey', '/tmp/demo::AGT-4');
    fixture.componentRef.setInput('referenceKey', 'AGT-4');
    await fixture.whenStable();
    expect(fixture.nativeElement.textContent).toContain('Per-task fallback');
    expect(fixture.nativeElement.querySelector('[data-status="fallback"]')).toBeTruthy();
  });

  it('shows the paused-batch rule in plain language and its event on the card', async () => {
    const state = signal({ ...redHalvingState, members: { ...redHalvingState.members,
      'AGT-4': { status: 'fallback' as const, batchId: 'batch-1', fallbackRule: 'batch-paused',
        fallbackEvent: 'batch batch-1 paused: fresh gate verdict required' },
    } });
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), {
      provide: BatchGateService, useValue: { state: () => state.asReadonly(), watch: () => vi.fn() },
    }] });
    const fixture = TestBed.createComponent(BatchMemberComponent);
    fixture.componentRef.setInput('project', 'Demo');
    fixture.componentRef.setInput('taskKey', 'AGT-4');
    await fixture.whenStable();
    expect(fixture.nativeElement.querySelector('[data-testid="batch-member-badge"]').textContent)
      .toContain('Per-task fallback · batch paused');
    expect(fixture.nativeElement.querySelector('[data-testid="batch-member-event"]').textContent)
      .toContain('batch batch-1 paused: fresh gate verdict required');
    expect(fixture.nativeElement.querySelector('[data-testid="batch-member-event"]').textContent)
      .toContain('Red escalates; green integrates.');
  });

  it('names why an ejected member left its batch', async () => {
    const state = signal({
      ...redHalvingState,
      members: {
        ...redHalvingState.members,
        'AGT-9': {
          status: 'fallback' as const, batchId: 'batch-1', phase: 'published', position: 2, size: 3,
          reason: 'unattributable', reasonDetail: 'Immutable result ref does not resolve to the expected SHA.',
        },
      },
    });
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), {
      provide: BatchGateService,
      useValue: { state: () => state.asReadonly(), watch: () => vi.fn() },
    }] });
    const fixture = TestBed.createComponent(BatchMemberComponent);
    fixture.componentRef.setInput('project', 'Demo');
    fixture.componentRef.setInput('taskKey', 'AGT-9');
    await fixture.whenStable();
    const badge = fixture.nativeElement.querySelector('[data-testid="batch-member-badge"]') as HTMLElement;
    expect(badge.textContent).toContain('Per-task fallback · unattributable history');
    expect(badge.dataset['reason']).toBe('unattributable');
    expect(studioHint(badge)).toBe('Immutable result ref does not resolve to the expected SHA.');
  });

  it('names what a per-task fallback waits for on the card', async () => {
    const detail = 'engine decision orch_1 on the gate red is pending since 2026-11-09 22:55 UTC';
    const state = signal({
      ...redHalvingState,
      members: {
        ...redHalvingState.members,
        'AGT-12': {
          status: 'fallback' as const, reason: 'batch-ejected', reasonDetail: 'batch paused: unresolved-cohort',
          waitKind: 'engine-decision', waitingFor: detail, engineRunId: 'orch_1', engineStatus: 'pending',
        },
      },
    });
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), {
      provide: BatchGateService,
      useValue: { state: () => state.asReadonly(), watch: () => vi.fn() },
    }] });
    const fixture = TestBed.createComponent(BatchMemberComponent);
    fixture.componentRef.setInput('project', 'Demo');
    fixture.componentRef.setInput('taskKey', 'AGT-12');
    await fixture.whenStable();
    const badge = fixture.nativeElement.querySelector('[data-testid="batch-member-badge"]') as HTMLElement;
    expect(badge.textContent).toContain('Per-task fallback · ejected from batch · waits for engine decision');
    expect(studioHint(badge)).toBe(detail);
  });

  it('shows the pending approved push on its matching card', async () => {
    const matchingWait = {
      jobId: 'AGT-2', approvedSha: 'a'.repeat(40),
      sinceUtc: '2026-11-03T01:05:36Z', ageMinutes: 4.5, ageAlert: true,
      reason: 'The push worker or restart recovery must publish it to origin.',
    };
    const state = signal({ ...redHalvingState,
      pushWait: { ...matchingWait, jobId: 'AGT-1' },
      pushWaits: [{ ...matchingWait, jobId: 'AGT-1' }, matchingWait],
    });
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), {
      provide: BatchGateService,
      useValue: { state: () => state.asReadonly(), watch: () => vi.fn() },
    }] });
    const fixture = TestBed.createComponent(BatchMemberComponent);
    fixture.componentRef.setInput('project', 'Demo');
    fixture.componentRef.setInput('taskKey', 'AGT-2');
    fixture.componentRef.setInput('taskId', 'AGT-2');
    await fixture.whenStable();
    const badge = fixture.nativeElement.querySelector('[data-testid="task-card-integration-push-wait"]') as HTMLElement;
    expect(badge.textContent).toContain('4.5 min');
    expect(studioHint(badge)).toContain('restart recovery');
  });

  it('shows a red pre-check and its reason on the card', async () => {
    const state = signal({
      ...redHalvingState,
      members: {
        ...redHalvingState.members,
        'AGT-10': {
          status: 'pre-check-red' as const,
          preCheck: { outcome: 'red' as const, resultSha: 'a'.repeat(40), baseSha: 'b'.repeat(40),
            gateProfileDigest: 'digest', reason: 'RoutePermissionInventoryTests: POST /api/v1/routes',
            failedTests: ['RoutePermissionInventoryTests'], completedAtUtc: '2026-11-02T18:00:00Z' },
        },
      },
    });
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), {
      provide: BatchGateService,
      useValue: { state: () => state.asReadonly(), watch: () => vi.fn() },
    }] });
    const fixture = TestBed.createComponent(BatchMemberComponent);
    fixture.componentRef.setInput('project', 'Demo');
    fixture.componentRef.setInput('taskKey', 'AGT-10');
    await fixture.whenStable();
    const badge = fixture.nativeElement.querySelector('[data-testid="batch-member-badge"]') as HTMLElement;
    expect(badge.textContent).toContain('Pre-check red');
    expect(studioHint(badge)).toContain('/api/v1/routes');
  });
});
