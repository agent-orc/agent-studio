import { HttpClient, provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { STEP_UP_ACTIONS } from '../models/step-up.model';
import { sessionSecurityInterceptor } from './session-security.interceptor';
import { StepUpRequestsService } from './step-up-requests.service';

describe('StepUpRequestsService', () => {
  let service: StepUpRequestsService;
  let http: HttpTestingController;
  let client: HttpClient;
  const send = (body: object) => service.send(client.post('/api/thing', body), STEP_UP_ACTIONS.roleBindingAdd, 'You confirm: a thing.');
  const refuse = async (error = 'step-up-required') => {
    http.expectOne('/api/thing').flush({ error }, { status: 403, statusText: 'Forbidden' });
    await new Promise(resolve => setTimeout(resolve));
  };

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(),
      provideHttpClient(withInterceptors([sessionSecurityInterceptor])), provideHttpClientTesting()] });
    service = TestBed.inject(StepUpRequestsService);
    http = TestBed.inject(HttpTestingController);
    client = TestBed.inject(HttpClient);
  });
  afterEach(() => http.verify());

  it('asks nothing when the server accepts the request', async () => {
    const sent = send({ a: 1 });
    http.expectOne('/api/thing').flush(null);
    expect(await sent).toEqual({ value: null });
    expect(service.target()).toBeNull();
  });

  it('asks for exactly the refused request, and again when the confirmation lapsed', async () => {
    const sent = send({ a: 1 });
    await refuse();
    expect(service.target()).toEqual({ action: 'role-binding.add', sentence: 'You confirm: a thing.', method: 'POST', url: '/api/thing', body: { a: 1 } });
    service.confirm();
    await new Promise(resolve => setTimeout(resolve));
    await refuse('step-up-other-action');
    expect(service.target()).not.toBeNull();
    service.cancel();
    expect(await sent).toBeNull();
    expect(service.target()).toBeNull();
  });

  it('passes every other failure on', async () => {
    const sent = send({}).catch((failure: { status: number }) => failure.status);
    http.expectOne('/api/thing').flush({ error: 'permission-denied' }, { status: 403, statusText: 'Forbidden' });
    expect(await sent).toBe(403);
    expect(service.target()).toBeNull();
  });

  it('ends the first request when a second one asks', async () => {
    const first = send({ n: 1 });
    await refuse();
    const second = send({ n: 2 });
    await refuse();
    expect(await first).toBeNull();
    expect(service.target()?.body).toEqual({ n: 2 });
    service.cancel();
    expect(await second).toBeNull();
  });
});
