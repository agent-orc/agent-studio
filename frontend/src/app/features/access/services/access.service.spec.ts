import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { accessOverview } from '../testing/access-fixtures';
import { AccessService } from './access.service';

describe('AccessService', () => {
  let service: AccessService;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    service = TestBed.inject(AccessService);
    http = TestBed.inject(HttpTestingController);
  });
  afterEach(() => http.verify());

  async function flushLoad(): Promise<void> {
    http.expectOne('/api/auth/iam').flush(accessOverview());
    http.expectOne('/api/projects').flush([{ id: 'PROJ-001', displayName: 'Website', shortCode: 'WEB' }]);
    http.expectOne('/api/auth/runner-enrollments').flush([]);
    http.expectOne('/api/auth/runners').flush([{ id: 'runner_1', name: 'coding-host', createdAt: '2026-10-20T09:00:00Z', credentials: [] }]);
    await Promise.resolve();
    await Promise.resolve();
  }

  it('loads the overview and the project names', async () => {
    const loading = service.load();
    await flushLoad();
    await loading;
    expect(service.state()).toBe('ready');
    expect(service.projects()).toEqual([{ id: 'PROJ-001', displayName: 'Website' }]);
    expect(service.pendingInvitations().has('usr_dev')).toBe(true);
    expect(service.runners().map(runner => runner.id)).toEqual(['runner_1']);
  });

  it('shows an error state when the runner or project lists fail instead of an empty list', async () => {
    const loading = service.load();
    http.expectOne('/api/auth/iam').flush(accessOverview());
    http.expectOne('/api/projects').flush({ error: 'unavailable' }, { status: 503, statusText: 'Service Unavailable' });
    http.expectOne('/api/auth/runner-enrollments').flush([]);
    http.expectOne('/api/auth/runners').flush(
      { error: 'permission-denied', message: 'Enrolled runners are unavailable.' }, { status: 403, statusText: 'Forbidden' });
    await loading;
    expect(service.state()).toBe('ready');
    expect(service.runnersError()).toBe('Enrolled runners are unavailable.');
    expect(service.projectsError()).toBe('Projects could not be loaded, so project and environment scopes cannot be chosen.');
    expect(service.runners()).toEqual([]);

    const reloading = service.load();
    await flushLoad();
    await reloading;
    expect(service.runnersError()).toBeNull();
    expect(service.projectsError()).toBeNull();
  });

  it('reports a denied overview without an error dump', async () => {
    const loading = service.load();
    http.expectOne('/api/auth/iam').flush({ error: 'permission-denied' }, { status: 403, statusText: 'Forbidden' });
    http.expectOne('/api/projects').flush([]);
    http.expectOne('/api/auth/runner-enrollments').flush({ error: 'permission-denied' }, { status: 403, statusText: 'Forbidden' });
    // The runner lists load together; the refused enrollment list cancels the other.
    expect(http.expectOne('/api/auth/runners').cancelled).toBe(true);
    await loading;
    expect(service.state()).toBe('denied');
    expect(service.error()).toBe('Your account cannot view access settings.');
  });

  function refuseLoad(status: number): void {
    http.expectOne('/api/auth/iam').flush({ message: 'Denied Access' }, { status, statusText: 'Denied Access' });
    http.expectOne('/api/projects').flush([]);
    http.expectOne('/api/auth/runner-enrollments').flush([]);
    http.expectOne('/api/auth/runners').flush([]);
  }

  it.each([401, 403])('clears cached access data when a reload is denied with %i', async status => {
    const initial = service.load();
    await flushLoad();
    await initial;
    expect(service.overview()).not.toBeNull();

    const reloading = service.load();
    refuseLoad(status);
    await reloading;

    expect(service.state()).toBe('denied');
    expect(service.overview()).toBeNull();
    expect(service.projects()).toEqual([]);
    expect(service.enrollments()).toEqual([]);
    expect(service.runners()).toEqual([]);
  });

  it('keeps a newer denial when an older overview finishes last', async () => {
    const older = service.load();
    const overview = http.expectOne('/api/auth/iam');
    const projects = http.expectOne('/api/projects');
    const enrollments = http.expectOne('/api/auth/runner-enrollments');
    const runners = http.expectOne('/api/auth/runners');
    const newer = service.load();
    refuseLoad(403);
    await newer;

    overview.flush(accessOverview());
    projects.flush([]);
    enrollments.flush([]);
    runners.flush([]);
    await older;
    expect(service.state()).toBe('denied');
    expect(service.overview()).toBeNull();
  });

  it('keeps the refreshed roles when a previous overview fails late', async () => {
    const older = service.load();
    const overview = http.expectOne('/api/auth/iam');
    http.expectOne('/api/projects').flush([]);
    http.expectOne('/api/auth/runner-enrollments').flush([]);
    http.expectOne('/api/auth/runners').flush([]);
    const newer = service.load();
    await flushLoad();
    await newer;

    overview.flush({}, { status: 401, statusText: 'Unauthorized' });
    await older;
    expect(service.state()).toBe('ready');
    expect(service.overview()).toEqual(accessOverview());
    expect(service.error()).toBeNull();
  });

  it('drops delayed project and runner errors after a refused change', async () => {
    const loading = service.load();
    http.expectOne('/api/auth/iam').flush(accessOverview());
    const removing = service.removeBinding('rb_dev');
    http.expectOne('/api/auth/iam/bindings/rb_dev').flush({ message: 'Access revoked.' }, { status: 403, statusText: 'Forbidden' });
    await removing;

    const unavailable = { status: 503, statusText: 'Unavailable' };
    http.expectOne('/api/projects').flush({ message: 'Website offline.' }, unavailable);
    http.expectOne('/api/auth/runner-enrollments').flush([]);
    http.expectOne('/api/auth/runners').flush({ message: 'Host offline.' }, unavailable);
    await loading;
    expect(service.projectsError()).toBeNull();
    expect(service.runnersError()).toBeNull();
    expect(service.error()).toBe('Access revoked.');
    expect(service.state()).toBe('denied');
    expect(service.overview()).toBeNull();
  });

  it('withholds the one-time password when the refresh after reset is denied', async () => {
    const resetting = service.resetPassword('usr_dev');
    http.expectOne('/api/auth/users/usr_dev/reset-password').flush({ temporaryPassword: ['Tmp', 'once'].join('-') });
    await new Promise(resolve => setTimeout(resolve));
    refuseLoad(401);
    expect(await resetting).toBeNull();
    expect(service.state()).toBe('denied');
    expect(service.busy()).toBe(false);
  });

  it.each([401, 403])('withholds a runner credential after a %i while a newer reload is pending', async status => {
    const initial = service.load();
    await flushLoad();
    await initial;
    const issuing = service.issueRunnerCredential('runner_1');
    const request = http.expectOne('/api/auth/runners/runner_1/credentials');
    const older = service.load();
    const overview = http.expectOne('/api/auth/iam');
    http.expectOne('/api/projects').flush([]);
    http.expectOne('/api/auth/runner-enrollments').flush([]);
    http.expectOne('/api/auth/runners').flush([]);
    const newer = service.load();
    overview.flush({}, { status, statusText: 'Denied Access' });
    await older;

    request.flush({ runnerId: 'runner_1', credentialId: 'cred_late', scopes: ['repository.write'],
      secret: ['late', 'one-time-value'].join('.') });
    const issued = await issuing;
    const runners = service.runners();
    const cachedOverview = service.overview();

    await flushLoad();
    await newer;
    expect(issued).toBeNull();
    expect(runners).toEqual([]);
    expect(cachedOverview).toBeNull();
    expect(service.state()).toBe('ready');
    expect(service.runners()[0].credentials).toEqual([]);
  });

  it('discards a late runner credential even if access has since been restored', async () => {
    const loading = service.load();
    await flushLoad();
    await loading;
    const issuing = service.issueRunnerCredential('runner_1');
    const request = http.expectOne('/api/auth/runners/runner_1/credentials');
    const denied = service.load();
    refuseLoad(403);
    await denied;
    const restored = service.load();
    await flushLoad();
    await restored;

    request.flush({ runnerId: 'runner_1', credentialId: 'cred_old', scopes: ['repository.write'],
      secret: ['old', 'one-time-value'].join('.') });
    expect(await issuing).toBeNull();
    expect(service.runners()[0].credentials).toEqual([]);
    expect(service.state()).toBe('ready');
  });

  it('invites through the existing invitation route with explicit bindings and reloads', async () => {
    const grant = { role: 'developer', scope: { kind: 'project' as const, project: 'PROJ-001' } };
    const invited = service.invite('new.user', 'New User', [grant]);
    const request = http.expectOne('/api/auth/invitations');
    expect(request.request.method).toBe('POST');
    expect(request.request.body).toEqual({ username: 'new.user', displayName: 'New User', role: '', projects: null, bindings: [grant] });
    request.flush({ user: { username: 'new.user' }, signInLink: '/?invite=inv.x', expiresAt: '2026-10-21T09:00:00Z' });
    await new Promise(resolve => setTimeout(resolve));
    await flushLoad();
    expect((await invited)?.signInLink).toBe('/?invite=inv.x');
  });

  it('disables a user with a body that cannot rewrite role bindings', async () => {
    const disabling = service.setUserDisabled('usr_dev', true);
    const request = http.expectOne('/api/auth/users/usr_dev');
    expect(request.request.method).toBe('PUT');
    expect(request.request.body).toEqual({ disabled: true });
    request.flush({});
    await new Promise(resolve => setTimeout(resolve));
    await flushLoad();
    await disabling;
  });

  it('issues a run host code with only runner.deploy and its projects', async () => {
    const creating = service.createEnrollment('run-host-1', 'deploy', ['PROJ-001']);
    const request = http.expectOne('/api/auth/runner-enrollments');
    expect(request.request.method).toBe('POST');
    expect(request.request.body).toEqual({ name: 'run-host-1', scopes: ['runner.deploy'], projects: ['PROJ-001'] });
    request.flush({ enrollmentCode: 'enr.x.y' });
    await new Promise(resolve => setTimeout(resolve));
    await flushLoad();
    expect(await creating).toEqual({ enrollmentCode: 'enr.x.y' });
  });

  it('updates the runner from a successful issuance and exposes its secret only to the caller', async () => {
    const loading = service.load();
    await flushLoad();
    await loading;
    const scopes = ['runner.claim', 'repository.read'];
    const issuing = service.issueRunnerCredential('runner_1', scopes);
    const request = http.expectOne('/api/auth/runners/runner_1/credentials');
    expect(request.request.method).toBe('POST');
    expect(request.request.body).toEqual({ scopes });
    const secret = ['rnr', 'rotation', 'one-time-value'].join('.');
    const expiresAt = '2026-11-19T09:00:00Z';
    request.flush({ runnerId: 'runner_1', credentialId: 'cred_2', secret, scopes, expiresAt });

    expect((await issuing)?.secret).toBe(secret);
    expect(service.runners()[0].credentials).toEqual([{ id: 'cred_2', scopes, expiresAt }]);
  });

  it('keeps the server message when a mutation is refused', async () => {
    const adding = service.addBinding('user', 'usr_owner', 'owner', { kind: 'project', project: 'PROJ-001' });
    http.expectOne('/api/auth/iam/bindings').flush(
      { error: 'invalid-scope', message: 'Owner cannot be bound to a project scope.' }, { status: 400, statusText: 'Bad Request' });
    expect(await adding).toBeNull();
    expect(service.error()).toBe('Owner cannot be bound to a project scope.');
    expect(service.busy()).toBe(false);
  });
});
