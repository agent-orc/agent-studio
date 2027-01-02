import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { Subject, of } from 'rxjs';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { StudioShellComponent } from './studio-shell.component';
import { studioRouteForTab } from '../../core/navigation/studio-route';
import type { RegistryProjectSummary, RegistryWorkspaceListItem, TaskInfo } from '../../models/task.model';
import { TaskService } from '../../services/task.service';
import { StudioTabStateService } from '../../core/navigation/studio-tab-state.service';
import { WORKSPACE_DIRECTORY_PROVIDER } from '../../services/workspace-directory.provider';

beforeEach(async () => {
  // Individual specs must not depend on the smoke test running first to
  // resolve the component's external template and styles.
  await TestBed.configureTestingModule({ imports: [StudioShellComponent], providers: [WORKSPACE_DIRECTORY_PROVIDER] }).compileComponents();
}, 90_000);

// When the shell moves focus to one of its buttons, the Coding Agent Chat tooltip
// opens. It only hides on destroy, so its element would stay on the shared page.
afterEach(() => {
  document.querySelector('body > .cac-tooltip')?.remove();
});

// AGT-2035: the workspace-delete gating helpers (`canDeleteWorkspace` /
// `workspaceDeleteTooltip`) moved to WorkspaceManagementComponent; their unit
// coverage moved with them to workspace-management.component.spec.ts.

/**
 * Generated start test: creates the component and renders it once. A failed
 * creation or a failed first render fails the test. Stub missing providers and
 * seed required inputs in this file.
 */
describe('StudioShellComponent (smoke)', () => {
  it('compiles + instantiates without throwing', async () => {
    await TestBed.configureTestingModule({
      imports: [StudioShellComponent],
      providers: [
        WORKSPACE_DIRECTORY_PROVIDER,
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(StudioShellComponent);
    fixture.detectChanges();
    expect(fixture.componentInstance).toBeTruthy();
  });
});

describe('StudioShellComponent titlebar breadcrumb', () => {
  it('keeps the current project section when the picker changes project', () => {
    TestBed.configureTestingModule({
      imports: [StudioShellComponent],
      providers: [WORKSPACE_DIRECTORY_PROVIDER, provideZonelessChangeDetection(), provideHttpClient(),
        provideHttpClientTesting(), provideRouter([])],
    });
    const fixture = TestBed.createComponent(StudioShellComponent);
    const tabs = TestBed.inject(StudioTabStateService);
    tabs.open({ kind: 'hub', projectName: 'Alpha', section: 'settings' });
    fixture.componentInstance.pickProject('Beta');
    expect(tabs.activeTab()).toEqual({ kind: 'hub', projectName: 'Beta', section: 'settings' });
  });

  it('shows the settings topics as tabs and opens the chosen one for the same project', () => {
    TestBed.configureTestingModule({
      imports: [StudioShellComponent],
      providers: [WORKSPACE_DIRECTORY_PROVIDER, provideZonelessChangeDetection(), provideHttpClient(),
        provideHttpClientTesting(), provideRouter([])],
    });
    const shell = TestBed.createComponent(StudioShellComponent).componentInstance;
    const tabs = TestBed.inject(StudioTabStateService);
    tabs.open({ kind: 'hub', projectName: 'Alpha', section: 'settings' });
    expect(shell.settingsTopic()).toBe('settings');
    expect(shell.areaViews().map(view => view.label)).toEqual(['Overview', 'General', 'Repository',
      'Agents and models', 'Execution and quota', 'Review and integration', 'Deploy and notifications']);
    shell.onAreaView('settings/review');
    expect(tabs.activeTab()).toEqual({ kind: 'hub', projectName: 'Alpha', section: 'settings/review' });
    expect(shell.settingsTopic()).toBe('settings/review');
    tabs.open({ kind: 'hub', projectName: 'Alpha', section: 'operations' });
    expect(shell.settingsTopic()).toBeNull();
    expect(shell.areaViews().map(view => view.label)).not.toContain('Repository');
  });

  function project(id: string): RegistryProjectSummary {
    return {
      id,
      displayName: id,
      shortCode: id,
      workspaceId: 'ws-1',
      color: null,
      cliDefault: null,
      modelDefault: null,
      sortOrder: 0,
      storageLocation: `C:/proj/${id}`,
      repositoryPath: null,
      rootPath: null,
      repositoryUrl: null,
      sourceType: 'local-folder',
      urls: [],
      archived: false,
      createdAt: '2026-01-01T00:00:00Z',
    };
  }

  function workspace(over: Partial<RegistryWorkspaceListItem>): RegistryWorkspaceListItem {
    return {
      id: 'ws-1',
      displayName: 'Workspace One',
      sortOrder: 0,
      isDefault: false,
      color: null,
      createdAt: '2026-01-01T00:00:00Z',
      projects: [],
      ...over,
    };
  }

  it('keeps the refreshed project list when a read from before the project switch finishes last', () => {
    TestBed.configureTestingModule({
      providers: [WORKSPACE_DIRECTORY_PROVIDER, provideZonelessChangeDetection(), provideHttpClient(),
        provideHttpClientTesting(), provideRouter([])],
    });
    const fixture = TestBed.createComponent(StudioShellComponent);
    const shell = fixture.componentInstance;
    const tasks = TestBed.inject(TaskService);
    const earlier = new Subject<RegistryProjectSummary[]>();
    const alpha = project('Alpha');
    const beta = project('Beta');
    vi.spyOn(tasks, 'getRegistryWorkspaces')
      .mockReturnValueOnce(of([workspace({ projects: [alpha] })]))
      .mockReturnValue(of([workspace({ projects: [beta] })]));
    vi.spyOn(tasks, 'getRegistryProjects').mockReturnValueOnce(earlier).mockReturnValue(of([beta]));

    shell.reloadRegistryWorkspaces();
    shell.pickProject('Beta');
    shell.reloadRegistryWorkspaces();
    expect(shell.registryProjects()).toEqual([beta]);
    earlier.next([alpha]);
    earlier.complete();
    expect(shell.registryProjects()).toEqual([beta]);
    expect(shell.registryWorkspaces()[0].projects).toEqual([beta]);
  });

  it('hides archived registry projects from the picker and Explorer rows', () => {
    TestBed.configureTestingModule({
      imports: [StudioShellComponent],
      providers: [WORKSPACE_DIRECTORY_PROVIDER, provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    });
    const fixture = TestBed.createComponent(StudioShellComponent);
    const component = fixture.componentInstance;
    fixture.componentRef.setInput('knownProjectNames', ['Archived Library', 'Current Project']);
    component.archivedRegistryProjects.set([{ ...project('PROJ-OLD'), displayName: 'Archived Library', archived: true }]);
    component.registryProjects.set([{ ...project('PROJ-NEW'), displayName: 'Current Project' }]);

    expect(component.projectRows().map(row => row.name)).toEqual(['Current Project']);
    expect(component.projectPickerItems().some(item => item.kind === 'row' && item.id === 'Archived Library')).toBe(false);
  });

  it('shows an archived notice when an open Human Review task belongs to an archived project', () => {
    TestBed.configureTestingModule({
      imports: [StudioShellComponent],
      providers: [WORKSPACE_DIRECTORY_PROVIDER, provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    });
    const fixture = TestBed.createComponent(StudioShellComponent);
    const component = fixture.componentInstance;
    component.archivedRegistryProjects.set([{ ...project('PROJ-OLD'), displayName: 'Archived Library', archived: true }]);
    fixture.componentRef.setInput('openTaskProjectName', 'Archived Library');
    TestBed.inject(StudioTabStateService).open({ kind: 'task', taskKey: 'store::TLY-1',
      scope: { kind: 'project', projectName: 'Archived Library' } });
    fixture.detectChanges();

    expect((fixture.nativeElement as HTMLElement).querySelector('[data-testid="studio-archived-project-notice"]')?.textContent)
      .toContain('Archived Library is archived');
    expect((fixture.nativeElement as HTMLElement).querySelector('[data-testid="studio-project-picker-trigger"]')?.textContent)
      .toContain('Archived');

    fixture.componentRef.setInput('openTaskProjectName', null);
    TestBed.inject(StudioTabStateService).open({ kind: 'task', taskKey: 'PROJ-OLD::TLY-2',
      scope: { kind: 'all-projects' } });
    fixture.detectChanges();
    expect((fixture.nativeElement as HTMLElement).querySelector('[data-testid="studio-archived-project-notice"]')?.textContent)
      .toContain('Archived Library is archived');
  });

  it('gives the view bar to the task header only once the task header shows (AGT-5021)', () => {
    TestBed.configureTestingModule({
      imports: [StudioShellComponent],
      providers: [WORKSPACE_DIRECTORY_PROVIDER, provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    });
    const fixture = TestBed.createComponent(StudioShellComponent);
    const viewbar = () => (fixture.nativeElement as HTMLElement).querySelector('[data-testid="studio-viewbar"]');
    TestBed.inject(StudioTabStateService).open({ kind: 'task', taskKey: 'store::TLY-1',
      scope: { kind: 'project', projectName: 'Current Project' } });
    fixture.detectChanges();
    // Loading, or the task failed to load: the view bar still names the task.
    expect(viewbar()).not.toBeNull();

    fixture.componentRef.setInput('taskHeaderShown', true);
    fixture.detectChanges();
    expect(viewbar()).toBeNull();
  });

  it('resolves the concrete workspace by normalized project storage path', () => {
    TestBed.configureTestingModule({
      imports: [StudioShellComponent],
      providers: [
        WORKSPACE_DIRECTORY_PROVIDER,
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    });
    const fixture = TestBed.createComponent(StudioShellComponent);
    const component = fixture.componentInstance;

    fixture.componentRef.setInput('knownProjectNames', ['Agent Task Processor']);
    fixture.componentRef.setInput('projectWatchPaths', [{
      name: 'Agent Task Processor',
      path: 'C:\\Projects\\Agent-Taskboard\\',
      rootPath: 'C:\\Projects\\Agent-Taskboard\\',
    }]);
    component.registryWorkspaces.set([workspace({
      id: 'ws-product',
      displayName: 'Product Lab',
      projects: [{
        ...project('PROJ-ATP'),
        displayName: 'Renamed Registry Label',
        storageLocation: 'c:/projects/agent-taskboard',
        workspaceId: 'ws-product',
      }],
    })]);

    component.openBoard('Agent Task Processor');

    expect(component.activeWorkspaceName()).toBe('Product Lab');
  });

  it('opens the Workspaces page from the workspace name and from the last menu entry, and the menu from the arrow (AGT-5561)', async () => {
    TestBed.configureTestingModule({
      imports: [StudioShellComponent],
      providers: [WORKSPACE_DIRECTORY_PROVIDER, provideZonelessChangeDetection(), provideHttpClient(),
        provideHttpClientTesting(), provideRouter([])],
    });
    const fixture = TestBed.createComponent(StudioShellComponent);
    const tabs = TestBed.inject(StudioTabStateService);
    fixture.componentInstance.registryWorkspaces.set([workspace({ projects: [project('Alpha')] })]);
    tabs.open({ kind: 'welcome' });
    fixture.detectChanges();
    const root: HTMLElement = fixture.nativeElement;
    const button = (testid: string) => root.querySelector<HTMLButtonElement>(`[data-testid="${testid}"]`)!;
    const rows = () => [...document.querySelectorAll<HTMLElement>('[data-testid^="studio-workspace-picker-item-"]')];
    const name = button('studio-workspace-overview');
    const arrow = button('studio-workspace-picker-trigger');
    expect([name, arrow].map(entry => entry.getAttribute('aria-label'))).toEqual(['All workspaces overview', 'Switch workspace']);

    arrow.click();
    fixture.detectChanges();
    await fixture.whenStable();
    expect(tabs.activeTab()).toEqual({ kind: 'welcome' });
    expect(rows().map(row => row.textContent?.trim())).toEqual(['Workspace One', 'All workspaces', 'Overview of all workspaces']);

    rows().at(-1)!.click();
    fixture.detectChanges();
    expect(tabs.activeTab()).toEqual({ kind: 'welcome', page: 'workspaces' });
    expect(rows()).toHaveLength(0);

    tabs.open({ kind: 'welcome' });
    fixture.detectChanges();
    name.click();
    fixture.detectChanges();
    expect(tabs.activeTab()).toEqual({ kind: 'welcome', page: 'workspaces' });
    expect(studioRouteForTab(tabs.activeTab()!)).toBe('/workspaces');
    expect(rows()).toHaveLength(0);
    expect(button('studio-view-title').textContent?.trim()).toBe('Workspaces');
  });

  it('lists Workspaces in the navigation at 390 px, where the header has no workspace name (AGT-5561)', () => {
    vi.stubGlobal('matchMedia', (query: string) => ({
      matches: 390 < Number(/width < (\d+)px/.exec(query)?.[1] ?? 0), media: query,
      addListener: () => undefined, removeListener: () => undefined,
      addEventListener: () => undefined, removeEventListener: () => undefined,
    }));
    try {
      TestBed.configureTestingModule({
        imports: [StudioShellComponent],
        providers: [WORKSPACE_DIRECTORY_PROVIDER, provideZonelessChangeDetection(), provideHttpClient(),
          provideHttpClientTesting(), provideRouter([])],
      });
      const fixture = TestBed.createComponent(StudioShellComponent);
      fixture.componentInstance.registryWorkspaces.set([workspace({ projects: [project('Alpha')] })]);
      fixture.detectChanges();
      const root: HTMLElement = fixture.nativeElement;
      const find = (testid: string) => root.querySelector<HTMLButtonElement>(`[data-testid="${testid}"]`);
      expect(find('studio-workspace-overview')).toBeNull();

      find('studio-nav-menu')!.click();
      fixture.detectChanges();
      expect(find('studio-nav-backdrop')).not.toBeNull();
      expect(find('studio-nav-workspaces')?.textContent?.trim()).toBe('Workspaces');
      find('studio-nav-workspaces')!.click();
      fixture.detectChanges();

      expect(TestBed.inject(StudioTabStateService).activeTab()).toEqual({ kind: 'welcome', page: 'workspaces' });
      expect(find('studio-nav-backdrop')).toBeNull();
    } finally {
      vi.unstubAllGlobals();
    }
  });

  it('renders only concrete workspace plus project in the titlebar breadcrumb area', () => {
    TestBed.configureTestingModule({
      imports: [StudioShellComponent],
      providers: [
        WORKSPACE_DIRECTORY_PROVIDER,
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    });
    const fixture = TestBed.createComponent(StudioShellComponent);
    const component = fixture.componentInstance;

    fixture.componentRef.setInput('knownProjectNames', ['Agent Task Processor']);
    fixture.componentRef.setInput('projectWatchPaths', [{
      name: 'Agent Task Processor',
      path: 'C:\\Projects\\Agent-Taskboard\\',
      rootPath: 'C:\\Projects\\Agent-Taskboard\\',
    }]);
    component.registryWorkspaces.set([workspace({
      id: 'ws-product',
      displayName: 'Product Lab',
      projects: [{
        ...project('PROJ-ATP'),
        displayName: 'Renamed Registry Label',
        storageLocation: 'c:/projects/agent-taskboard',
        workspaceId: 'ws-product',
      }],
    })]);

    component.openBoard('Agent Task Processor');
    fixture.detectChanges();

    const root: HTMLElement = fixture.nativeElement;
    const titlebar = root.querySelector<HTMLElement>('[data-testid="studio-titlebar"]');
    const workspaceEl = root.querySelector<HTMLElement>('[data-testid="studio-titlebar-active-workspace"]');
    const picker = root.querySelector<HTMLElement>('[data-testid="studio-project-picker-trigger"]');

    expect(workspaceEl?.textContent?.trim()).toBe('Product Lab');
    expect(picker?.textContent).toContain('Renamed Registry Label (PROJ-ATP)');
    expect(titlebar?.textContent).not.toContain('Agent Software Studio');
    expect(titlebar?.textContent).not.toContain('Workspace');
    expect(titlebar?.textContent).not.toContain('Board');
    expect(root.querySelector('[data-testid="studio-workspace-picker-trigger"]')?.getAttribute('aria-haspopup')).toBe('menu');
    expect(root.querySelector('[data-testid="studio-titlebar-active-tab"]')).toBeNull();

    // AGT-5403: the pickup mode is stated only once the project settings or the runner status answered.
    const autoToggle = () => root.querySelector('[data-testid="studio-titlebar-auto-toggle"]');
    expect(autoToggle()).toBeNull();
    fixture.componentRef.setInput('pickupModes', { 'Agent Task Processor': 'manual' });
    fixture.detectChanges();
    expect(autoToggle()?.textContent?.trim()).toBe('Manual');
  });
});

describe('StudioShellComponent global search', () => {
  it('renders the search input after the titlebar trigger is clicked', async () => {
    TestBed.configureTestingModule({
      imports: [StudioShellComponent],
      providers: [
        WORKSPACE_DIRECTORY_PROVIDER,
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    });
    const fixture = TestBed.createComponent(StudioShellComponent);
    fixture.detectChanges();

    const root: HTMLElement = fixture.nativeElement;
    const trigger = root.querySelector<HTMLButtonElement>('[data-testid="studio-global-search-trigger"]');
    expect(trigger).not.toBeNull();

    trigger!.click();
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();

    expect(root.querySelector('[data-testid="global-search-input"]')).not.toBeNull();
  });

  // AGT-3833: the palette is deferred until first use, so the shortcut has to
  // work before anything has opened it.
  for (const chord of [{ ctrlKey: true }, { metaKey: true }]) {
    it(`opens search with ${chord.ctrlKey ? 'Ctrl' : 'Cmd'}+K before search was ever opened`, async () => {
      TestBed.configureTestingModule({
        imports: [StudioShellComponent],
        providers: [WORKSPACE_DIRECTORY_PROVIDER, provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
      });
      const fixture = TestBed.createComponent(StudioShellComponent);
      fixture.detectChanges();
      const root: HTMLElement = fixture.nativeElement;
      expect(root.querySelector('[data-testid="global-search-input"]')).toBeNull();

      const event = new KeyboardEvent('keydown', { key: 'k', bubbles: true, cancelable: true, ...chord });
      document.body.dispatchEvent(event);
      fixture.detectChanges();
      await fixture.whenStable();
      fixture.detectChanges();

      expect(event.defaultPrevented).toBe(true);
      expect(fixture.componentInstance.globalSearchOpen()).toBe(true);
      expect(root.querySelector('[data-testid="global-search-input"]')).not.toBeNull();
    });
  }

  it('starts with a skip link to the main content', () => {
    TestBed.configureTestingModule({
      imports: [StudioShellComponent],
      providers: [WORKSPACE_DIRECTORY_PROVIDER, provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    });
    const fixture = TestBed.createComponent(StudioShellComponent);
    fixture.detectChanges();
    const root: HTMLElement = fixture.nativeElement;
    const first = root.querySelector<HTMLElement>('a[href], button, [tabindex="0"]');
    expect(first?.dataset['testid']).toBe('studio-skip-to-main');

    first!.click();
    expect(document.activeElement).toBe(root.querySelector('[data-testid="studio-main"]'));
  });
});

describe('StudioShellComponent project lane counts', () => {
  function configure(): { component: StudioShellComponent; taskService: TaskService } {
    localStorage.removeItem('atp.studio.tabs.v1');
    TestBed.configureTestingModule({
      imports: [StudioShellComponent],
      providers: [
        WORKSPACE_DIRECTORY_PROVIDER,
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    });
    const fixture = TestBed.createComponent(StudioShellComponent);
    return {
      component: fixture.componentInstance,
      taskService: TestBed.inject(TaskService),
    };
  }

  function task(over: Partial<TaskInfo>): TaskInfo {
    return {
      id: 'task-a',
      taskKey: 'watch::task-a',
      title: 'Task One',
      state: '2-ready',
      order: 1,
      agent: 'codex',
      createdAt: '2026-01-01T00:00:00Z',
      watchPath: 'C:/watch',
      projectName: 'Project A',
      folderPath: 'C:/watch/.orchestrator/jobs/task-a',
      lastActivity: '2026-01-01T00:00:00Z',
      sessionName: null,
      model: null,
      cliType: 'codex',
      useOwnSession: null,
      lastUsage: null,
      execution: null,
      commit: null,
      ...over,
    } as TaskInfo;
  }

  it('derives Ready, In Progress, and Human Review counts per project from grouped lanes', () => {
    const { component, taskService } = configure();
    taskService.grouped.set({
      backlog: [],
      preparation: [],
      orchestratorPrep: [],
      ready: [
        task({ id: 'a-ready-1', taskKey: 'watch::a-ready-1', projectName: 'Project A', state: '2-ready' }),
        task({ id: 'a-ready-2', taskKey: 'watch::a-ready-2', projectName: 'Project A', state: '2-ready' }),
        task({ id: 'b-ready-1', taskKey: 'watch::b-ready-1', projectName: 'Project B', state: '2-ready' }),
      ],
      progress: [
        task({ id: 'a-progress-1', taskKey: 'watch::a-progress-1', projectName: 'Project A', state: '3-progress' }),
      ],
      failedPickup: [],
      codeNotComplete: [],
      autoReview: [],
      humanReview: [
        task({ id: 'a-review-1', taskKey: 'watch::a-review-1', projectName: 'Project A', state: '5-human-review' }),
        task({ id: 'a-review-2', taskKey: 'watch::a-review-2', projectName: 'Project A', state: '5-human-review' }),
        task({ id: 'a-review-3', taskKey: 'watch::a-review-3', projectName: 'Project A', state: '5-human-review' }),
      ],
      escalated: [],
      review: [],
      completed: [],
      archive: [
        task({ id: 'a-archive-1', taskKey: 'watch::a-archive-1', projectName: 'Project A', state: '7-archive' }),
      ],
    });
    const rows = component.projectRows();
    const projectA = rows.find(row => row.name === 'Project A');
    const projectB = rows.find(row => row.name === 'Project B');

    expect(projectA?.totalJobs).toBe(6);
    expect(projectA?.laneCounts).toEqual({ ready: 2, progress: 1, humanReview: 3 });
    expect(projectB?.laneCounts).toEqual({ ready: 1, progress: 0, humanReview: 0 });

    taskService.grouped.set({
      ...taskService.grouped(),
      ready: [],
      progress: [
        task({ id: 'a-progress-1', taskKey: 'watch::a-progress-1', projectName: 'Project A', state: '3-progress' }),
        task({ id: 'a-progress-2', taskKey: 'watch::a-progress-2', projectName: 'Project A', state: '3-progress' }),
      ],
      humanReview: [],
      archive: [],
    });

    expect(component.projectRows().find(row => row.name === 'Project A')?.laneCounts)
      .toEqual({ ready: 0, progress: 2, humanReview: 0 });
  });

  it('folds escalated cards into the green Human Review chip', () => {
    const { component, taskService } = configure();
    taskService.grouped.set({
      backlog: [],
      preparation: [],
      orchestratorPrep: [],
      ready: [],
      progress: [],
      failedPickup: [],
      codeNotComplete: [],
      autoReview: [],
      humanReview: [
        task({ id: 'a-review-1', taskKey: 'watch::a-review-1', projectName: 'Project A', state: '5-human-review' }),
      ],
      escalated: [
        task({ id: 'a-esc-1', taskKey: 'watch::a-esc-1', projectName: 'Project A', state: '5e-escalated' }),
        task({ id: 'a-esc-2', taskKey: 'watch::a-esc-2', projectName: 'Project A', state: '5e-escalated' }),
      ],
      review: [],
      completed: [],
      archive: [],
    });

    const projectA = component.projectRows().find(row => row.name === 'Project A');
    // 1 human-review + 2 escalated -> the green chip counts all three.
    expect(projectA?.laneCounts.humanReview).toBe(3);
    expect(projectA?.totalJobs).toBe(3);
  });

  it('keeps Delivered/Completed and Backlog out of every counter', () => {
    const { component, taskService } = configure();
    taskService.grouped.set({
      backlog: [
        task({ id: 'a-backlog-1', taskKey: 'watch::a-backlog-1', projectName: 'Project A', state: '0-backlog' }),
      ],
      preparation: [],
      orchestratorPrep: [],
      ready: [
        task({ id: 'a-ready-1', taskKey: 'watch::a-ready-1', projectName: 'Project A', state: '2-ready' }),
      ],
      progress: [],
      failedPickup: [],
      codeNotComplete: [],
      autoReview: [],
      humanReview: [],
      escalated: [],
      review: [],
      completed: [
        task({ id: 'a-done-1', taskKey: 'watch::a-done-1', projectName: 'Project A', state: '6-completed' }),
        task({ id: 'a-done-2', taskKey: 'watch::a-done-2', projectName: 'Project A', state: '6-completed' }),
      ],
      archive: [],
    });

    const projectA = component.projectRows().find(row => row.name === 'Project A');
    // Only the single Ready card is active work; 2 delivered + 1 backlog count nowhere.
    expect(projectA?.laneCounts).toEqual({ ready: 1, progress: 0, humanReview: 0 });
    expect(projectA?.totalJobs).toBe(1);
  });

  it('does not double-count auto-review cards through the legacy `review` alias', () => {
    const { component, taskService } = configure();
    const autoReviewCards = [
      task({ id: 'a-auto-1', taskKey: 'watch::a-auto-1', projectName: 'Project A', state: '4-auto-review' }),
      task({ id: 'a-auto-2', taskKey: 'watch::a-auto-2', projectName: 'Project A', state: '4-auto-review' }),
    ];
    taskService.grouped.set({
      backlog: [],
      preparation: [],
      orchestratorPrep: [],
      ready: [
        task({ id: 'a-ready-1', taskKey: 'watch::a-ready-1', projectName: 'Project A', state: '2-ready' }),
      ],
      progress: [],
      failedPickup: [],
      codeNotComplete: [],
      autoReview: autoReviewCards,
      humanReview: [],
      escalated: [],
      // GroupedJobs.review is the legacy alias === autoReview; the same cards appear here.
      review: autoReviewCards,
      completed: [],
      archive: [],
    });

    const projectA = component.projectRows().find(row => row.name === 'Project A');
    // Auto-review is not a board chip; the alias must not inflate the total either.
    expect(projectA?.laneCounts).toEqual({ ready: 1, progress: 0, humanReview: 0 });
    expect(projectA?.totalJobs).toBe(1);
  });

  it('keeps the project total equal to the sum of the three visible board chips (sum-invariant)', () => {
    const { component, taskService } = configure();
    taskService.grouped.set({
      backlog: [
        task({ id: 'a-backlog-1', taskKey: 'watch::a-backlog-1', projectName: 'Project A', state: '0-backlog' }),
      ],
      preparation: [],
      orchestratorPrep: [],
      ready: [
        task({ id: 'a-ready-1', taskKey: 'watch::a-ready-1', projectName: 'Project A', state: '2-ready' }),
        task({ id: 'a-ready-2', taskKey: 'watch::a-ready-2', projectName: 'Project A', state: '2-ready' }),
      ],
      progress: [
        task({ id: 'a-progress-1', taskKey: 'watch::a-progress-1', projectName: 'Project A', state: '3-progress' }),
      ],
      failedPickup: [],
      codeNotComplete: [],
      autoReview: [
        task({ id: 'a-auto-1', taskKey: 'watch::a-auto-1', projectName: 'Project A', state: '4-auto-review' }),
      ],
      humanReview: [
        task({ id: 'a-review-1', taskKey: 'watch::a-review-1', projectName: 'Project A', state: '5-human-review' }),
      ],
      escalated: [
        task({ id: 'a-esc-1', taskKey: 'watch::a-esc-1', projectName: 'Project A', state: '5e-escalated' }),
      ],
      review: [],
      completed: [
        task({ id: 'a-done-1', taskKey: 'watch::a-done-1', projectName: 'Project A', state: '6-completed' }),
      ],
      archive: [],
    });

    const projectA = component.projectRows().find(row => row.name === 'Project A');
    const counts = projectA!.laneCounts;
    // The one defining rule: the aggregate equals the sum of the numbers shown
    // one level below it. Ready(2) + Progress(1) + Human(1 review + 1 escalated).
    expect(counts).toEqual({ ready: 2, progress: 1, humanReview: 2 });
    expect(projectA?.totalJobs).toBe(counts.ready + counts.progress + counts.humanReview);
    expect(projectA?.totalJobs).toBe(5);
  });
});
describe('StudioShellComponent hub tab label + icon', () => {
  function project(over: Partial<RegistryProjectSummary>): RegistryProjectSummary {
    return {
      id: 'proj-ass',
      displayName: 'Agent Software Studio',
      shortCode: 'ASS',
      workspaceId: 'ws-1',
      color: null,
      cliDefault: null,
      modelDefault: null,
      sortOrder: 0,
      storageLocation: 'C:/proj/ass',
      urls: [],
      archived: false,
      createdAt: '2026-01-01T00:00:00Z',
      ...over,
      sourceType: over.sourceType ?? 'local-folder',
      repositoryPath: over.repositoryPath ?? null,
      rootPath: over.rootPath ?? null,
      repositoryUrl: over.repositoryUrl ?? null,
    };
  }

  function workspace(over: Partial<RegistryWorkspaceListItem>): RegistryWorkspaceListItem {
    return {
      id: 'ws-1',
      displayName: 'Workspace One',
      sortOrder: 0,
      isDefault: false,
      color: null,
      createdAt: '2026-01-01T00:00:00Z',
      projects: [],
      ...over,
    };
  }

  function makeComponent(): StudioShellComponent {
    localStorage.removeItem('atp.studio.tabs.v1');
    TestBed.configureTestingModule({
      imports: [StudioShellComponent],
      providers: [
        WORKSPACE_DIRECTORY_PROVIDER,
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    });
    const component = TestBed.createComponent(StudioShellComponent).componentInstance;
    component.registryWorkspaces.set([workspace({ projects: [project({})] })]);
    return component;
  }

  it('shows shortCode + section name for a hub tab (e.g. "ASS · Wiki")', () => {
    const component = makeComponent();
    expect(component.tabLabel({ kind: 'hub', projectName: 'Agent Software Studio', section: 'wiki' }))
      .toBe('ASS · Wiki');
    expect(component.tabLabel({ kind: 'hub', projectName: 'Agent Software Studio', section: 'drift' }))
      .toBe('ASS · Drift');
    expect(component.tabLabel({ kind: 'hub', projectName: 'Agent Software Studio', section: 'settings' }))
      .toBe('ASS · Settings');
  });

  it('uses document metadata for the tab title and keeps the project as a prefix chip', () => {
    const component = makeComponent();
    const tab = {
      kind: 'hub' as const,
      projectName: 'Agent Software Studio',
      section: 'wiki',
      wikiTarget: {
        kind: 'page' as const,
        relPath: 'operations/pre-develop-gate-a-run-budget-overrun.md',
        title: 'Pre-develop gate run budget overrun',
      },
    };

    expect(component.tabPrefix(tab)).toBe('ASS');
    expect(component.tabTitle(tab)).toBe('Pre-develop gate run budget overrun');
  });

  it('uses Deck for the default rail when section is missing or unknown', () => {
    const component = makeComponent();
    expect(component.tabLabel({ kind: 'hub', projectName: 'Agent Software Studio' }))
      .toBe('ASS · Deck');
    expect(component.tabLabel({ kind: 'hub', projectName: 'Agent Software Studio', section: 'nonsense' }))
      .toBe('ASS · Deck');
  });

  it('falls back to the full project name when no shortCode is registered', () => {
    const component = makeComponent();
    expect(component.tabLabel({ kind: 'hub', projectName: 'Unknown Project', section: 'wiki' }))
      .toBe('Unknown Project · Wiki');
  });

  it('applies the shortCode to other project-scoped tabs for consistency', () => {
    const component = makeComponent();
    expect(component.tabLabel({ kind: 'board', projectName: 'Agent Software Studio' }))
      .toBe('ASS · Board');
  });
});

describe('StudioShellComponent document history shortcut', () => {
  it('maps Alt+Left to the active Wiki tab history', () => {
    localStorage.removeItem('atp.studio.tabs.v1');
    TestBed.configureTestingModule({
      imports: [StudioShellComponent],
      providers: [
        WORKSPACE_DIRECTORY_PROVIDER,
        provideZonelessChangeDetection(), provideHttpClient(),
        provideHttpClientTesting(), provideRouter([]),
      ],
    });
    const fixture = TestBed.createComponent(StudioShellComponent);
    const tabState = TestBed.inject(StudioTabStateService);
    tabState.closeAll();
    tabState.open({ kind: 'hub', projectName: 'Project A', section: 'wiki' }, 'new');
    tabState.open({
      kind: 'hub', projectName: 'Project A', section: 'wiki',
      wikiTarget: { kind: 'page', relPath: 'a.md' },
    }, 'replace-current');
    const go = vi.spyOn(history, 'go').mockImplementation(() => undefined);
    const event = new KeyboardEvent('keydown', {
      key: 'ArrowLeft', altKey: true, bubbles: true, cancelable: true,
    });

    fixture.componentInstance.onDocumentHistoryShortcut(event);

    expect(event.defaultPrevented).toBe(true);
    expect(go).toHaveBeenCalledWith(-1);
  });
});
