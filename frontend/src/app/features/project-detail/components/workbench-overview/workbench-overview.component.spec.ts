import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import type { TaskReferenceStatus } from '../../../../components/task-reference-microcard/task-reference-microcard';
import { serverDocumentState } from '../../../../models/testing/document-lifecycle.fixtures';
import type {
  WorkbenchOverview,
  WorkbenchOverviewItem,
  WorkbenchStatus,
} from '../../../../models/project-docs.model';
import { DossierCatalogueService } from '../../../../services/dossier-catalogue.service';
import { JobsHubClient } from '../../../../services/jobs-hub-client.service';
import { TaskReferenceNavigationService } from '../../../../services/task-reference-navigation.service';
import { WorkbenchOverviewComponent } from './workbench-overview.component';
import { ProductStateService } from '../../../../services/product-state.service';
import type { ProductStateResponse } from '../../../../models/product-state.model';
import { EMPTY } from 'rxjs';

function item(
  id: string,
  status: WorkbenchStatus,
  openDecisionCount = 0,
  pattern?: WorkbenchOverviewItem['workbench']['pattern'],
): WorkbenchOverviewItem {
  return {
    projectName: id.startsWith('other') ? 'Other' : 'Demo',
    workbench: {
      id,
      title: id,
      summary: `${id} summary`,
      status,
      phase: 'testing',
      updatedAtUtc: '2026-08-09T10:00:00Z',
      entryPath: `docs/${id}/index.html`,
      valid: true,
      error: null,
      sourceTaskKeys: [],
      openDecisionCount,
      pattern,
      ...serverDocumentState(status),
    },
  };
}

function taskStatus(key: string, lane: string, taskKey = `Demo::${key}`): TaskReferenceStatus {
  return {
    key,
    exists: true,
    taskKey,
    title: `${key} implementation`,
    lane,
    projectId: 'PROJ-001',
    projectName: 'Demo',
    projectColor: null,
    merge: null,
    reviewGrade: null,
  };
}

function overview(items: WorkbenchOverviewItem[], projectName: string | null = null): WorkbenchOverview {
  return {
    projectName,
    count: items.length,
    currentCount: items.filter(entry => ['active', 'decision-pending', 'decided'].includes(entry.workbench.status)).length,
    historyCount: items.filter(entry => ['archived', 'documented'].includes(entry.workbench.status)).length,
    items,
  };
}

/** These tests are about other behaviour; the board's product-state read answers nothing. */
const SILENT_PRODUCT_STATE = { provide: ProductStateService, useValue: { read: () => EMPTY } };

function productStateResponse(project: string, documents: ProductStateResponse['documents']): ProductStateResponse {
  return {
    project, availability: 'complete', detail: null, computedAtUtc: '2026-12-08T09:00:00Z', branch: 'develop',
    tip: 'abc123', environments: [], releases: [], cards: [], documents, paths: [],
  };
}

describe('WorkbenchOverviewComponent', () => {
  beforeEach(() => {
    sessionStorage.clear();
    for (const key of Object.keys(localStorage)) {
      if (key.startsWith('dossier-overview:')) localStorage.removeItem(key);
    }
    history.replaceState(null, '', '/#/workbenches?view=list');
  });

  afterEach(() => {
    vi.useRealTimers();
    history.replaceState(null, '', '/');
    document.querySelectorAll('.app-tooltip-overlay').forEach(element => element.remove());
  });

  it('hydrates metadata for a shared catalogue refresh and ignores replies for the superseded snapshot', async () => {
    await TestBed.configureTestingModule({
      imports: [WorkbenchOverviewComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), SILENT_PRODUCT_STATE],
    }).compileComponents();
    const fixture = TestBed.createComponent(WorkbenchOverviewComponent);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    const original = item('release', 'active');
    original.workbench.sourceTaskKeys = ['DEMO-1'];
    http.expectOne('/api/workbenches').flush(overview([original]));
    fixture.detectChanges();
    const oldReference = http.expectOne('/api/tasks/reference-status');
    expect(oldReference.request.body).toEqual({ keys: ['DEMO-1'] });

    TestBed.inject(DossierCatalogueService).invalidate();
    fixture.detectChanges();
    const updated = item('release', 'active');
    updated.workbench.sourceTaskKeys = ['DEMO-2'];
    http.expectOne('/api/workbenches').flush(overview([updated]));
    fixture.detectChanges();

    const newReference = http.expectOne('/api/tasks/reference-status');
    expect(newReference.request.body).toEqual({ keys: ['DEMO-2'] });
    newReference.flush({ items: [taskStatus('DEMO-2', '2-ready')] });
    oldReference.flush({ items: [taskStatus('DEMO-1', '2-ready')] });
    expect(fixture.componentInstance.referenceStatuses(updated).map(status => status.key)).toEqual(['DEMO-2']);
  });

  it('renders calm lifecycle rows and hydrates every current Dossier reference in one stable batch', async () => {
    vi.useFakeTimers();
    const openTaskKey = vi.fn(() => true);
    await TestBed.configureTestingModule({
      imports: [WorkbenchOverviewComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: TaskReferenceNavigationService, useValue: { openTaskKey } },
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(WorkbenchOverviewComponent);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    const pending = item('pending', 'decision-pending', 3, 'ui');
    pending.workbench.sourceTaskKeys = ['DEMO-17'];
    pending.workbench.linkedTaskKeys = ['AGT-2', 'AGT-1', 'AGT-404', 'DEMO-17'];
    pending.workbench.documentation = {
      eligible: false,
      totalCount: 3,
      terminalCount: 0,
      openCount: 3,
      missingCount: 1,
      references: [
        { key: 'AGT-2', exists: true, terminal: false, lane: '2-ready' },
        { key: 'AGT-1', exists: true, terminal: false, lane: '3-progress' },
        { key: 'AGT-404', exists: false, terminal: false, lane: null },
      ],
    };
    const active = item('active', 'active');
    active.workbench.relatedTaskKeys = ['AGT-1'];
    const tracking = item('tracking', 'decided');
    tracking.workbench.relatedTaskKeys = ['AGT-3'];
    tracking.workbench.documentation = {
      eligible: false,
      totalCount: 1,
      terminalCount: 0,
      openCount: 1,
      missingCount: 0,
      references: [{ key: 'AGT-3', exists: true, terminal: false, lane: '4-auto-review' }],
    };
    http.expectOne('/api/workbenches').flush(overview([
      pending,
      tracking,
      active,
      item('discarded', 'archived'),
      item('documented', 'documented'),
    ]));
    fixture.detectChanges();

    const productStateRequest = http.expectOne(request => request.url === '/api/product-state');
    expect(productStateRequest.request.params.get('project')).toBe('Demo');
    expect(productStateRequest.request.params.get('documents')).toBe('pending,tracking,active,discarded,documented');
    const release = {
      id: 'rel-3', version: '2026.12.07.3', commitSha: '0acd12a517', createdAtUtc: '2026-12-07T13:40:00Z',
      productVersion: '0.9.5', productTag: 'v0.9.5', commitsAfterTag: 3,
    };
    productStateRequest.flush(productStateResponse('Demo', [
      {
        subject: 'documented', kind: 'document', state: 'live', release, changedAfterRelease: false,
        environments: [{ environmentId: 'studio-instance', name: 'Production', kind: 'production', state: 'live',
          release, sinceUtc: '2026-12-07T14:02:00Z', planned: false, liveCount: 2, total: 2 }],
        plannedNotDeployed: [],
        counts: { planned: 0, onDevelop: 0, released: 0, live: 2, noDelivery: 0, unknown: 0 },
      },
      {
        subject: 'tracking', kind: 'document', state: 'on-develop', release: null, changedAfterRelease: false,
        environments: [], plannedNotDeployed: ['Production'],
        counts: { planned: 1, onDevelop: 1, released: 0, live: 0, noDelivery: 0, unknown: 0 },
      },
      { subject: 'active', kind: 'document', state: 'unknown', release: null, changedAfterRelease: false,
        environments: [], plannedNotDeployed: [] },
    ]));
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-overview-product-state-Demo-documented"]')
      ?.textContent?.trim()).toBe('Live on Production · 0.9.5');
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-overview-product-state-Demo-tracking"]')
      ?.textContent?.trim()).toBe('On develop');
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-overview-product-state-Demo-active"]')).toBeNull();

    const referenceRequest = http.expectOne('/api/tasks/reference-status');
    expect(referenceRequest.request.body).toEqual({ keys: ['AGT-2', 'AGT-1', 'AGT-404', 'DEMO-17', 'AGT-3'] });
    expect(fixture.nativeElement.querySelector(
      '[data-testid="workbench-overview-task-Demo-pending-AGT-1"] a',
    )).toBeNull();
    referenceRequest.flush({ items: [
      taskStatus('AGT-1', '3-progress', 'Demo::active-card'),
      taskStatus('AGT-2', '2-ready', 'Demo::ready-card'),
      taskStatus('AGT-3', '4-auto-review', 'Demo::review-card'),
      taskStatus('DEMO-17', '5-human-review', 'Demo::concept-card'),
    ] });
    fixture.detectChanges();

    expect(fixture.nativeElement.querySelector('h1')).toBeNull();
    const toolbar = fixture.nativeElement.querySelector('[data-testid="workbench-overview-controls"]') as HTMLElement;
    expect(toolbar.querySelector('[data-testid="workbench-overview-created-filter"]')).not.toBeNull();
    expect(toolbar.querySelector('[data-testid="shared-area-filter"]')).not.toBeNull();
    expect(toolbar.querySelector('[data-testid="shared-facet-filter"]')).not.toBeNull();
    expect(toolbar.querySelector('[data-testid="workbench-overview-sort-select"]')).not.toBeNull();
    expect(toolbar.querySelector('[data-testid="workbench-overview-sort-direction"]')).not.toBeNull();
    expect(toolbar.querySelectorAll('.overview-controls__segments').length).toBe(0);
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-overview-current-count"]')?.textContent)
      .toContain('3 in work');
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-overview-history-count"]')?.textContent)
      .toContain('2 current or archived');
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-overview-active-count"]')?.textContent)
      .toContain('2');
    expect([...fixture.nativeElement.querySelectorAll(
      '[data-testid="workbench-overview-active-list"] > [role="article"]',
    )]
      .map((row: Element) => row.getAttribute('data-testid')))
      .toEqual(['workbench-overview-item-Demo-active', 'workbench-overview-item-Demo-tracking']);
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-overview-history-section-count"]')?.textContent)
      .toContain('2');
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-overview-decision-pending"]')?.textContent)
      .toContain('3 open');
    expect(fixture.nativeElement.querySelector(
      '[data-testid="workbench-overview-pattern-Demo-pending"]')?.getAttribute('data-pattern'))
      .toBe('ui');
    expect(fixture.nativeElement.querySelector(
      '[data-testid="workbench-overview-pattern-Demo-active"]')?.getAttribute('data-pattern'))
      .toBe('concept');
    const decidedRow = fixture.nativeElement.querySelector('[data-testid="workbench-overview-item-Demo-tracking"]');
    expect(decidedRow?.textContent).toContain('In delivery');
    expect(decidedRow?.textContent).not.toContain('Proposed');
    expect(decidedRow?.textContent).not.toContain('Tracking');

    const pendingCards = fixture.nativeElement.querySelectorAll(
      '[data-testid="workbench-overview-item-Demo-pending"] app-task-reference-microcard',
    );
    expect([...pendingCards].map((card: Element) => card.querySelector('[data-testid]')?.getAttribute('data-testid')))
      .toEqual([
        'workbench-overview-task-Demo-pending-AGT-2',
        'workbench-overview-task-Demo-pending-AGT-1',
        'workbench-overview-task-Demo-pending-AGT-404',
        'workbench-overview-task-Demo-pending-DEMO-17',
      ]);
    const activeCard = fixture.nativeElement.querySelector(
      '[data-testid="workbench-overview-task-Demo-pending-AGT-1"]',
    );
    const activeCardLink = activeCard.querySelector('a') as HTMLAnchorElement;
    expect(activeCardLink.getAttribute('data-lane-tone')).toBe('progress');
    expect(activeCardLink.getAttribute('href')).toBe('#task:AGT-1');
    activeCardLink.dispatchEvent(new FocusEvent('focusin', { bubbles: true }));
    expect(document.querySelector(
      '[data-testid="workbench-overview-task-Demo-pending-AGT-1-tooltip"]',
    )?.textContent).toContain('Lane: In Progress');
    activeCardLink.click();
    expect(openTaskKey).toHaveBeenCalledWith('Demo::active-card');
    expect(fixture.nativeElement.querySelector(
      '[data-testid="workbench-overview-task-Demo-pending-AGT-404"] a',
    )).toBeNull();
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-overview-discarded-list"]')).not.toBeNull();
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-overview-completed-list"]')).not.toBeNull();

    (fixture.nativeElement.querySelector('[data-testid="workbench-overview-discarded-toggle"]') as HTMLButtonElement).click();
    (fixture.nativeElement.querySelector('[data-testid="workbench-overview-completed-toggle"]') as HTMLButtonElement).click();
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-overview-discarded-list"]')).toBeNull();
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-overview-completed-list"]')).toBeNull();
    (fixture.nativeElement.querySelector('[data-testid="workbench-overview-discarded-toggle"]') as HTMLButtonElement).click();
    (fixture.nativeElement.querySelector('[data-testid="workbench-overview-completed-toggle"]') as HTMLButtonElement).click();
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-overview-discarded-list"]')?.textContent)
      .toContain('discarded');
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-overview-completed-list"]')?.textContent)
      .toContain('documented');
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-overview-completed-list"]')?.textContent)
      .toContain('Current');

    let opened: WorkbenchOverviewItem | null = null;
    fixture.componentInstance.openWorkbench.subscribe(value => opened = value);
    (fixture.nativeElement.querySelector('[data-testid="workbench-overview-full-Demo-pending"]') as HTMLButtonElement).click();
    expect(opened).toEqual(pending);

    (fixture.nativeElement.querySelector('[data-testid="workbench-overview-open-Demo-pending"]') as HTMLButtonElement).click();
    fixture.detectChanges();
    expect(opened).toEqual(pending);
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-viewer"]')).toBeNull();
    http.verify();
  });

  it('toggles, persists, restores focus, and reopens a section when items newly appear', async () => {
    vi.useFakeTimers();
    await TestBed.configureTestingModule({
      imports: [WorkbenchOverviewComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), SILENT_PRODUCT_STATE],
    }).compileComponents();
    const http = TestBed.inject(HttpTestingController);
    const mount = () => {
      const fixture = TestBed.createComponent(WorkbenchOverviewComponent);
      fixture.componentRef.setInput('projectName', 'Demo');
      fixture.componentRef.setInput('projectId', 'PROJ-001');
      fixture.detectChanges();
      return fixture;
    };

    const fixture = mount();
    http.expectOne(request => request.url === '/api/workbenches' && request.params.get('project') === 'Demo')
      .flush(overview([item('pending', 'decision-pending', 1), item('active', 'active')], 'Demo'));
    fixture.detectChanges();

    const header = fixture.nativeElement.querySelector(
      '[data-testid="workbench-overview-decision-toggle"]',
    ) as HTMLButtonElement;
    expect(header.getAttribute('aria-expanded')).toBe('true');
    expect(header.getAttribute('aria-controls')).toBe('workbench-overview-decision-list');
    const rowAction = fixture.nativeElement.querySelector(
      '[data-testid="workbench-overview-full-Demo-pending"]',
    ) as HTMLButtonElement;
    rowAction.focus();
    header.click();
    fixture.detectChanges();

    expect(document.activeElement).toBe(header);
    expect(header.getAttribute('aria-expanded')).toBe('false');
    expect(fixture.nativeElement.querySelector('#workbench-overview-decision-list')).toBeNull();
    expect(JSON.parse(localStorage.getItem('dossier-overview:PROJ-001:needs-decision') ?? '{}'))
      .toEqual({ collapsed: true, hadItems: true });

    fixture.destroy();
    const reloaded = mount();
    http.expectOne(request => request.url === '/api/workbenches' && request.params.get('project') === 'Demo')
      .flush(overview([item('pending', 'decision-pending', 1), item('active', 'active')], 'Demo'));
    reloaded.detectChanges();
    expect(reloaded.nativeElement.querySelector(
      '[data-testid="workbench-overview-decision-toggle"]')?.getAttribute('aria-expanded')).toBe('false');

    const hub = TestBed.inject(JobsHubClient);
    hub.workbenchEvent.set({
      type: 'statusChanged', projectName: 'Demo', workbenchId: 'pending', workbench: null,
      previousStatus: 'decision-pending', occurredAtUtc: '2026-09-06T10:00:00Z',
    });
    reloaded.detectChanges();
    await vi.advanceTimersByTimeAsync(80);
    http.expectOne(request => request.url === '/api/workbenches' && request.params.get('project') === 'Demo')
      .flush(overview([item('active', 'active')], 'Demo'));
    reloaded.detectChanges();

    hub.workbenchEvent.set({
      type: 'created', projectName: 'Demo', workbenchId: 'fresh', workbench: null,
      previousStatus: null, occurredAtUtc: '2026-09-06T10:01:00Z',
    });
    reloaded.detectChanges();
    await vi.advanceTimersByTimeAsync(80);
    http.expectOne(request => request.url === '/api/workbenches' && request.params.get('project') === 'Demo')
      .flush(overview([item('fresh', 'decision-pending', 1), item('active', 'active')], 'Demo'));
    reloaded.detectChanges();

    expect(reloaded.nativeElement.querySelector(
      '[data-testid="workbench-overview-decision-toggle"]')?.getAttribute('aria-expanded')).toBe('true');
    expect(reloaded.nativeElement.querySelector('#workbench-overview-decision-list')?.textContent)
      .toContain('fresh');
    http.expectOne('/api/projects/Demo/tags').flush({ items: [] });
    http.verify();
  });

  it('clamps long excerpts per item and keeps every card action row below its summary', async () => {
    await TestBed.configureTestingModule({
      imports: [WorkbenchOverviewComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), SILENT_PRODUCT_STATE],
    }).compileComponents();
    const fixture = TestBed.createComponent(WorkbenchOverviewComponent);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    const long = item('long', 'decision-pending', 2);
    long.workbench.key = 'AGT-W51';
    long.workbench.summary = 'Long Dossier summary '.repeat(80);
    const short = item('short', 'active');
    short.workbench.key = 'AGT-W48';
    const invalid = item('invalid', 'invalid');
    invalid.workbench.valid = false;
    invalid.workbench.error = 'Descriptor error';
    const documented = item('documented', 'documented');
    const archived = item('archived', 'archived');
    http.expectOne('/api/workbenches').flush(overview([long, short, invalid, documented, archived]));
    fixture.detectChanges();

    const longRow = fixture.nativeElement.querySelector(
      '[data-testid="workbench-overview-item-Demo-long"]',
    ) as HTMLElement;
    const meta = longRow.querySelector('.workbench-overview__meta') as HTMLElement;
    expect(meta.firstElementChild?.tagName).toBe('APP-COPYABLE-TASK-KEY');
    expect(meta.firstElementChild?.textContent).toContain('AGT-W51');
    expect(longRow.children.item(0)?.classList.contains('workbench-overview__row-main')).toBe(true);
    expect(longRow.children.item(1)?.classList.contains('workbench-overview__footer')).toBe(true);

    const excerpt = longRow.querySelector('.workbench-overview__excerpt') as HTMLElement;
    const toggle = fixture.nativeElement.querySelector(
      '[data-testid="workbench-overview-excerpt-toggle-Demo-long"]',
    ) as HTMLButtonElement;
    expect(toggle.textContent).toContain('Show more');
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
    expect(excerpt.classList.contains('workbench-overview__excerpt--expanded')).toBe(false);
    toggle.click();
    fixture.detectChanges();
    expect(toggle.textContent).toContain('Show less');
    expect(toggle.getAttribute('aria-expanded')).toBe('true');
    expect(excerpt.classList.contains('workbench-overview__excerpt--expanded')).toBe(true);
    expect(fixture.nativeElement.querySelector(
      '[data-testid="workbench-overview-excerpt-toggle-Demo-short"]',
    )).toBeNull();

    for (const id of ['long', 'short', 'invalid', 'documented', 'archived']) {
      expect(fixture.nativeElement.querySelector(
        `[data-testid="workbench-overview-actions-Demo-${id}"]`,
      )).not.toBeNull();
    }
    expect((fixture.nativeElement.querySelector(
      '[data-testid="workbench-overview-actions-Demo-invalid"] button',
    ) as HTMLButtonElement).disabled).toBe(true);
    http.verify();
  });

  it('refreshes a project-scoped queue after a matching live event', async () => {
    vi.useFakeTimers();
    try {
      await TestBed.configureTestingModule({
        imports: [WorkbenchOverviewComponent],
        providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), SILENT_PRODUCT_STATE],
      }).compileComponents();
      const fixture = TestBed.createComponent(WorkbenchOverviewComponent);
      fixture.componentRef.setInput('projectName', 'Demo');
      fixture.detectChanges();
      const http = TestBed.inject(HttpTestingController);
      http.expectOne(request => request.url === '/api/workbenches' && request.params.get('project') === 'Demo')
        .flush(overview([item('active', 'active')], 'Demo'));

      TestBed.inject(JobsHubClient).workbenchEvent.set({
        type: 'created',
        projectName: 'Demo',
        workbenchId: 'new-item',
        workbench: null,
        previousStatus: null,
        occurredAtUtc: new Date().toISOString(),
      });
      fixture.detectChanges();
      await vi.advanceTimersByTimeAsync(80);
      http.expectOne(request => request.url === '/api/workbenches' && request.params.get('project') === 'Demo')
        .flush(overview([item('new-item', 'active'), item('active', 'active')], 'Demo'));
      fixture.detectChanges();

      expect(fixture.nativeElement.textContent).toContain('new-item');
      http.expectOne('/api/projects/Demo/tags').flush({ items: [] });
      http.verify();
    } finally {
      vi.useRealTimers();
    }
  });

  it('shows the kind, the owner and check exactly where stored and derived state differ, and filters by kind', async () => {
    await TestBed.configureTestingModule({
      imports: [WorkbenchOverviewComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), SILENT_PRODUCT_STATE],
    }).compileComponents();
    const fixture = TestBed.createComponent(WorkbenchOverviewComponent);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    const plan = item('plan', 'decided');
    Object.assign(plan.workbench, {
      kind: 'plan', kindLabel: 'Plan', derivedState: 'current', derivedStateLabel: 'Current',
      derivedReason: 'Cards: 17 of 17 done', stateCheck: true,
      owner: 'product-manager', ownerTitle: 'Product manager',
    });
    const guide = item('guide', 'documented');
    Object.assign(guide.workbench, {
      kind: 'guide', kindLabel: 'Guide', derivedState: 'current', derivedStateLabel: 'Current',
      derivedReason: 'Cards: 4 of 4 done', stateCheck: false,
    });
    const draft = item('draft', 'draft');
    Object.assign(draft.workbench, { kind: 'research', kindLabel: 'Research', stateCheck: false });
    const unset = item('unset', 'active');
    http.expectOne('/api/workbenches').flush(overview([plan, guide, draft, unset]));
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;

    expect(root.querySelector('[data-testid="workbench-overview-kind-Demo-plan"]')?.textContent?.trim()).toBe('Plan');
    expect(root.querySelector('[data-testid="workbench-overview-kind-Demo-unset"]')).toBeNull();
    expect(root.querySelector('[data-testid="workbench-overview-owner-Demo-plan"]')?.textContent?.trim())
      .toBe('Owner: Product manager');
    const check = root.querySelector('[data-testid="workbench-overview-check-Demo-plan"]');
    expect(check?.textContent).toContain('check');
    expect(root.querySelectorAll('[data-testid^="workbench-overview-check-"]')).toHaveLength(1);
    expect(root.querySelector('[data-testid="workbench-overview-draft-list"]')?.textContent).toContain('draft');
    expect(root.querySelector('[data-testid="workbench-overview-status-Demo-draft"]')?.textContent).toContain('Draft');

    const kindFilter = root.querySelector('[data-testid="workbench-overview-kind-filter"]') as HTMLSelectElement;
    expect([...kindFilter.options].map(option => option.textContent?.trim()))
      .toEqual(['Kind: all', 'Guide', 'Plan', 'Research', 'No kind']);
    kindFilter.value = 'plan';
    kindFilter.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    expect(root.querySelector('[data-testid="workbench-overview-item-Demo-plan"]')).not.toBeNull();
    expect(root.querySelector('[data-testid="workbench-overview-item-Demo-unset"]')).toBeNull();
    expect(root.querySelector('[data-testid="workbench-overview-draft"]')).toBeNull();
    kindFilter.value = 'none';
    kindFilter.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    expect(root.querySelector('[data-testid="workbench-overview-item-Demo-unset"]')).not.toBeNull();
    expect(root.querySelector('[data-testid="workbench-overview-item-Demo-plan"]')).toBeNull();
    http.verify();
  });

  it('lists a draft in the Draft column, marked as a draft, and labels the kind only where set (AGT-4761)', async () => {
    await TestBed.configureTestingModule({
      imports: [WorkbenchOverviewComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), SILENT_PRODUCT_STATE],
    }).compileComponents();
    const fixture = TestBed.createComponent(WorkbenchOverviewComponent);
    fixture.componentRef.setInput('projectName', 'Demo');
    fixture.detectChanges();
    // No kindLabel: a payload from an older server still labels the kind id.
    const draft = item('retry-budget', 'draft');
    draft.workbench.kind = 'decision';
    const http = TestBed.inject(HttpTestingController);
    http.expectOne(request => request.url === '/api/workbenches' && request.params.get('project') === 'Demo')
      .flush(overview([draft, item('plain', 'active')], 'Demo'));
    fixture.detectChanges();
    await fixture.whenStable();

    const host = fixture.nativeElement as HTMLElement;
    const list = host.querySelector('[data-testid="workbench-overview-draft-list"]') as HTMLElement;
    expect(list.querySelector('[data-testid="workbench-overview-item-Demo-retry-budget"]')).not.toBeNull();
    expect(host.querySelector('[data-testid="workbench-overview-status-Demo-retry-budget"]')?.textContent).toContain('Draft');
    expect(host.querySelector('[data-testid="workbench-overview-kind-Demo-retry-budget"]')?.textContent?.trim()).toBe('Decision');
    expect(host.querySelector('[data-testid="workbench-overview-kind-Demo-plain"]')).toBeNull();
    expect(host.querySelector('[data-testid="workbench-overview-current-count"]')?.textContent).toContain('2 in work');
    http.expectOne('/api/projects/Demo/tags').flush({ items: [] });
    http.verify();
  });
});
