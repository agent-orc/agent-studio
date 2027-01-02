import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { of } from 'rxjs';
import { AuthService, type AuthStatus } from '../../services/auth.service';
import { ProjectLookupService } from '../../services/project-lookup.service';
import { TaskService } from '../../services/task.service';
import type { RegistryWorkspaceListItem } from '../../models/task.model';
import { WorkspaceManagerService } from '../../core/workspace/workspace-manager.service';
import { ServerCheckoutStore } from './server-checkout.store';
import { urlProject } from './testing/server-checkout.fixtures';

function workspace(projects = [urlProject()]): RegistryWorkspaceListItem[] {
  return [{ id: 'ws-default', displayName: 'Default', projects } as unknown as RegistryWorkspaceListItem];
}

describe('ServerCheckoutStore (AGT-3809)', () => {
  const auth = signal<AuthStatus | null>({ authenticated: true, profile: 'local', bootstrapRequired: false });
  const tasks = { getRegistryWorkspaces: vi.fn() };
  const manager = { notifyRegistryChanged: vi.fn() };
  let store: ServerCheckoutStore;
  let lookup: ProjectLookupService;
  let http: HttpTestingController;

  beforeEach(() => {
    vi.useFakeTimers();
    auth.set({ authenticated: true, profile: 'local', bootstrapRequired: false });
    tasks.getRegistryWorkspaces.mockReset();
    manager.notifyRegistryChanged.mockReset();
    TestBed.configureTestingModule({ providers: [
      provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
      { provide: AuthService, useValue: { status: auth } },
      { provide: TaskService, useValue: tasks },
      { provide: WorkspaceManagerService, useValue: manager },
    ] });
    store = TestBed.inject(ServerCheckoutStore);
    lookup = TestBed.inject(ProjectLookupService);
    http = TestBed.inject(HttpTestingController);
    lookup.setWorkspaces(workspace([urlProject(), urlProject({ id: 'PROJ-1', displayName: 'Demo', repositoryPath: '/srv/demo' })]));
  });

  afterEach(() => {
    http.verify();
    vi.useRealTimers();
  });

  it('lists URL projects without a checkout for local sessions and networked Owners', () => {
    expect(store.noticeProjects().map(project => project.id)).toEqual(['PROJ-2']);
    auth.set({ authenticated: true, profile: 'networked', bootstrapRequired: false });
    expect(store.noticeProjects()).toEqual([]);
    auth.set({ authenticated: true, profile: 'networked', bootstrapRequired: false,
      user: { id: 'owner', username: 'owner', displayName: 'Owner', role: 'owner', projects: [], disabled: false, mustChangePassword: false } });
    expect(store.noticeProjects().map(project => project.id)).toEqual(['PROJ-2']);
  });

  it('does not expose monolith checkout routes on a standalone Task Server', () => {
    auth.set({ authenticated: true, profile: 'networked', bootstrapRequired: false, standaloneTaskServer: true,
      user: { id: 'owner', username: 'owner', displayName: 'Owner', role: 'owner', projects: [], disabled: false, mustChangePassword: false } });
    expect(store.noticeProjects()).toEqual([]);
    store.load('PROJ-2');
    store.start('PROJ-2');
    http.expectNone('/api/projects/PROJ-2/server-checkout');
  });

  it('keeps progress through a pending start and a transient status read failure', () => {
    store.load('PROJ-2');
    const beforeStart = http.expectOne('/api/projects/PROJ-2/server-checkout');
    store.start('PROJ-2');
    const start = http.expectOne(request => request.method === 'POST' && request.url.endsWith('/server-checkout'));
    beforeStart.flush({ projectId: 'PROJ-2', state: 'missing', step: null });
    store.load('PROJ-2');
    vi.advanceTimersByTime(3_000);
    http.expectNone('/api/projects/PROJ-2/server-checkout');
    expect(store.statusFor('PROJ-2')?.state).toBe('running');
    start.flush({ projectId: 'PROJ-2', state: 'running', step: 'clone' });
    vi.advanceTimersByTime(1_000);
    http.expectOne('/api/projects/PROJ-2/server-checkout').flush(null, { status: 503, statusText: 'Unavailable' });
    expect(store.statusFor('PROJ-2')?.state).toBe('running');
    vi.advanceTimersByTime(1_000);
    http.expectOne('/api/projects/PROJ-2/server-checkout').flush({ projectId: 'PROJ-2', state: 'failed', error: 'Clone failed.' });
    expect(store.viewFor(lookup.allProjects()[0])?.canStart).toBe(true);
    vi.advanceTimersByTime(5_000);
    http.expectNone('/api/projects/PROJ-2/server-checkout');
  });

  it('starts the clone, polls progress, and refreshes the registry with the new path', () => {
    store.start('PROJ-2');
    expect(store.statusFor('PROJ-2')?.state).toBe('running');
    http.expectOne(request => request.method === 'POST' && request.url === '/api/projects/PROJ-2/server-checkout')
      .flush({ projectId: 'PROJ-2', state: 'running', step: 'clone', repositoryUrl: 'https://github.com/example/library.git',
        repositoryPath: null, branch: null, error: null });
    vi.advanceTimersByTime(1_000);
    http.expectOne('/api/projects/PROJ-2/server-checkout').flush({ projectId: 'PROJ-2', state: 'running', step: 'checkout',
      repositoryUrl: 'https://github.com/example/library.git', repositoryPath: null, branch: 'develop', error: null });
    expect(store.viewFor(lookup.allProjects()[0])?.detail).toContain('develop');

    tasks.getRegistryWorkspaces.mockReturnValue(of(workspace([urlProject({ repositoryPath: '/srv/checkouts/PROJ-2' })])));
    vi.advanceTimersByTime(1_000);
    http.expectOne('/api/projects/PROJ-2/server-checkout').flush({ projectId: 'PROJ-2', state: 'ready', step: 'register',
      repositoryUrl: 'https://github.com/example/library.git', repositoryPath: '/srv/checkouts/PROJ-2', branch: 'develop', error: null });

    expect(tasks.getRegistryWorkspaces).toHaveBeenCalledWith({ includeArchived: true });
    expect(manager.notifyRegistryChanged).toHaveBeenCalled();
    expect(lookup.allProjects()[0].repositoryPath).toBe('/srv/checkouts/PROJ-2');
    expect(store.viewFor(lookup.allProjects()[0])?.path).toBe('/srv/checkouts/PROJ-2');
    vi.advanceTimersByTime(5_000);
  });

  it('checks a lost start response without posting twice and follows the accepted job', () => {
    const url = '/api/projects/PROJ-2/server-checkout';
    store.start('PROJ-2');
    store.start('PROJ-2');
    const start = http.expectOne(url);
    expect(start.request.method).toBe('POST');
    start.error(new ProgressEvent('error'));
    vi.advanceTimersByTime(1_000);
    const read = http.expectOne(url);
    expect(read.request.method).toBe('GET');
    read.flush({ projectId: 'PROJ-2', state: 'running', step: 'checkout' });
    store.start('PROJ-2');
    expect(store.statusFor('PROJ-2')?.step).toBe('checkout');
    tasks.getRegistryWorkspaces.mockReturnValue(of(workspace([urlProject({ repositoryPath: '/srv/library' })])));
    vi.advanceTimersByTime(1_000);
    http.expectOne(url).flush({ projectId: 'PROJ-2', state: 'ready', repositoryPath: '/srv/library' });
    expect(lookup.allProjects()[0].repositoryPath).toBe('/srv/library');
    vi.advanceTimersByTime(5_000);
  });

  it('permits a manual retry if the lost start cannot be verified', () => {
    const url = '/api/projects/PROJ-2/server-checkout';
    store.start('PROJ-2');
    http.expectOne(url).error(new ProgressEvent('error'));
    http.expectOne(url).error(new ProgressEvent('error'));
    expect(store.viewFor(lookup.allProjects()[0])?.canStart).toBe(true);
    vi.advanceTimersByTime(5_000);
    http.expectNone(url);
    store.start('PROJ-2');
    http.expectOne(url).flush({ projectId: 'PROJ-2', state: 'running', step: 'clone' });
    expect(store.statusFor('PROJ-2')?.state).toBe('running');
  });

  it('turns a refused start into a retryable failure with the backend reason', () => {
    store.start('PROJ-2');
    http.expectOne('/api/projects/PROJ-2/server-checkout')
      .flush({ error: 'This project already has a server checkout.' }, { status: 409, statusText: 'Conflict' });
    const view = store.viewFor(lookup.allProjects()[0])!;
    expect(view.state).toBe('failed');
    expect(view.detail).toBe('This project already has a server checkout.');
    expect(view.canStart).toBe(true);
  });
});
