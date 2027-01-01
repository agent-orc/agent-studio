import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { App } from './app';
import type { TaskDetail, TaskInfo } from './models/task.model';
import { StudioTabStateService } from './core/navigation/studio-tab-state.service';
import { StudioTabStateService as LegacyStudioTabStateService } from './features/studio-shell/services/studio-tab-state.service';
import type { StudioTab } from './core/navigation/studio-tab';
import { WorkspaceOverlaysService } from './core/workspace/workspace-overlays.service';
import { TaskSelectionService } from './features/task-detail/runtime';
import { ensureBrowserStorage } from '../testing/browser-storage';
import { ProjectLookupService } from './services/project-lookup.service';
import { WORKSPACE_DIRECTORY_PROVIDER } from './services/workspace-directory.provider';

ensureBrowserStorage();

/**
 * Frontend layering F02 moved hash routing and persisted view state to
 * core/navigation. The Increment 3 shell (AGT-5019) is the only host: it must
 * resolve a task deep link, survive a reload, follow Back and Forward, restore
 * the same view under the unchanged storage key, and open every hash route the
 * router knew before the shell change.
 */
const TAB_STORAGE_KEY = 'atp.studio.tabs.v1';
const TASK_TAB_KEY = 'task:C:/watch::task-a';

const task = {
  id: 'task-a',
  key: 'AGT-7',
  displayKey: 'AGT-7',
  taskKey: 'C:/watch::task-a',
  title: 'Task A',
  state: '2-ready',
  order: 1,
  watchPath: 'C:/watch',
  projectName: 'Project A',
} as TaskInfo;

interface AppRouting {
  syncStudioRouteFromHash(fromHistory?: boolean): boolean;
}

function boot(): { app: App; restore: ReturnType<typeof vi.spyOn> } {
  TestBed.resetTestingModule();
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
  // The detail fetch is the task-detail feature's business; these specs only
  // follow which reference each host hands to it.
  const restore = vi.spyOn(TestBed.inject(TaskSelectionService), 'restoreFromUrl').mockImplementation(() => undefined);
  TestBed.tick();
  return { app, restore };
}

/** Hash listener body of the running app (registered after sign-in). */
function applyHash(app: App, fromHistory = false): boolean {
  return (app as unknown as AppRouting).syncStudioRouteFromHash(fromHistory);
}

function resolveSelection(): void {
  TestBed.inject(TaskSelectionService).selected.set({ info: { ...task } } as TaskDetail);
  TestBed.tick();
}

function traverse(step: () => void): Promise<void> {
  return new Promise(resolve => {
    window.addEventListener('popstate', () => resolve(), { once: true });
    step();
  });
}

function storedTabs(): string | null {
  return localStorage.getItem(TAB_STORAGE_KEY);
}

beforeEach(() => {
  localStorage.removeItem(TAB_STORAGE_KEY);
  localStorage.setItem('activeProjects', '[]');
  history.replaceState(null, '', '/');
});

afterEach(() => {
  TestBed.resetTestingModule();
  vi.restoreAllMocks();
  localStorage.removeItem(TAB_STORAGE_KEY);
  localStorage.removeItem('activeProjects');
  history.replaceState(null, '', '/');
});

describe('Studio shell navigation', () => {
  it('opens a task deep link as its task tab and keeps the canonical hash', () => {
    history.replaceState(null, '', '/#/tasks/AGT-7');
    const { app, restore } = boot();

    expect(applyHash(app)).toBe(true);
    expect(restore).toHaveBeenCalledWith(false);
    expect(app.studioRouteReady()).toBe(false);

    resolveSelection();

    expect(app.studioTabState.activeKey()).toBe(TASK_TAB_KEY);
    expect(app.studioRouteReady()).toBe(true);
    expect(window.location.hash).toBe('#/tasks/AGT-7');
  });

  it('restores the same task tab after a reload under the unchanged storage key', () => {
    history.replaceState(null, '', '/#/tasks/AGT-7');
    const first = boot();
    applyHash(first.app);
    resolveSelection();
    const snapshot = storedTabs();
    expect(snapshot).not.toBeNull();
    expect(JSON.parse(snapshot!)).toMatchObject({ v: 1, activeKey: TASK_TAB_KEY });

    // Reload: a fresh injector reads the same key before any route resolves.
    const { app } = boot();
    expect(app.studioTabState.activeKey()).toBe(TASK_TAB_KEY);
    expect(app.studioTabState.tabs().filter(tab => tab.kind === 'task')).toEqual([
      { kind: 'task', taskKey: task.taskKey, scope: { kind: 'all-projects' } },
    ]);
    applyHash(app);
    resolveSelection();
    expect(app.studioTabState.activeKey()).toBe(TASK_TAB_KEY);
    expect(app.studioTabState.tabs().filter(tab => tab.kind === 'task')).toHaveLength(1);
    expect(storedTabs()).toBe(snapshot);
  });

  it('follows Back to the board and Forward to the same task tab', async () => {
    history.replaceState(null, '', '/#/board');
    const { app, restore } = boot();
    expect(applyHash(app)).toBe(true);
    TestBed.tick();
    expect(app.studioTabState.activeKey()).toBe('board:__all__');

    // Opening the task pushes its route on top of the board entry.
    resolveSelection();
    expect(app.studioTabState.activeKey()).toBe(TASK_TAB_KEY);
    expect(window.location.hash).toBe('#/tasks/AGT-7');

    await traverse(() => history.back());
    expect(window.location.hash).toBe('#/board');
    applyHash(app, true);
    TestBed.tick();
    expect(app.studioTabState.activeKey()).toBe('board:__all__');

    await traverse(() => history.forward());
    expect(window.location.hash).toBe('#/tasks/AGT-7');
    expect(applyHash(app, true)).toBe(true);
    expect(restore).toHaveBeenLastCalledWith(true);
    resolveSelection();
    expect(app.studioTabState.activeKey()).toBe(TASK_TAB_KEY);
    expect(app.studioTabState.tabs().filter(tab => tab.kind === 'task')).toHaveLength(1);
  });
});

describe('Hash routes known before the Increment 3 shell (AGT-5019)', () => {
  /** Registry project the project routes resolve by its stable id. */
  function registerProject(): void {
    TestBed.inject(ProjectLookupService).setWorkspaces([{
      id: 'ws-1', displayName: 'Workspace One', sortOrder: 0, isDefault: true, color: null,
      createdAt: '2026-01-01T00:00:00Z', // fixed-date: registry fixture, not a clock read
      projects: [{ id: 'proj-a', displayName: 'Project A', shortCode: 'PA', workspaceId: 'ws-1', color: null,
        cliDefault: null, modelDefault: null, sortOrder: 0, storageLocation: 'C:/watch', repositoryPath: null,
        rootPath: null, repositoryUrl: null, sourceType: 'local-folder', urls: [], archived: false,
        createdAt: '2026-01-01T00:00:00Z' }], // fixed-date: registry fixture, not a clock read
    }]);
  }

  // Every non-hub route grammar of core/navigation/studio-route.ts before this
  // change. Project Hub pages resolve through ProjectHubUrlService and are
  // covered end to end by e2e/studio-shell/increment3-routes.spec.ts.
  it.each<[string, Partial<StudioTab> & { kind: StudioTab['kind'] }]>([
    ['#/board', { kind: 'board', projectName: '__all__' }],
    ['#/decision-desk', { kind: 'decision-desk' }],
    ['#/decisions/DEC-AGT-12', { kind: 'decision-record', id: 'DEC-AGT-12' }],
    ['#/feed', { kind: 'feed' }],
    ['#/chat-history', { kind: 'welcome', page: 'chats' }],
    ['#/epics', { kind: 'workbenches', projectName: null }],
    ['#/graph', { kind: 'graph', projectName: null }],
    ['#/workbenches', { kind: 'workbenches', projectName: null }],
    ['#/workspace/deployments', { kind: 'deployment-dashboard' }],
    ['#/workspace/team', { kind: 'team', teamMemberId: null }],
    ['#/workspace/team/goals:proj-a?focus=G-1', { kind: 'team', teamMemberId: 'goals:proj-a', goalKey: 'G-1' }],
    ['#/workspace/operations/structure', { kind: 'structure' }],
    ['#/workspace/settings/access', { kind: 'workspace-settings' }],
    ['#/magazine/installation', { kind: 'magazine', scope: 'installation' }],
    ['#/projects/proj-a/board', { kind: 'board', projectName: 'Project A' }],
    ['#/projects/proj-a/epics', { kind: 'workbenches', projectName: 'Project A' }],
    ['#/projects/proj-a/graph', { kind: 'graph', projectName: 'Project A' }],
    ['#/projects/proj-a/workbenches', { kind: 'workbenches', projectName: 'Project A' }],
    ['#/projects/proj-a/workbenches/wb-1', { kind: 'workbench', projectName: 'Project A', workbenchId: 'wb-1' }],
    ['#/projects/proj-a/operations/structure', { kind: 'structure', projectName: 'Project A' }],
  ])('opens %s as its view', (hash, expected) => {
    history.replaceState(null, '', `/${hash}`);
    const { app } = boot();
    registerProject();
    TestBed.inject(WorkspaceOverlaysService).syncFromHash();

    expect(applyHash(app)).toBe(true);
    TestBed.tick();

    expect(app.studioTabState.activeTab()).toMatchObject(expected);
    expect(app.studioRouteReady()).toBe(true);
  });

  it('opens the new workspace pages by their own routes', () => {
    for (const [hash, page] of [['#/projects', 'projects'], ['#/chats', 'chats'], ['#/workspaces', 'workspaces']] as const) {
      history.replaceState(null, '', `/${hash}`);
      const { app } = boot();
      expect(applyHash(app)).toBe(true);
      expect(app.studioTabState.activeTab()).toEqual({ kind: 'welcome', page });
    }
    history.replaceState(null, '', '/#/overview');
    const { app } = boot();
    expect(applyHash(app)).toBe(true);
    expect(app.studioTabState.activeTab()).toEqual({ kind: 'welcome' });
  });
});

describe('Legacy navigation entry points', () => {
  it('resolve to the same root tab state as core navigation', () => {
    expect(LegacyStudioTabStateService).toBe(StudioTabStateService);
  });
});
