import { describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { UpdateCenterComponent } from './update-center.component';
import { UpdateClientService } from '../../../../services/update.service';
import { DevToolsService } from '../../../../services/dev-tools.service';
import { ErrorDialogService } from '../../../../services/error-dialog.service';
import { UpdateStatus } from '../../../../models/update-service.model';

/**
 * Generated start test: creates the component and renders it once. A failed
 * creation or a failed first render fails the test. Stub missing providers and
 * seed required inputs in this file.
 */
describe('UpdateCenterComponent (smoke)', () => {
  it('compiles + instantiates without throwing', async () => {
    await TestBed.configureTestingModule({
      imports: [UpdateCenterComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(UpdateCenterComponent);
    fixture.detectChanges();
    expect(fixture.componentInstance).toBeTruthy();
  });

  it('renders the running release, exact CAR/CAC identities, and approved-tag comparison', async () => {
    const status = signal<UpdateStatus | null>({
      phase: 'idle', phaseLabel: null, message: null, currentRunId: null,
      startedAt: null, finishedAt: null, headLocal: 'appcommit', headOrigin: 'candidate',
      behindBy: 0, pendingCommits: [], lastFetchAt: null, lastUpdateAt: null,
      lastSuccessAt: null, lastRunFinishedAt: null, lastRunHeadBefore: null,
      lastRunHeadAfter: null, isRunning: false, backendReachable: true,
      serviceVersion: '1.0.0', productVersion: '1.2.0', mode: 'manual',
      verificationFailures: null, autoRollbackEnabled: false,
      runningVersion: {
        tag: 'v1.2.0', version: '1.2.0', commit: 'appcommit', dirty: false,
        deployedAt: '2026-07-17T10:00:00Z', builtAt: '2026-07-17T10:00:00Z',
        integrity: 'sha256-app', legacy: false,
        codingAgentRunner: { name: 'CodingAgentRunner', version: '0.5.0', tag: 'v0.5.0', commit: 'carcommit', integrity: 'sha512-car' },
        codingAgentChat: { name: 'coding-agent-chat', version: '0.1.0', tag: 'v0.1.0', commit: 'caccommit', integrity: 'sha512-cac' },
      },
      mainVersion: null, developVersion: null,
      releaseComparison: {
        allowed: true, direction: 'Upgrade', summary: 'upgrade', errors: [],
        latestApprovedTag: 'v1.3.0', offline: false,
      },
    });
    const client = {
      centerOpen: signal(true), status, isRunning: signal(false),
      serviceUnreachable: signal(false), closeCenter: () => undefined,
      refreshNow: async () => undefined, readHistory: async () => [],
      trigger: async () => ({ runId: 'run', phase: 'preparing', message: 'ok' }),
    };

    await TestBed.configureTestingModule({
      imports: [UpdateCenterComponent],
      providers: [
        provideZonelessChangeDetection(),
        { provide: UpdateClientService, useValue: client },
        { provide: DevToolsService, useValue: { flags: signal({ updateStableEnabled: false, deleteE2EJobsEnabled: false }) } },
        { provide: ErrorDialogService, useValue: { show: () => undefined } },
      ],
    }).compileComponents();

    const fixture = TestBed.createComponent(UpdateCenterComponent);
    fixture.detectChanges();
    const text = document.body.textContent ?? '';
    expect(text).toContain('v1.2.0');
    expect(text).toContain('CAR 0.5.0');
    expect(text).toContain('CAC 0.1.0');
    expect(text).toContain('Latest approved: v1.3.0');
    fixture.destroy();
  });
});
