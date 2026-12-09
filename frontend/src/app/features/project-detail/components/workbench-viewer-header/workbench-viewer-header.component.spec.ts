import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { EMPTY, of } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
import { TaskReferenceNavigationService } from '../../../../services/task-reference-navigation.service';
import { TaskService } from '../../../../services/task.service';
import type { WorkbenchDocument } from '../../../../models/project-docs.model';
import { LanePagerService } from '../../../task-detail/state/lane-pager.service';
import { WorkbenchViewerHeaderComponent } from './workbench-viewer-header.component';

const DOCUMENT: WorkbenchDocument = {
  workbench: {
    id: 'viewer-header',
    key: 'AGT-W4',
    title: 'Compact viewer header with a deliberately long title',
    summary: 'Detailed context stays out of the normal header row.',
    status: 'decision-pending',
    phase: 'decision-ready',
    updatedAtUtc: '2026-08-09T10:00:00Z',
    entryPath: 'docs/operations/viewer-header/index.html',
    valid: true,
    error: null,
    sourceTaskKeys: ['AGT-10'],
    relatedTaskKeys: ['AGT-12'],
    kind: 'plan',
    kindLabel: 'Plan',
    state: 'proposed',
    stateLabel: 'Proposed',
    column: 'proposed',
    columnLabel: 'Proposed',
    derivedState: 'in-delivery',
    derivedStateLabel: 'In delivery',
    derivedColumn: 'in-delivery',
    derivedReason: 'Cards: 1 of 3 done',
    stateCheck: true,
    owner: 'product-manager',
    ownerTitle: 'Product manager',
    contributors: ['quality-lead'],
    contributorTitles: ['Quality lead'],
    lifecycleHistory: [
      { state: 'review-requested', editedBy: 'operator', editedAtUtc: '2026-08-01T10:00:00Z', note: null },
      { state: 'proposed', editedBy: 'Operator', editedAtUtc: '2026-08-09T10:00:00Z', note: 'Ready for the decision.' },
    ],
  },
  states: [
    { state: 'draft', label: 'Draft', column: 'draft', columnLabel: 'Draft' },
    { state: 'proposed', label: 'Proposed', column: 'proposed', columnLabel: 'Proposed' },
    { state: 'in-delivery', label: 'In delivery', column: 'in-delivery', columnLabel: 'In delivery' },
    { state: 'current', label: 'Current', column: 'current', columnLabel: 'Current' },
    { state: 'archived', label: 'Archived', column: 'archived', columnLabel: 'Archived' },
  ],
  html: '<h1>Compact viewer header</h1>',
  branch: 'develop',
  revision: '1234567890abcdef',
  workingTreeModified: false,
  fingerprint: 'a'.repeat(64),
};

describe('WorkbenchViewerHeaderComponent', () => {
  it('does not call an accepted concept in implementation before a slice card started', async () => {
    await TestBed.configureTestingModule({
      imports: [WorkbenchViewerHeaderComponent],
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: TaskService, useValue: { getReferenceStatuses: () => of([]) } },
        { provide: TaskReferenceNavigationService, useValue: { openTaskKey: vi.fn() } },
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(WorkbenchViewerHeaderComponent);
    fixture.componentRef.setInput('projectName', 'Agent Studio');
    fixture.componentRef.setInput('document', {
      ...DOCUMENT,
      workbench: {
        ...DOCUMENT.workbench,
        key: null,
        sourceTaskKeys: [],
        relatedTaskKeys: [],
        status: 'decided',
        phase: 'shaping',
        state: 'in-delivery',
        stateLabel: 'In delivery',
        column: 'in-delivery',
        stateCheck: false,
      },
    });
    fixture.componentRef.setInput('decisionPoints', [
      { id: 'route', kind: 'single', label: 'Route', options: [], commentLabel: null },
    ]);
    fixture.detectChanges();

    const header = fixture.nativeElement as HTMLElement;
    expect(header.querySelector('[data-testid="workbench-viewer-status"]')?.getAttribute('aria-label'))
      .toBe('Status: In delivery');
    // AGT-3835: aria-label needs a role; the status dot is an image.
    expect(header.querySelector('[data-testid="workbench-viewer-status"]')?.getAttribute('role')).toBe('img');
    expect(header.querySelector('[data-testid="workbench-viewer-implementation-status"]')).toBeNull();
    expect(header.querySelector('[data-testid="workbench-viewer-open-decisions"]')?.textContent)
      .toContain('0 open');
  });

  it('keeps the head compact and shows manual refresh only while live updates are disconnected', async () => {
    const statuses = [
      {
        key: 'AGT-10',
        exists: true,
        taskKey: 'Agent Studio::source-card',
        title: 'Source implementation card',
        lane: '5-human-review',
        projectId: 'PROJ-2',
        projectName: 'Agent Studio',
        projectColor: null,
        merge: null,
        reviewGrade: null,
      },
      {
        key: 'AGT-11',
        exists: true,
        taskKey: 'Agent Studio::linked-card',
        title: 'Linked implementation card',
        lane: '3-progress',
        projectId: 'PROJ-2',
        projectName: 'Agent Studio',
        projectColor: null,
        merge: null,
        reviewGrade: null,
      },
      {
        key: 'AGT-12',
        exists: true,
        taskKey: 'Agent Studio::legacy-card',
        title: 'Legacy descriptor card',
        lane: '2-ready',
        projectId: 'PROJ-2',
        projectName: 'Agent Studio',
        projectColor: null,
        merge: null,
        reviewGrade: null,
      },
    ];
    const getReferenceStatuses = vi.fn(() => of(statuses));
    const openTaskKey = vi.fn(() => true);

    await TestBed.configureTestingModule({
      imports: [WorkbenchViewerHeaderComponent],
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        {
          provide: TaskService,
          useValue: {
            getReferenceStatuses,
            getCliModelCatalog: () => of({ models: [] }),
            taskEvents: EMPTY,
          },
        },
        { provide: TaskReferenceNavigationService, useValue: { openTaskKey } },
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(WorkbenchViewerHeaderComponent);
    fixture.componentRef.setInput('projectName', 'Agent Studio');
    fixture.componentRef.setInput('document', DOCUMENT);
    fixture.componentRef.setInput('decisionPoints', [
      { id: 'route', kind: 'single', label: 'Route', options: [], commentLabel: null },
      { id: 'density', kind: 'single', label: 'Density', options: [], commentLabel: null },
      { id: 'proof', kind: 'confirm', label: 'Proof', options: [], commentLabel: null },
    ]);
    fixture.componentRef.setInput('responses', [
      { decisionId: 'route', kind: 'single', selectedOptionIds: ['direct'], comment: null },
      { decisionId: 'density', kind: 'single', selectedOptionIds: ['compact'], comment: null },
      { decisionId: 'proof', kind: 'confirm', selectedOptionIds: ['capture'], comment: null },
    ]);
    fixture.componentRef.setInput('liveConnected', true);
    fixture.componentRef.setInput('connectionChangedAtUtc', '2026-08-11T10:00:00Z');
    fixture.componentRef.setInput('lastUpdatedAtUtc', '2026-08-11T10:02:00Z');
    fixture.detectChanges();

    expect(fixture.nativeElement.querySelector('[data-testid="workbench-viewer-open-decisions"]')?.textContent)
      .toContain('3 open');

    const http = TestBed.inject(HttpTestingController);
    const productState = http.expectOne(request => request.url === '/api/product-state');
    expect([productState.request.params.get('project'), productState.request.params.get('documents')])
      .toEqual(['Agent Studio', 'viewer-header']);
    productState.flush({
      project: 'Agent Studio', availability: 'complete', detail: null, computedAtUtc: '2026-12-08T09:00:00Z',
      branch: 'develop', tip: 'abc123', environments: [], releases: [], cards: [], paths: [],
      documents: [{
        subject: 'viewer-header', kind: 'document', state: 'on-develop', release: null, changedAfterRelease: false,
        plannedNotDeployed: ['Production'],
        environments: [{ environmentId: 'studio-instance', name: 'Production', kind: 'production', state: 'partial',
          release: null, sinceUtc: null, planned: true, liveCount: 1, total: 2 }],
        counts: { planned: 0, onDevelop: 1, released: 0, live: 1, noDelivery: 0, unknown: 0 },
      }],
    });
    http.expectOne('/api/projects/Agent%20Studio/workbenches/AGT-W4/references').flush({
      projectName: 'Agent Studio',
      workbenchKey: 'AGT-W4',
      workbenchId: 'viewer-header',
      legacyTaskKeys: ['AGT-12'],
      items: [
        {
          sourceKey: 'AGT-11',
          sourceJobId: 'linked-card',
          sourceTitle: 'Linked implementation card',
          sourceState: '3-progress',
          sourceWatchPath: '/projects/agent-studio',
          kind: 'workbenches',
        },
      ],
    });
    fixture.detectChanges();

    expect(getReferenceStatuses).toHaveBeenCalledWith(['AGT-11', 'AGT-12', 'AGT-10']);
    const header = fixture.nativeElement.querySelector('[data-testid="workbench-viewer-header"]');
    expect(header.querySelector('[data-testid="workbench-viewer-title"]').textContent).toContain(
      'Compact viewer header',
    );
    expect(
      header.querySelector('[data-testid="workbench-viewer-open-decisions"]').textContent,
    ).toContain('3 open');
    expect(
      header
        .querySelector('[data-testid="workbench-viewer-tasks"]')
        .querySelectorAll('app-task-reference-microcard'),
    ).toHaveLength(3);
    // The backend's derived state replaces the client-side implementation chip (AGT-4766).
    expect(header.querySelector('[data-testid="workbench-viewer-implementation-status"]')).toBeNull();
    expect(header.querySelector('[data-testid="workbench-viewer-kind"]')?.textContent?.trim()).toBe('Plan');
    expect(header.querySelector('[data-testid="workbench-viewer-state"]')?.textContent?.trim()).toBe('Proposed');
    expect(header.querySelector('[data-testid="workbench-viewer-status"]')?.getAttribute('data-column')).toBe('proposed');
    const check = header.querySelector('[data-testid="workbench-viewer-check"]');
    expect(check?.textContent).toContain('check');
    expect(check?.getAttribute('data-tone')).toBe('warning');
    expect(header.querySelector('[data-testid="workbench-viewer-owner"]')?.textContent?.trim()).toBe('Owner: Product manager');
    expect(header.querySelector('[data-testid="workbench-viewer-task-AGT-10"]')).toBeTruthy();
    const productStateBadge = header.querySelector('[data-testid="workbench-viewer-product-state"]') as HTMLElement;
    expect(productStateBadge.textContent?.trim()).toBe('On develop · 1 of 2 live');
    expect(productStateBadge.dataset['tone']).toBe('info');

    const taskLink = header.querySelector(
      '[data-testid="workbench-viewer-task-AGT-11"] a',
    ) as HTMLAnchorElement;
    taskLink.click();
    expect(openTaskKey).toHaveBeenCalledWith('Agent Studio::linked-card');

    const popover = document.querySelector(
      '[data-testid="workbench-viewer-details-popover"]',
    ) as HTMLElement;
    const disclosure = header.querySelector('.viewer-head__details') as HTMLDetailsElement;
    expect(disclosure.open).toBe(false);
    (
      header.querySelector('[data-testid="workbench-viewer-details-trigger"]') as HTMLElement
    ).click();
    fixture.detectChanges();
    expect(disclosure.open).toBe(true);
    expect(popover.textContent).toContain(DOCUMENT.workbench.summary);
    expect(popover.textContent).toContain('docs/operations/viewer-header/index.html');
    expect(popover.querySelector('[data-testid="workbench-decision-panel"]')).toBeTruthy();
    expect(popover.querySelector('[data-testid="workbench-viewer-connection-state"]')?.textContent)
      .toContain('Connected since');
    expect(popover.querySelector('[data-testid="workbench-viewer-connection-state"]')?.getAttribute('data-tone'))
      .toBe('success');
    expect(popover.querySelector('[data-testid="workbench-viewer-manual-refresh"]')).toBeNull();
    expect(header.querySelector('[data-testid="workbench-viewer-refresh"]')).toBeNull();
    expect(header.querySelector('[data-testid="workbench-viewer-stale-as-of"]')).toBeNull();

    const manualRefresh = vi.fn();
    fixture.componentInstance.manualRefresh.subscribe(manualRefresh);
    fixture.componentRef.setInput('liveConnected', false);
    fixture.detectChanges();

    expect(header.querySelector('[data-testid="workbench-viewer-stale-as-of"]')?.textContent)
      .toContain('Updates paused · as of');
    expect(header.querySelector('[data-testid="workbench-viewer-stale-state"]')?.getAttribute('data-tone'))
      .toBe('warning');
    expect(popover.querySelector('[data-testid="workbench-viewer-connection-state"]')?.textContent)
      .toContain('Disconnected since');
    const fallback = popover.querySelector(
      '[data-testid="workbench-viewer-manual-refresh"]',
    ) as HTMLButtonElement;
    expect(fallback).toBeTruthy();
    fallback.click();
    expect(manualRefresh).toHaveBeenCalledOnce();

    fixture.destroy();
    http.verify();
  });

  it('records a relevance review through the Dossier endpoint', async () => {
    await TestBed.configureTestingModule({
      imports: [WorkbenchViewerHeaderComponent],
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: TaskService, useValue: {
          getReferenceStatuses: () => of([]),
          getCliModelCatalog: () => of({ models: [] }),
          taskEvents: EMPTY,
        } },
        { provide: TaskReferenceNavigationService, useValue: { openTaskKey: vi.fn() } },
      ],
    }).compileComponents();
    // Simulate a browser tab with a restored lane-pager snapshot and a next task.
    TestBed.inject(LanePagerService).snapshot.set({
      lane: '2-ready',
      jobs: [
        { taskKey: 'wp::current', routeKey: 'AGT-1', id: 'current', watchPath: '/wp', title: null },
        { taskKey: 'wp::next', routeKey: 'AGT-2', id: 'next', watchPath: '/wp', title: null },
      ],
      index: 0,
      capturedAt: Date.now(),
    });
    const fixture = TestBed.createComponent(WorkbenchViewerHeaderComponent);
    fixture.componentRef.setInput('projectName', 'Agent Studio');
    fixture.componentRef.setInput('document', DOCUMENT);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/Agent%20Studio/workbenches/AGT-W4/references').flush({
      projectName: 'Agent Studio', workbenchKey: 'AGT-W4', workbenchId: 'viewer-header', legacyTaskKeys: [], items: [],
    });
    // An unknown product state renders no header block.
    http.expectOne(request => request.url === '/api/product-state').flush({
      project: 'Agent Studio', availability: 'complete', detail: null, computedAtUtc: null, branch: null, tip: null,
      environments: [], releases: [], cards: [], paths: [],
      documents: [{ subject: 'viewer-header', kind: 'document', state: 'unknown', release: null,
        changedAfterRelease: false, environments: [], plannedNotDeployed: [] }],
    });
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-viewer-product-state"]')).toBeNull();

    (fixture.nativeElement.querySelector('[data-testid="workbench-record-review"]') as HTMLButtonElement).click();
    fixture.detectChanges();
    const form = fixture.nativeElement.querySelector('[data-testid="workbench-review-form"]') as HTMLFormElement;
    const verdict = form.querySelector('[data-testid="workbench-review-verdict"]') as HTMLSelectElement;
    verdict.value = 'superseded';
    verdict.dispatchEvent(new Event('change'));
    const keys = form.querySelector('[data-testid="workbench-review-superseded-by"]') as HTMLInputElement;
    keys.value = 'AGT-W51';
    keys.dispatchEvent(new Event('input'));
    const note = form.querySelector('[data-testid="workbench-review-note"]') as HTMLTextAreaElement;
    note.value = 'A newer Dossier owns this decision.';
    note.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    (form.querySelector('[data-testid="workbench-review-save"]') as HTMLButtonElement).click();

    const request = http.expectOne('/api/projects/Agent%20Studio/workbenches/viewer-header/review');
    expect(request.request.method).toBe('PUT');
    expect(request.request.body).toEqual({
      verdict: 'superseded', supersededBy: ['AGT-W51'], reviewedBy: 'Operator', note: 'A newer Dossier owns this decision.',
    });
    request.flush({ success: true, workbenchId: 'viewer-header', review: request.request.body, revision: 'abc', error: null, errorCode: null });
    fixture.destroy();
    http.verify();
  });
});
