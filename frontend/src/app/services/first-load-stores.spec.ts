import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { AuthSessionState } from './auth.service';
import { ErrorDialogService } from './error-dialog.service';
import { ProjectLookupService } from './project-lookup.service';
import { TaskService } from './task.service';
import { WorkspaceScopeService } from './workspace-scope.service';

const DOWN = { status: 500, statusText: 'Server Error' };
const BOARD = { backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [], failedPickup: [], codeNotComplete: [],
  autoReview: [], humanReview: [], escalated: [], review: [], completed: [], archive: [] };

describe('first state of the shared stores (AGT-5403)', () => {
  let http: HttpTestingController;
  let tasks: TaskService;
  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [
      provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
      { provide: ErrorDialogService, useValue: { show: vi.fn() } },
    ] });
    http = TestBed.inject(HttpTestingController);
    tasks = TestBed.inject(TaskService);
    TestBed.inject(AuthSessionState).status.set({ profile: 'local', bootstrapRequired: false, authenticated: true });
  });
  const board = () => http.expectOne(request => request.url === '/api/v1/studio/board');
  const runner = () => http.expectOne('/api/v1/studio/runner/status');

  it('board: not loaded, failed, loaded after "Try again", and still valid on 304 and a later failure', () => {
    expect(tasks.boardRead.state()).toBe('not-loaded');
    tasks.refresh(true);
    board().flush({}, DOWN);
    runner().flush({ projects: {} });
    expect([tasks.boardRead.state(), tasks.boardRead.loadedAt()]).toEqual(['failed', null]);

    tasks.boardRead.retry();
    expect(tasks.boardRead.state()).toBe('not-loaded');
    board().flush(BOARD, { headers: { ETag: '"1"' } });
    runner().flush({ projects: {} });
    expect(tasks.boardRead.state()).toBe('loaded');

    tasks.refresh(true);
    board().flush(null, { status: 304, statusText: 'Not Modified' });
    expect(tasks.boardRead.state()).toBe('loaded');
    runner().flush({ projects: {} });

    tasks.refresh(true);
    board().flush({}, DOWN);
    expect(tasks.boardRead.state()).toBe('failed');
    expect(tasks.boardRead.loadedAt()).not.toBeNull();
  });

  it('runner status: not loaded, failed, loaded', () => {
    expect(tasks.runnerRead.state()).toBe('not-loaded');
    tasks.refreshRunnerStatus(true);
    runner().flush({}, DOWN);
    expect([tasks.runnerRead.state(), tasks.runnerRead.loadedAt()]).toEqual(['failed', null]);
    tasks.runnerRead.retry();
    runner().flush({ projects: {} });
    expect(tasks.runnerRead.state()).toBe('loaded');
  });

  it('registry: not loaded, failed with a reload request, loaded', () => {
    const lookup = TestBed.inject(ProjectLookupService);
    expect(lookup.registryRead.state()).toBe('not-loaded');
    lookup.registryRead.fail();
    lookup.registryRead.retry();
    expect(lookup.reloadRequested()).toBe(1);
    lookup.setWorkspaces([]);
    expect(lookup.registryRead.state()).toBe('loaded');
  });

  it('scoped board: waits for the registry, and a figure per project fails with it', () => {
    const lookup = TestBed.inject(ProjectLookupService);
    const scope = TestBed.inject(WorkspaceScopeService);
    tasks.boardRead.succeed();
    expect(scope.boardRead.state()).toBe('not-loaded');
    lookup.registryRead.fail();
    expect(scope.boardRead.state()).toBe('loaded');
    expect(scope.projectBoardRead.state()).toBe('failed');
    lookup.setWorkspaces([]);
    expect(scope.projectBoardRead.state()).toBe('loaded');
    tasks.boardRead.fail();
    expect(scope.boardRead.state()).toBe('failed');
  });
});
