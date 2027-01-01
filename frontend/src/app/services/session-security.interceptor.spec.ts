import { beforeEach, describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { HttpClient, provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { AuthService, AuthSessionState } from './auth.service';
import { STEP_UP_ACTIONS } from '../models/step-up.model';
import { sessionSecurityInterceptor } from './session-security.interceptor';
import { refusedStepUp } from './step-up-error';

describe('sessionSecurityInterceptor', () => {
  beforeEach(() => TestBed.resetTestingModule());

  function configure() {
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(withInterceptors([sessionSecurityInterceptor])),
        provideHttpClientTesting(),
      ],
    });
    return {
      http: TestBed.inject(HttpClient),
      requests: TestBed.inject(HttpTestingController),
      auth: TestBed.inject(AuthSessionState),
    };
  }

  it.each([
    ['step-up-required', false], ['step-up-other-action', true],
  ])('keeps the refused request for its confirmation after %s', (error, stillHeld) => {
    const { http, requests, auth } = configure();
    const dialog = {};
    auth.stepUpHolder.set(dialog);
    let failure: unknown;
    http.request('PUT', '/api/things?scope=one', { body: { level: 'click' } }).subscribe({ error: (refusal: unknown) => { failure = refusal; } });
    requests.expectOne('/api/things?scope=one').flush({ error }, { status: 403, statusText: 'Forbidden' });

    expect(refusedStepUp(failure, STEP_UP_ACTIONS.confirmationLevelChange, 'You confirm: a change.')).toEqual({
      action: 'confirmation-level.change', method: 'PUT', url: '/api/things?scope=one', body: { level: 'click' }, sentence: 'You confirm: a change.',
    });
    // A confirmation for another action stays valid for its own.
    expect(auth.stepUpHolder() === dialog).toBe(stillHeld);
  });

  it('returns a networked Studio session to the login gate after an API 401', () => {
    const { http, requests, auth } = configure();
    auth.status.set({
      profile: 'networked',
      bootstrapRequired: false,
      authenticated: true,
      user: {
        id: 'usr_owner', username: 'owner', displayName: 'Owner', role: 'owner',
        projects: [], disabled: false, mustChangePassword: false,
      },
    });

    http.get('/api/tasks').subscribe({ error: () => undefined });
    requests.expectOne('/api/tasks').flush(
      { error: 'authentication-required' },
      { status: 401, statusText: 'Unauthorized' },
    );

    expect(auth.status()?.authenticated).toBe(false);
    expect(auth.studioAllowed()).toBe(false);
  });

  it('reports a late 401 to the caller without expiring a newer sign-in', () => {
    const { http, requests, auth } = configure();
    auth.status.set({ profile: 'networked', bootstrapRequired: false, authenticated: true });
    let refused = false;
    http.get('/api/tasks').subscribe({ error: () => { refused = true; } });
    auth.expireNetworkedSession();
    TestBed.inject(AuthService).login('owner', 'fixture').subscribe();
    requests.expectOne('/api/v1/studio/auth/login')
      .flush({ profile: 'networked', bootstrapRequired: false, authenticated: true });
    const signedIn = auth.status();
    expect(signedIn?.authenticated).toBe(true);
    requests.expectOne('/api/tasks').flush({}, { status: 401, statusText: 'Unauthorized' });

    expect(refused).toBe(true);
    expect(auth.status()).toBe(signedIn);
    requests.verify();
  });

  it('still expires the same session if its binding projection changed during the read', () => {
    const { http, requests, auth } = configure();
    auth.status.set({ profile: 'networked', bootstrapRequired: false, authenticated: true });
    http.get('/api/tasks').subscribe({ error: () => undefined });
    TestBed.inject(AuthService).refreshAccessStatus().subscribe();
    requests.expectOne('/api/auth/status')
      .flush({ profile: 'networked', bootstrapRequired: false, authenticated: true });
    requests.expectOne('/api/tasks').flush({}, { status: 401, statusText: 'Unauthorized' });
    expect(auth.status()?.authenticated).toBe(false);
    requests.verify();
  });

  it('only expires a standalone session on a refusal from its own authority', () => {
    const { http, requests, auth } = configure();
    auth.status.set({ profile: 'networked', standaloneTaskServer: true, authenticated: true, bootstrapRequired: false });
    for (const url of ['/api/auth/iam/operator-agents', '/api/v1/projects']) {
      http.get(url).subscribe({ error: () => undefined });
      requests.expectOne(url).flush({}, { status: 401, statusText: 'Unauthorized' });
      expect(auth.studioAllowed()).toBe(!url.startsWith('/api/v1/'));
    }
  });

  it.each([
    ['/api/auth/step-up', { error: 'invalid-second-factor' }],
    ['/api/v1/studio/auth/step-up', { code: 'totp-already-used' }],
  ])('keeps the session when %s rejects the factor', (url, body) => {
    const { http, requests, auth } = configure();
    auth.status.set({ profile: 'networked', bootstrapRequired: false, authenticated: true });
    http.post(String(url), {}).subscribe({ error: () => undefined });
    requests.expectOne(String(url)).flush(body, { status: 401, statusText: 'Unauthorized' });
    expect(auth.status()?.authenticated).toBe(true);
  });

  it('does not reinterpret a local-profile 401 as a server-session expiry', () => {
    const { http, requests, auth } = configure();
    auth.status.set({ profile: 'local', bootstrapRequired: false, authenticated: false });

    http.get('/api/tasks').subscribe({ error: () => undefined });
    requests.expectOne('/api/tasks').flush({}, { status: 401, statusText: 'Unauthorized' });

    expect(auth.status()?.profile).toBe('local');
    expect(auth.studioAllowed()).toBe(true);
  });

  it('keeps first-owner bootstrap open after a rejected installer code', () => {
    const { http, requests, auth } = configure();
    auth.status.set({
      profile: 'networked', bootstrapRequired: true,
      bootstrapCodeRequired: true, authenticated: false,
    });

    http.post('/api/v1/studio/auth/bootstrap', { bootstrapCode: 'wrong' })
      .subscribe({ error: () => undefined });
    requests.expectOne('/api/v1/studio/auth/bootstrap').flush(
      { error: 'owner-bootstrap-code-invalid' },
      { status: 401, statusText: 'Unauthorized' },
    );

    expect(auth.status()?.bootstrapRequired).toBe(true);
    expect(auth.status()?.bootstrapCodeRequired).toBe(true);
  });

  it('keeps owner setup open after anonymous startup resources return 401', () => {
    const { http, requests, auth } = configure();
    auth.status.set({ profile: 'networked', bootstrapRequired: true,
      bootstrapCodeRequired: true, authenticated: false });

    for (const resource of ['/api/environment', '/api/v1/management/remote-hosts']) {
      http.get(resource).subscribe({ error: () => undefined });
      requests.expectOne(resource).flush(
        { error: 'authentication-required' }, { status: 401, statusText: 'Unauthorized' });
      expect(auth.status()).toMatchObject({
        profile: 'networked', bootstrapRequired: true,
        bootstrapCodeRequired: true, authenticated: false,
      });
    }
  });

  it('does not let a stale signed-in request overwrite a newer owner setup status', () => {
    const { http, requests, auth } = configure();
    auth.status.set({ profile: 'networked', bootstrapRequired: false, authenticated: true });

    http.get('/api/tasks').subscribe({ error: () => undefined });
    auth.status.set({ profile: 'networked', bootstrapRequired: true,
      bootstrapCodeRequired: true, authenticated: false });
    requests.expectOne('/api/tasks').flush({}, { status: 401, statusText: 'Unauthorized' });

    expect(auth.status()).toMatchObject({
      profile: 'networked', bootstrapRequired: true,
      bootstrapCodeRequired: true, authenticated: false,
    });
  });

  it('keeps a signed-in owner in Studio after a rejected second factor', () => {
    const { http, requests, auth } = configure();
    auth.status.set({ profile: 'networked', bootstrapRequired: false, authenticated: true });
    const path = '/api/v1/studio/auth/step-up';
    http.post(path, { code: '123456' }).subscribe({ error: () => undefined });
    requests.expectOne(path).flush(
      { code: 'invalid-second-factor' }, { status: 401, statusText: 'Unauthorized' });
    expect(auth.status()?.authenticated).toBe(true);
  });

  it('keeps the monolith login open after incorrect credentials', () => {
    const { http, requests, auth } = configure();
    auth.status.set({ profile: 'networked', bootstrapRequired: false, authenticated: false });
    const before = auth.status();
    http.post('/api/auth/login', { username: 'owner', password: 'wrong' })
      .subscribe({ error: () => undefined });
    requests.expectOne('/api/auth/login').flush(
      { error: 'invalid-credentials' }, { status: 401, statusText: 'Unauthorized' });
    expect(auth.status()).toBe(before);
  });
});
