import { afterEach, describe, expect, it, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import type { HttpRequest } from '@angular/common/http';
import { provideRouter } from '@angular/router';
import { ApplicationRef, provideZonelessChangeDetection } from '@angular/core';
import { App } from './app';
import { ProjectOverlaysService } from './features/project-detail/runtime';
import { TaskService } from './services/task.service';
import type { RegistryWorkspaceListItem, TaskDetail, TaskInfo } from './models/task.model';
import { ProjectLookupService } from './services/project-lookup.service';
import { StudioTabStateService } from './core/navigation/studio-tab-state.service';
import { studioTabKey } from './core/navigation/studio-tab';
import { TaskSelectionService, TriageController } from './features/task-detail/runtime';
import { ensureBrowserStorage } from '../testing/browser-storage';
import { OrchestratorFeedStore } from './features/orchestrator/state/orchestrator-feed.store';
import { PageContextService } from './services/page-context.service';
import { WORKSPACE_DIRECTORY_PROVIDER } from './services/workspace-directory.provider';

ensureBrowserStorage();

describe('App page chat request', () => {
  afterEach(() => TestBed.resetTestingModule());

  it('consumes only the handled request, so a later sheet mount cannot replay an old project', () => {
    TestBed.configureTestingModule({
      providers: [WORKSPACE_DIRECTORY_PROVIDER, App, provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    });
    const app = TestBed.inject(App);
    const pages = TestBed.inject(PageContextService);
    const page = (projectName: string) => ({
      projectName, pageType: 'doc' as const, relPath: 'index.md', title: 'Page', excerpt: '',
    });

    pages.openChat(page('Alpha'));
    const first = app.chatProjectRequest()!;
    pages.openChat(page('Beta'));
    const second = app.chatProjectRequest()!;
    app.onChatProjectRequestHandled(first);
    expect(app.chatProjectRequest()).toBe(second);
    app.onChatProjectRequestHandled(second);
    expect(app.chatProjectRequest()).toBeNull();
    app.ngOnDestroy();
  });
});

describe('App workspace Feed navigation', () => {
  afterEach(() => TestBed.resetTestingModule());

  it('focuses the feed tab, marks alerts seen, and never opens the project overlay', () => {
    localStorage.removeItem('atp.studio.tabs.v1');
    TestBed.configureTestingModule({
      providers: [WORKSPACE_DIRECTORY_PROVIDER, App, provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    });
    const app = TestBed.inject(App);
    const feed = TestBed.inject(OrchestratorFeedStore);
    const overlays = TestBed.inject(ProjectOverlaysService);
    const markSeen = vi.spyOn(feed, 'markAlertsSeen');

    app.openWorkspaceFeed();
    expect(app.studioTabState.activeTab()).toEqual({ kind: 'feed' });
    expect(overlays.orchFeedProject()).toBeNull();
    expect(markSeen).toHaveBeenCalledOnce();

    app.openWorkspaceFeed();
    expect(app.studioTabState.tabs().filter(tab => tab.kind === 'feed')).toHaveLength(1);
    expect(overlays.orchFeedProject()).toBeNull();
    expect(markSeen).toHaveBeenCalledTimes(2);
  });

  it('polls the feed only while the feed tab or the project overlay shows it (AGT-5413)', () => {
    localStorage.removeItem('atp.studio.tabs.v1');
    TestBed.configureTestingModule({
      providers: [WORKSPACE_DIRECTORY_PROVIDER, App, provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    });
    const start = vi.spyOn(TestBed.inject(OrchestratorFeedStore), 'start').mockImplementation(() => undefined);
    const app = TestBed.inject(App);
    vi.spyOn(app as unknown as { initializeStudio(): void }, 'initializeStudio').mockImplementation(() => undefined);
    app.auth.status.set({ profile: 'local', bootstrapRequired: false, authenticated: true, user: null });
    const overlays = TestBed.inject(ProjectOverlaysService);
    const polls = () => { TestBed.tick(); return start.mock.lastCall?.[0]; };

    app.studioTabState.open({ kind: 'decision-desk' });
    expect(polls()).toBe(false);
    app.openWorkspaceFeed();
    expect(polls()).toBe(true);
    app.studioTabState.open({ kind: 'decision-desk' });
    expect(polls()).toBe(false);
    overlays.orchFeedProject.set('Alpha');
    expect(polls()).toBe(true);
    app.ngOnDestroy();
  });
});

describe('App boot board reads (AGT-3088)', () => {
  afterEach(() => TestBed.resetTestingModule());

  const boardRequest = (request: HttpRequest<unknown>) => request.url === '/api/v1/studio/board';
  const watchPathsRequest = (request: HttpRequest<unknown>) => request.url.endsWith('/watch-paths');

  function configure(): { app: App; taskService: TaskService; http: HttpTestingController } {
    localStorage.removeItem('atp.studio.tabs.v1');
    // The address decides the first board read, and spec files in a worker share it.
    history.replaceState(null, '', '/');
    TestBed.configureTestingModule({
      providers: [WORKSPACE_DIRECTORY_PROVIDER, App, provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    });
    return { app: TestBed.inject(App), taskService: TestBed.inject(TaskService), http: TestBed.inject(HttpTestingController) };
  }

  it('starts one board read at boot; loading the project list does not queue another', () => {
    const { app, taskService, http } = configure();
    vi.spyOn(taskService, 'startLiveUpdates').mockImplementation(() => undefined);
    const loadWatchPaths = vi.spyOn(app, 'loadWatchPaths');

    (app as unknown as { initializeStudio(): void }).initializeStudio();
    expect(loadWatchPaths).toHaveBeenCalledWith(false);

    // Only the registry tells whether a workspace limits the board of all projects (AGT-5641).
    TestBed.tick();
    expect(http.match(boardRequest)).toHaveLength(0);
    TestBed.inject(ProjectLookupService).setWorkspaces([]);
    TestBed.tick();
    const boot = http.match(boardRequest);
    expect(boot).toHaveLength(1);
    expect(boot[0].request.params.has('full')).toBe(false);
    const refresh = vi.spyOn(taskService, 'refresh');
    http.expectOne(watchPathsRequest).flush([{ name: 'demo', path: 'C:/demo' }]);
    for (const request of http.match('/api/v1/projects')) request.flush([]);

    expect(refresh).not.toHaveBeenCalled();
    boot[0].flush({});
    expect(http.match(boardRequest)).toHaveLength(0);
    app.ngOnDestroy();
  });

  it('keeps a newly registered setup tab when watch paths arrive late', () => {
    const { app, http } = configure();
    const tabs = TestBed.inject(StudioTabStateService);
    const route = vi.spyOn(app as unknown as { syncStudioRouteFromHash(): boolean }, 'syncStudioRouteFromHash')
      .mockImplementation(() => { tabs.activateAllProjectsBoard(); return true; });
    app.watchPathsLoaded.set(true);
    tabs.open({ kind: 'hub', projectName: 'New project', section: 'settings' });
    app.loadWatchPaths(false);
    http.expectOne(watchPathsRequest).flush([{ name: 'Existing project', path: '/store/first' }]);
    for (const request of http.match('/api/v1/projects')) request.flush([{ displayName: 'New project', storageLocation: '/store/new', rootPath: '/repo/new', archived: false }]);
    expect(tabs.activeTab()).toEqual({ kind: 'hub', projectName: 'New project', section: 'settings' });
    expect(route).not.toHaveBeenCalled();
  });

  it('still refreshes the board when the project list reloads after a project delete', () => {
    const { app, taskService, http } = configure();
    const refresh = vi.spyOn(taskService, 'refresh').mockImplementation(() => undefined);

    app.loadWatchPaths();
    http.expectOne(watchPathsRequest).flush([{ name: 'demo', path: 'C:/demo' }]);
    for (const request of http.match('/api/v1/projects')) request.flush([]);

    expect(refresh).toHaveBeenCalledWith(true);
  });
});

describe('App (smoke)', () => {
  afterEach(() => {
    TestBed.resetTestingModule();
  });

  it('compiles + instantiates without throwing', async () => {
    // Bootstrap the compiled root so only the initial view loads. Importing App
    // into TestBed resolves the metadata for every deferred screen up front.
    TestBed.configureTestingModule({
      providers: [
        WORKSPACE_DIRECTORY_PROVIDER,
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    });
    const appRef = TestBed.inject(ApplicationRef);
    const host = document.createElement('app-root');
    const root = appRef.bootstrap(App, host);
    await appRef.whenStable();
    expect(root.instance).toBeInstanceOf(App);
    expect(host.querySelector('[data-testid="auth-gate"]')).not.toBeNull();
  });
});
describe('App studio-tab mirror (pager reuse)', () => {
  const TAB_STORAGE_KEY = 'atp.studio.tabs.v1';

  afterEach(() => {
    TestBed.resetTestingModule();
    localStorage.removeItem(TAB_STORAGE_KEY);
  });

  async function configure(): Promise<App> {
    TestBed.resetTestingModule();
    localStorage.removeItem(TAB_STORAGE_KEY);
    TestBed.configureTestingModule({
      providers: [
        WORKSPACE_DIRECTORY_PROVIDER,
        App,
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    });
    return TestBed.inject(App);
  }

  function taskDetail(id: string): TaskDetail {
    return {
      info: {
        id,
        taskKey: `C:/watch::${id}`,
        title: id,
        state: '2-ready',
        order: 1,
        agent: 'codex',
        createdAt: '2026-01-01T00:00:00Z',
        watchPath: 'C:/watch',
        projectName: 'Project A',
        folderPath: `C:/watch/.orchestrator/jobs/${id}`,
        lastActivity: '2026-01-01T00:00:00Z',
        sessionName: null,
        model: null,
        cliType: 'codex',
        useOwnSession: null,
        lastUsage: null,
        execution: null,
        commit: null,
      } as TaskInfo,
      promptMarkdown: '',
      promptHistory: [],
      titleHistory: [],
      statusMarkdown: null,
      contextUsage: null,
      log: [],
      summaryState: null,
      reviewEvidence: [],
    };
  }

  /** Directly drive the extracted mirror mapping (the effect body). */
  function mirror(app: App, detail: TaskDetail, retargetNav: boolean): void {
    (app as unknown as { mirrorSelectionToStudioTab(d: TaskInfo, r: boolean): void })
      .mirrorSelectionToStudioTab(detail.info, retargetNav);
  }

  it('retargets the active task tab in place on a pager/cursor step (no new tab)', async () => {
    const app = await configure();
    app.studioTabState.open({ kind: 'task', taskKey: 'C:/watch::task-a' });
    expect(app.studioTabState.tabs().map(studioTabKey)).toEqual([
      'board:__all__',
      'task:C:/watch::task-a',
    ]);

    // Pager step from A → B reuses A's tab.
    mirror(app, taskDetail('task-b'), true);

    expect(app.studioTabState.tabs().map(studioTabKey)).toEqual([
      'board:__all__',
      'task:C:/watch::task-b',
    ]);
    expect(app.studioTabState.activeKey()).toBe('task:C:/watch::task-b');
  });

  it('opens a fresh tab for a non-pager selection (board click)', async () => {
    const app = await configure();
    app.studioTabState.open({ kind: 'task', taskKey: 'C:/watch::task-a' });

    // No retarget hint → the second task gets its own tab.
    mirror(app, taskDetail('task-b'), false);

    expect(app.studioTabState.tabs().map(studioTabKey)).toEqual([
      'board:__all__',
      'task:C:/watch::task-a',
      'task:C:/watch::task-b',
    ]);
    expect(app.studioTabState.activeKey()).toBe('task:C:/watch::task-b');
  });

  it('focuses an already-open tab instead of duplicating, even on a pager step', async () => {
    const app = await configure();
    app.studioTabState.open({ kind: 'task', taskKey: 'C:/watch::task-a' });
    app.studioTabState.open({ kind: 'task', taskKey: 'C:/watch::task-b' });

    // Paging back to A, which still has its own tab → focus it, keep both.
    mirror(app, taskDetail('task-a'), true);

    expect(app.studioTabState.tabs().map(studioTabKey)).toEqual([
      'board:__all__',
      'task:C:/watch::task-a',
      'task:C:/watch::task-b',
    ]);
    expect(app.studioTabState.activeKey()).toBe('task:C:/watch::task-a');
  });

  it('closes the task view when its detail closes and returns to the previous view (AGT-5019)', async () => {
    const app = await configure();
    const selection = TestBed.inject(TaskSelectionService);
    app.studioTabState.open({ kind: 'decision-desk' });
    app.studioTabState.open({ kind: 'task', taskKey: 'C:/watch::task-a' });
    selection.selected.set(taskDetail('task-a'));
    TestBed.tick();

    selection.closeDetail();
    TestBed.tick();

    expect(app.studioTabState.tabs().map(studioTabKey)).not.toContain('task:C:/watch::task-a');
    expect(app.studioTabState.activeKey()).toBe('decision-desk');
  });
});

describe('App browser-history lane reconciliation', () => {
  afterEach(() => {
    history.replaceState(null, '', '/');
    TestBed.resetTestingModule();
  });

  it('suppresses the restored mismatch once, then handles a later external lane change', () => {
    TestBed.configureTestingModule({
      providers: [
        WORKSPACE_DIRECTORY_PROVIDER,
        App,
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    });
    TestBed.inject(App);
    const selection = TestBed.inject(TaskSelectionService);
    const triage = TestBed.inject(TriageController);
    const http = TestBed.inject(HttpTestingController);
    const externalChange = vi.spyOn(triage, 'handleExternalLaneChange');
    const restored = {
      id: 'task-a',
      key: 'AGT-2124',
      displayKey: 'AGT-2124',
      taskKey: 'C:/watch::task-a',
      title: 'Task A',
      state: '7-archive',
      order: 1,
      watchPath: 'C:/watch',
      projectName: 'Project A',
    } as TaskInfo;

    // A multi-project registry where no short code owns the `AGT` prefix:
    // the restore must let the backend resolve the public key.
    TestBed.inject(ProjectLookupService).setWorkspaces(([{ projects: [
      { id: 'PROJ-A', displayName: 'Project A', shortCode: 'PA', storageLocation: 'C:/watch' },
      { id: 'PROJ-B', displayName: 'Project B', shortCode: 'PB', storageLocation: 'C:/other' },
    ] }]) as unknown as RegistryWorkspaceListItem[]);
    selection.triageLaneState = '5-human-review';
    history.replaceState({
      studioTaskPager: {
        lane: '5-human-review',
        jobs: [{
          taskKey: restored.taskKey,
          routeKey: restored.key,
          id: restored.id,
          watchPath: restored.watchPath,
          title: restored.title,
        }],
        index: 0,
        capturedAt: Date.now(),
      },
    }, '', '/#/tasks/AGT-2124');
    selection.restoreFromUrl(true);
    http.expectOne(req => req.url.startsWith('/api/v1/projects/') && req.url.endsWith('/tasks/AGT-2124'))
      .flush({ info: restored } as TaskDetail);
    TestBed.tick();

    expect(externalChange).not.toHaveBeenCalled();

    selection.selected.set({ info: { ...restored, state: '6-completed' } } as TaskDetail);
    TestBed.tick();

    expect(externalChange).toHaveBeenCalledWith('7-archive', restored.taskKey);
    // The additive task core read (AGT-2956) is covered by task-selection-core.spec.ts.
    http.match(req => req.url.endsWith('/core')).forEach(req => req.flush(null, { status: 404, statusText: 'Not Found' }));
    http.verify();
  });
});

/**
 * AGT-2692 — operator sighting (2026-08-29): from the All-projects board,
 * opening a task switched the active workspace into that task's single
 * project, so closing the task stranded the operator there. The active tab
 * still drives the project scope; a task tab now reports the scope it was
 * opened in instead of the project it happens to belong to.
 */
describe('App active project scope on task open', () => {
  const TAB_STORAGE_KEY = 'atp.studio.tabs.v1';
  const ALL_BOARD_KEY = 'board:__all__';

  afterEach(() => {
    TestBed.resetTestingModule();
    localStorage.removeItem(TAB_STORAGE_KEY);
    localStorage.removeItem('activeProjects');
  });

  async function configure(): Promise<App> {
    TestBed.resetTestingModule();
    localStorage.removeItem(TAB_STORAGE_KEY);
    localStorage.setItem('activeProjects', '[]');
    TestBed.configureTestingModule({
      providers: [
        WORKSPACE_DIRECTORY_PROVIDER,
        App,
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    });
    const app = TestBed.inject(App);
    // The scope mirror is a constructor effect; give it a first run so the
    // seeded All-projects board is the established baseline.
    TestBed.tick();
    return app;
  }

  function boardTask(over: Partial<TaskInfo>): TaskInfo {
    return {
      id: 'task-a',
      taskKey: 'C:/watch::task-a',
      title: 'Task One',
      state: '2-ready',
      order: 1,
      agent: 'codex',
      createdAt: '2026-01-01T00:00:00Z',
      watchPath: 'C:/watch',
      projectName: 'Alpha',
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

  function seedJobs(app: App, jobs: TaskInfo[]): void {
    app.jobService.jobs.set(jobs);
    app.jobService.grouped.set({ ...app.jobService.grouped(), ready: jobs });
  }

  it('lands a board open on Overview in the selection too, so the previous tab is not reloaded', async () => {
    const app = await configure();
    const tabs = vi.spyOn(TestBed.inject(TaskSelectionService), 'loadResourcesForTab');
    app.onTaskDetailTabChange('timeline');

    app.openDetail(boardTask({}));

    expect(tabs.mock.calls).toEqual([['timeline'], [null]]);
    expect(app.routeDetailTab()).toBeNull();
  });

  it('starts every card opened from the board on Overview after another card was open on Cost (AGT-5859)', async () => {
    const app = await configure();
    const selection = TestBed.inject(TaskSelectionService);
    vi.spyOn(selection, 'openDetailAfterPaint').mockImplementation(() => undefined);
    vi.spyOn(selection, 'openDetailByTaskKey').mockImplementation(() => undefined);
    const show = (task: TaskInfo) => {
      selection.selected.set({ info: task } as TaskDetail);
      TestBed.tick();
    };
    const first = boardTask({});
    const second = boardTask({ id: 'task-b', taskKey: 'C:/watch::task-b' });
    seedJobs(app, [first, second]);
    app.studioRouteReady.set(true);
    TestBed.tick();

    app.openDetail(first);
    show(first);
    app.onTaskPaneChange('cost');
    expect(app.routeTaskPane()).toBe('cost');

    app.studioTabState.open({ kind: 'board', projectName: '__all__' });
    TestBed.tick();
    app.openDetail(second);
    show(second);
    expect(app.routeTaskPane()).toBeNull();

    // A dependency chip or a notice on the board opens the tab without `openDetail`.
    app.onTaskPaneChange('tests');
    app.studioTabState.open({ kind: 'board', projectName: '__all__' });
    TestBed.tick();
    app.studioTabState.open({ kind: 'task', taskKey: first.taskKey });
    show(first);
    expect(app.routeTaskPane()).toBeNull();
  });

  it('leaves the active scope on All projects when a task is opened from the cross-project board', async () => {
    const app = await configure();
    const task = boardTask({});
    seedJobs(app, [task]);
    expect(app.studioTabState.activeKey()).toBe(ALL_BOARD_KEY);
    expect([...app.activeProjects()]).toEqual([]);

    app.studioTabState.open({ kind: 'task', taskKey: task.taskKey });
    TestBed.tick();

    expect(app.studioTabState.activeKey()).toBe('task:C:/watch::task-a');
    // The detail is open, but the app is still workspace-wide.
    expect([...app.activeProjects()]).toEqual([]);
  });

  it('returns to the All-projects board with the scope intact when the task is closed', async () => {
    const app = await configure();
    const task = boardTask({});
    seedJobs(app, [task]);

    app.studioTabState.open({ kind: 'task', taskKey: task.taskKey });
    TestBed.tick();
    app.studioTabState.close('task:C:/watch::task-a');
    TestBed.tick();

    expect(app.studioTabState.activeKey()).toBe(ALL_BOARD_KEY);
    expect([...app.activeProjects()]).toEqual([]);
  });

  it('still narrows to the project when the task is opened from that project board', async () => {
    const app = await configure();
    const task = boardTask({});
    seedJobs(app, [task]);

    app.studioTabState.open({ kind: 'board', projectName: 'Alpha' });
    TestBed.tick();
    expect([...app.activeProjects()]).toEqual(['Alpha']);

    app.studioTabState.open({ kind: 'task', taskKey: task.taskKey });
    TestBed.tick();

    expect([...app.activeProjects()]).toEqual(['Alpha']);
  });

  it('keeps a cross-project task workspace-wide even when it belongs to another project', async () => {
    const app = await configure();
    const alpha = boardTask({});
    const beta = boardTask({ id: 'task-b', taskKey: 'C:/watch::task-b', projectName: 'Beta' });
    seedJobs(app, [alpha, beta]);

    // Open from the All-projects board, then page on to a task in a different
    // project: the iteration stays in the cross-project context.
    app.studioTabState.open({ kind: 'task', taskKey: alpha.taskKey });
    TestBed.tick();
    app.studioTabState.retarget('task:C:/watch::task-a', { kind: 'task', taskKey: beta.taskKey });
    TestBed.tick();

    expect(app.studioTabState.activeKey()).toBe('task:C:/watch::task-b');
    expect([...app.activeProjects()]).toEqual([]);
  });
});
