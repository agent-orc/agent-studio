import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { of } from 'rxjs';
import { App } from './app';
import { WORKSPACE_DIRECTORY, type WorkspaceDirectory } from './core/workspace/workspace-directory.port';
import { WorkspaceManagerService } from './core/workspace/workspace-manager.service';
import { WorkspaceOverlaysService } from './core/workspace/workspace-overlays.service';
import { StudioShellComponent } from './features/studio-shell';
import { TaskSelectionService } from './features/task-detail/runtime';
import { ensureBrowserStorage } from '../testing/browser-storage';

ensureBrowserStorage();

/**
 * Frontend layering F03 moved workspace selection, onboarding and the settings
 * overlay state to core/workspace. The Increment 3 shell (AGT-5019) must drive
 * the one root instance of each service, and the workspace manager must reach
 * the registry only through the directory port bound at the root.
 */

function recordingDirectory() {
  return {
    workspaceNames: vi.fn<WorkspaceDirectory['workspaceNames']>(() => of(['Alpha', 'Beta'])),
    refresh: vi.fn<WorkspaceDirectory['refresh']>(),
  } satisfies WorkspaceDirectory;
}

async function boot() {
  TestBed.resetTestingModule();
  const directory = recordingDirectory();
  TestBed.configureTestingModule({
    imports: [StudioShellComponent],
    providers: [
      App,
      { provide: WORKSPACE_DIRECTORY, useValue: directory },
      provideZonelessChangeDetection(),
      provideHttpClient(),
      provideHttpClientTesting(),
      provideRouter([]),
    ],
  });
  await TestBed.compileComponents();
  const app = TestBed.inject(App);
  vi.spyOn(TestBed.inject(TaskSelectionService), 'restoreFromUrl').mockImplementation(() => undefined);
  TestBed.tick();
  return {
    app,
    directory,
    manager: TestBed.inject(WorkspaceManagerService),
    overlays: TestBed.inject(WorkspaceOverlaysService),
  };
}

beforeEach(() => {
  localStorage.setItem('activeProjects', '[]');
  history.replaceState(null, '', '/');
});

afterEach(() => {
  TestBed.resetTestingModule();
  vi.restoreAllMocks();
  localStorage.removeItem('activeProjects');
  history.replaceState(null, '', '/');
});

describe('core workspace state in the studio shell', () => {
  it('switches workspaces through the root manager and its directory port', async () => {
    const { app, directory, manager } = await boot();
    expect(app.workspaceManager).toBe(manager);

    app.workspaceManager.openCreate();
    expect(manager.createOpen()).toBe(true);
    expect(manager.knownNames()).toEqual(['Alpha', 'Beta']);

    app.workspaceManager.refreshAndClose();
    expect(manager.createOpen()).toBe(false);
    expect(manager.registryChanged()).toBe(1);
    expect(directory.refresh).toHaveBeenCalledTimes(1);
    expect(directory.workspaceNames).toHaveBeenCalledTimes(2);
  });

  it('opens and completes project onboarding on the same manager', async () => {
    const { app, directory, manager } = await boot();

    app.workspaceManager.openProjectOnboard('ws-1');
    expect(manager.onboardProjectOpen()).toBe(true);
    expect(manager.onboardWorkspaceId()).toBe('ws-1');

    manager.refreshAfterProjectCreate();
    expect(app.workspaceManager.onboardProjectOpen()).toBe(false);
    expect(app.workspaceManager.onboardWorkspaceId()).toBeNull();
    expect(directory.refresh).toHaveBeenCalledTimes(1);
  });

  it('opens and closes workspace settings on the root overlay state and its hash', async () => {
    const { app, overlays } = await boot();

    app.openWorkspaceSettings();
    TestBed.tick();
    expect(overlays.settingsOpen()).toBe(true);
    expect(overlays.section()).toBe('overview');
    expect(app.workspaceOverlaysOpen()).toBe(true);
    expect(window.location.hash).toBe('#/workspace/settings');
    expect(app.studioTabState.activeTab()?.kind).toBe('workspace-settings');

    app.toggleWorkspaceSettings();
    TestBed.tick();
    expect(overlays.settingsOpen()).toBe(false);
    expect(app.workspaceOverlaysOpen()).toBe(false);
    expect(window.location.hash).toBe('');
  });
});

describe('Studio host project directory actions', () => {
  it('opens the workspace dialogs on the manager the root App renders them from', async () => {
    const { app, manager } = await boot();
    const shell = TestBed.createComponent(StudioShellComponent).componentInstance;

    shell.onAddWorkspace();
    expect(app.workspaceManager.createOpen()).toBe(true);

    shell.onAddProjectToWorkspace('ws-2');
    expect(manager.onboardProjectOpen()).toBe(true);
    expect(app.workspaceManager.onboardWorkspaceId()).toBe('ws-2');
  });
});
