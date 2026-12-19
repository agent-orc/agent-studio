import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, vi } from 'vitest';
import type { WorkbenchCatalogue, WorkbenchListItem } from '../../../../models/project-docs.model';
import { DossierSectionStateService } from '../../../../services/dossier-section-state.service';
import { ExplorerWorkbenchStateService } from '../../services/explorer-workbench-state.service';
import { ExplorerWorkbenchListComponent } from './explorer-workbench-list.component';
import { ServerCheckoutStore } from '../../../server-checkout';
import { urlProject } from '../../../server-checkout/testing/server-checkout.fixtures';
import type { RegistryProjectSummary } from '../../../../models/task.model';
import { serverDocumentState } from '../../../../models/testing/document-lifecycle.fixtures';

const checkoutProject = signal<RegistryProjectSummary | null>(null);

const STORAGE_KEY = 'atp.studio.explorer.workbenches.state.v2';

function item(
  id: string,
  status: WorkbenchListItem['status'],
  overrides: Partial<WorkbenchListItem> = {},
): WorkbenchListItem {
  return {
    id,
    key: `DEM-${id.toUpperCase()}`,
    title: id,
    summary: `${id} summary`,
    status,
    phase: 'testing',
    updatedAtUtc: '2026-07-12T10:00:00Z',
    entryPath: `docs/operations/${id}/index.html`,
    valid: true,
    error: null,
    sourceTaskKeys: [],
    relatedTaskKeys: [],
    pattern: 'concept',
    ...serverDocumentState(status),
    ...overrides,
  };
}

function catalogue(items: WorkbenchListItem[]): WorkbenchCatalogue {
  return { projectName: 'Demo', includesHistory: true, count: items.length, items };
}

async function mount(activeWorkbenchId: string | null = null) {
  await TestBed.configureTestingModule({
    imports: [ExplorerWorkbenchListComponent],
    providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
      { provide: ServerCheckoutStore, useValue: { projectFor: () => checkoutProject(), statusFor: () => null } }],
  }).compileComponents();
  const fixture = TestBed.createComponent(ExplorerWorkbenchListComponent);
  fixture.componentRef.setInput('projectName', 'Demo');
  fixture.componentRef.setInput('projectId', 'project-demo');
  fixture.componentRef.setInput('activeWorkbenchId', activeWorkbenchId);
  fixture.detectChanges();
  return {
    fixture,
    component: fixture.componentInstance,
    http: TestBed.inject(HttpTestingController),
    state: TestBed.inject(ExplorerWorkbenchStateService),
    sections: TestBed.inject(DossierSectionStateService),
  };
}

describe('ExplorerWorkbenchListComponent', () => {
  const scrollIntoView = vi.fn();
  let originalScrollIntoView: PropertyDescriptor | undefined;

  beforeEach(() => {
    checkoutProject.set(null);
    sessionStorage.removeItem(STORAGE_KEY);
    for (const key of Object.keys(localStorage)) {
      if (key.startsWith('dossier-overview:')) localStorage.removeItem(key);
    }
    scrollIntoView.mockClear();
    originalScrollIntoView = Object.getOwnPropertyDescriptor(HTMLElement.prototype, 'scrollIntoView');
    Object.defineProperty(HTMLElement.prototype, 'scrollIntoView', {
      configurable: true,
      writable: true,
      value: scrollIntoView,
    });
  });

  afterEach(() => {
    if (originalScrollIntoView === undefined) {
      delete (HTMLElement.prototype as Partial<HTMLElement>).scrollIntoView;
    } else {
      Object.defineProperty(HTMLElement.prototype, 'scrollIntoView', originalScrollIntoView);
    }
  });

  it('does not refresh workbenches for a URL project until its server checkout exists', async () => {
    checkoutProject.set(urlProject({ id: 'PROJ-2', displayName: 'Demo' }));
    const { fixture, component, http } = await mount();
    http.expectNone('/api/projects/Demo/workbenches');
    component.toggle();
    http.expectNone('/api/projects/Demo/workbenches');
    checkoutProject.set(urlProject({ id: 'PROJ-2', displayName: 'Demo', repositoryPath: '/srv/demo' }));
    fixture.detectChanges();
    http.expectOne(request => request.url === '/api/projects/Demo/workbenches').flush(catalogue([]));
  });

  it('groups the full catalogue into one-line tree rows with quiet trailing status', async () => {
    const { fixture, component, http } = await mount();
    component.toggle();
    http.expectOne(request => request.url === '/api/projects/Demo/workbenches'
      && request.params.get('history') === 'true')
      .flush(catalogue([
        item('pending', 'decision-pending', { openDecisionCount: 3 }),
        item('active', 'active', { pattern: 'ui' }),
        item('tracking', 'decided'),
        item('documented', 'documented'),
        item('discarded', 'archived'),
      ]));
    fixture.detectChanges();

    const root = fixture.nativeElement as HTMLElement;
    expect(root.querySelector('[data-testid="studio-explorer-project-workbenches-Demo"]')?.textContent)
      .toContain('5');
    expect(root.querySelector('[data-testid="studio-explorer-workbench-group-Demo-needs-decision"]')?.textContent)
      .toContain('Needs a decision');
    expect(root.querySelector('[data-testid="studio-explorer-workbench-group-Demo-in-implementation"]')?.textContent)
      .toContain('Draft and in delivery');
    expect(root.querySelector('[data-testid="studio-explorer-workbench-Demo-pending"]')).not.toBeNull();
    expect(root.querySelector('[data-testid="studio-explorer-workbench-Demo-active"]')).not.toBeNull();
    const pending = root.querySelector<HTMLElement>('[data-testid="studio-explorer-workbench-Demo-pending"]');
    expect(pending?.classList.contains('tree-row')).toBe(true);
    expect(pending?.textContent).toContain('3 open');
    expect(pending?.textContent).not.toContain('DEM-PENDING');
    expect(pending?.querySelector('.studio-workbench-topic__meta')).toBeNull();
    const pendingStatus = root.querySelector(
      '[data-testid="studio-explorer-workbench-status-Demo-pending"]',
    );
    expect(pendingStatus?.getAttribute('data-status')).toBe('decision-pending');
    expect(pendingStatus?.textContent?.trim()).toBe('3 open');
    expect(root.querySelector<HTMLElement>('[data-testid="studio-explorer-workbench-open-Demo-pending"]')?.dataset['tone'])
      .toBe('warning');
    expect(pending?.querySelectorAll('[data-status]')).toHaveLength(1);
    expect(root.querySelector('[data-testid="studio-explorer-workbench-history-Demo"]')
      ?.getAttribute('aria-expanded')).toBe('true');
    expect(root.querySelector('[data-testid="studio-explorer-workbench-history-Demo"]')
      ?.getAttribute('aria-controls')).toBe('studio-explorer-dossier-Demo-history');
    expect(root.querySelector('[data-testid="studio-explorer-workbench-Demo-documented"]')).not.toBeNull();

    component.toggleGroup('history');
    fixture.detectChanges();
    expect(root.querySelector('[data-testid="studio-explorer-workbench-Demo-documented"]')).toBeNull();
    expect(JSON.parse(localStorage.getItem('dossier-overview:project-demo:history') ?? '{}'))
      .toEqual({ collapsed: true, hadItems: true });
    http.verify();
  });

  it('counts an active decision-ready Dossier in the decision group until it is decided', async () => {
    const { fixture, component, http } = await mount();
    component.toggle();
    http.expectOne(request => request.url === '/api/projects/Demo/workbenches'
      && request.params.get('history') === 'true')
      .flush(catalogue([
        item('ready', 'active', { phase: 'decision-ready', openDecisionCount: 2 }),
        item('decided', 'decided', { phase: 'decision-ready', openDecisionCount: 0 }),
      ]));
    fixture.detectChanges();

    expect(component.pendingDecisionCount()).toBe(2);
    expect(component.currentGroups()[0].items.map(entry => entry.id)).toEqual(['ready']);
    expect(component.currentGroups()[1].items.map(entry => entry.id)).toEqual(['decided']);
    const root = fixture.nativeElement as HTMLElement;
    expect(root.querySelector('[data-testid="studio-explorer-project-workbenches-Demo"]')?.textContent)
      .toContain('2');
    http.verify();
  });

  it('keeps an invalid descriptor non-openable and shows its repair reason', async () => {
    const { fixture, component, http } = await mount();
    const broken = item('broken', 'invalid', {
      valid: false,
      error: 'entrypoint is missing or escapes its Dossier folder.',
    });

    component.toggle();
    http.expectOne(request => request.url === '/api/projects/Demo/workbenches'
      && request.params.get('history') === 'true')
      .flush(catalogue([broken]));
    fixture.detectChanges();

    const row = fixture.nativeElement.querySelector(
      '[data-testid="studio-explorer-workbench-Demo-broken"]') as HTMLButtonElement;
    expect(row.disabled).toBe(true);
    expect(row.getAttribute('aria-label')).toContain('entrypoint is missing or escapes its Dossier folder.');
    http.verify();
  });

  it('reveals only the active Dossier path and leaves foreign status groups untouched', async () => {
    const { fixture, component, http, sections } = await mount('active');
    sections.observeItems('project-demo', 'needs-decision', 1);
    sections.observeItems('project-demo', 'current', 1);
    sections.setExpanded('project-demo', 'needs-decision', false);
    sections.setExpanded('project-demo', 'current', false);
    sections.setExpanded('project-demo', 'history', true);

    http.expectOne(request => request.url === '/api/projects/Demo/workbenches'
      && request.params.get('history') === 'true')
      .flush(catalogue([item('pending', 'decision-pending'), item('active', 'active')]));
    await fixture.whenStable();
    fixture.detectChanges();

    expect(component.expanded()).toBe(true);
    expect(component.groupExpanded('in-implementation')).toBe(true);
    expect(component.groupExpanded('needs-decision')).toBe(false);
    expect(component.groupExpanded('history')).toBe(true);
    const active = fixture.nativeElement.querySelector(
      '[data-testid="studio-explorer-workbench-Demo-active"]') as HTMLButtonElement;
    expect(active.getAttribute('aria-current')).toBe('page');
    expect(scrollIntoView).toHaveBeenCalledWith({ block: 'nearest', inline: 'nearest' });
    http.verify();
  });

  it('promotes the catalogue-owned living standard without opening the Dossiers branch', async () => {
    const guide = item('admin-design-guideline', 'decision-pending', {
      key: 'AGT-W20',
      title: 'Admin Surface Design Guideline',
      entryPath: 'docs/operations/admin-design-guideline/index.html',
    });
    const { fixture, component, http } = await mount(guide.id);
    http.expectOne(request => request.url === '/api/projects/Demo/workbenches'
      && request.params.get('history') === 'true')
      .flush(catalogue([guide, item('active', 'active')]));
    await fixture.whenStable();
    fixture.detectChanges();

    const root = fixture.nativeElement as HTMLElement;
    const styleGuide = root.querySelector(
      '[data-testid="studio-explorer-project-style-guide-Demo"]') as HTMLButtonElement;
    expect(component.expanded()).toBe(false);
    expect(styleGuide.textContent).toContain('Style Guide');
    expect(styleGuide.textContent).not.toContain('AGT-W20');
    expect(component.navTooltip(guide)).toContain(
      'Admin Surface Design Guideline\nAGT-W20\nconcept pattern, Proposed, updated',
    );
    expect(styleGuide.getAttribute('aria-current')).toBe('page');
    expect(root.querySelector('[data-testid="studio-explorer-workbench-Demo-admin-design-guideline"]'))
      .toBeNull();

    let opened: WorkbenchListItem | null = null;
    component.openWorkbench.subscribe(value => opened = value);
    styleGuide.click();
    expect(opened).toEqual(guide);
    http.verify();
  });

  it('opens the collapsed History path for a deep-linked documented Dossier', async () => {
    const { fixture, component, http, sections } = await mount('documented');
    sections.observeItems('project-demo', 'needs-decision', 1);
    sections.observeItems('project-demo', 'current', 1);
    sections.observeItems('project-demo', 'history', 1);
    sections.setExpanded('project-demo', 'needs-decision', false);
    sections.setExpanded('project-demo', 'current', false);
    sections.setExpanded('project-demo', 'history', false);
    http.expectOne(request => request.url === '/api/projects/Demo/workbenches'
      && request.params.get('history') === 'true')
      .flush(catalogue([item('documented', 'documented'), item('active', 'active')]));
    await fixture.whenStable();
    fixture.detectChanges();

    expect(component.expanded()).toBe(true);
    expect(component.groupExpanded('history')).toBe(true);
    expect(component.groupExpanded('needs-decision')).toBe(false);
    expect(component.groupExpanded('in-implementation')).toBe(false);
    const documented = fixture.nativeElement.querySelector(
      '[data-testid="studio-explorer-workbench-Demo-documented"]') as HTMLButtonElement;
    expect(documented.getAttribute('aria-current')).toBe('page');
    http.verify();
  });
});
