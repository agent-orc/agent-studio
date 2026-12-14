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
import { TaskSelectionService } from './features/task-detail/runtime';
import { taskReferenceFromUrl, writeTaskUrl } from './features/task-detail/state/task-url';
import { ensureBrowserStorage } from '../testing/browser-storage';
import { WORKSPACE_DIRECTORY_PROVIDER } from './services/workspace-directory.provider';

ensureBrowserStorage();

/**
 * Frontend layering F02, layout choice A (keep both layouts): hash routing
 * and persisted tab state moved to core/navigation. Both hosts must still
 * resolve a task deep link, survive a reload, follow Back and Forward, and
 * restore the same tab under the unchanged storage key.
 */
const TAB_STORAGE_KEY = 'atp.studio.tabs.v1';
const VSCODE_FLAG_KEY = 'atp.flag.vsCodeLayout';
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

function boot(layout: 'studio' | 'legacy'): { app: App; restore: ReturnType<typeof vi.spyOn> } {
  TestBed.resetTestingModule();
  localStorage.setItem(VSCODE_FLAG_KEY, layout === 'studio' ? '1' : '0');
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
  localStorage.removeItem(VSCODE_FLAG_KEY);
  localStorage.removeItem('activeProjects');
  history.replaceState(null, '', '/');
});

describe('Studio layout navigation (vsCodeLayout on)', () => {
  it('opens a task deep link as its task tab and keeps the canonical hash', () => {
    history.replaceState(null, '', '/#/tasks/AGT-7');
    const { app, restore } = boot('studio');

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
    const first = boot('studio');
    applyHash(first.app);
    resolveSelection();
    const snapshot = storedTabs();
    expect(snapshot).not.toBeNull();
    expect(JSON.parse(snapshot!)).toMatchObject({ v: 1, activeKey: TASK_TAB_KEY });

    // Reload: a fresh injector reads the same key before any route resolves.
    const { app } = boot('studio');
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
    const { app, restore } = boot('studio');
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

describe('Legacy layout navigation (vsCodeLayout off)', () => {
  it('leaves a task deep link to the task selection and opens no editor tab', () => {
    history.replaceState(null, '', '/#/tasks/AGT-7');
    const { app } = boot('legacy');
    const before = app.studioTabState.tabs();

    expect(applyHash(app)).toBe(false);
    expect(taskReferenceFromUrl(new URL(window.location.href))).toBe('AGT-7');

    resolveSelection();

    expect(app.studioTabState.tabs()).toEqual(before);
    expect(window.location.hash).toBe('#/tasks/AGT-7');
  });

  it('keeps the persisted task tab under the unchanged storage key across a reload', () => {
    // A Studio session left the task tab active; the legacy host must not
    // rewrite or drop it, so switching back restores the same tab.
    history.replaceState(null, '', '/#/tasks/AGT-7');
    const studio = boot('studio');
    applyHash(studio.app);
    resolveSelection();
    const snapshot = storedTabs();
    expect(JSON.parse(snapshot ?? 'null')).toMatchObject({ v: 1, activeKey: TASK_TAB_KEY });

    const first = boot('legacy');
    applyHash(first.app);
    resolveSelection();
    expect(storedTabs()).toBe(snapshot);

    const { app } = boot('legacy');
    expect(app.studioTabState.activeKey()).toBe(TASK_TAB_KEY);
    expect(storedTabs()).toBe(snapshot);
    expect(taskReferenceFromUrl(new URL(window.location.href))).toBe('AGT-7');
  });

  it('hands Back and Forward to the task selection through popstate', async () => {
    const { app, restore } = boot('legacy');
    writeTaskUrl('AGT-7', 'push');
    expect(window.location.hash).toBe('#/tasks/AGT-7');

    await traverse(() => history.back());
    expect(taskReferenceFromUrl(new URL(window.location.href))).toBeNull();
    expect(restore).toHaveBeenLastCalledWith(true);
    expect(applyHash(app, true)).toBe(false);

    await traverse(() => history.forward());
    expect(taskReferenceFromUrl(new URL(window.location.href))).toBe('AGT-7');
    expect(restore).toHaveBeenLastCalledWith(true);
    expect(applyHash(app, true)).toBe(false);
    expect(app.studioTabState.tabs().some(tab => tab.kind === 'task')).toBe(false);
  });
});

describe('Legacy navigation entry points', () => {
  it('resolve to the same root tab state as core navigation', () => {
    expect(LegacyStudioTabStateService).toBe(StudioTabStateService);
  });
});
