import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting, type TestRequest } from '@angular/common/http/testing';
import { AuthSessionState, MOBILE_MESSAGES_STORAGE_KEY, type AuthStatus } from '../../../services/auth.service';
import { PushSubscriptionService } from '../../../services/push-subscription.service';
import { MobileMessagesService } from './mobile-messages.service';

const PUSH = '/api/operator/push';
const CURRENT = `${PUSH}/devices/current`;
const QUIET = { from: '22:00', to: '07:00', enabled: true };
const person = (id: string): AuthStatus => ({
  profile: 'networked', bootstrapRequired: false, authenticated: true,
  user: { id, username: id, displayName: id, role: 'owner', projects: [], disabled: false, mustChangePassword: false },
});
const device = (patch = {}) => ({ id: 'd1', current: true, mode: 'question', quietTime: QUIET, ...patch });

/** The browser: one subscription and what the person answers when asked. */
class FakePush {
  readonly supported = true;
  endpoint: string | null = null;
  refuses = false;
  readonly current = vi.fn(async () => this.endpoint ? this.subscription(this.endpoint) : null);
  readonly subscribe = vi.fn(async () => {
    if (this.refuses) throw new Error('refused');
    this.endpoint ??= 'https://push.example/new';
    return this.subscription(this.endpoint);
  });
  readonly end = vi.fn(async () => { this.endpoint = null; });
  private subscription(endpoint: string): PushSubscription {
    return { endpoint, options: {}, toJSON: () => ({ endpoint, keys: { p256dh: 'p', auth: 'a' } }) } as unknown as PushSubscription;
  }
}

describe('MobileMessagesService', () => {
  let http: HttpTestingController;
  let push: FakePush;
  let messages: MobileMessagesService;

  beforeEach(() => {
    localStorage.removeItem(MOBILE_MESSAGES_STORAGE_KEY);
    vi.stubGlobal('isSecureContext', true);
    vi.stubGlobal('Notification', { permission: 'granted' });
    push = new FakePush();
    TestBed.configureTestingModule({ providers: [
      provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), { provide: PushSubscriptionService, useValue: push },
    ] });
    http = TestBed.inject(HttpTestingController);
  });
  afterEach(() => {
    TestBed.resetTestingModule();
    vi.unstubAllGlobals();
    localStorage.removeItem(MOBILE_MESSAGES_STORAGE_KEY);
  });

  const request = (method: string, url: string): Promise<TestRequest> => vi.waitFor(() => http.expectOne({ method, url }));
  const kept = () => JSON.parse(localStorage.getItem(MOBILE_MESSAGES_STORAGE_KEY) ?? 'null') as { endpoint: string; mode: string } | null;
  function keep(who: string, endpoint: string, mode = 'number'): void {
    localStorage.setItem(MOBILE_MESSAGES_STORAGE_KEY, JSON.stringify({ person: `user:${who}`, endpoint, mode, quietTime: QUIET }));
  }

  async function start(devices: object[], who = 'anna'): Promise<void> {
    messages = TestBed.inject(MobileMessagesService);
    TestBed.inject(AuthSessionState).status.set(person(who));
    TestBed.tick();
    (await request('GET', PUSH)).flush({ publicKey: 'key', devices });
  }

  async function startOn(): Promise<void> {
    push.endpoint = 'https://push.example/one';
    keep('anna', push.endpoint, 'question');
    await start([device()]);
    await vi.waitFor(() => expect(messages.state()).toBe('on'));
  }

  it('asks nobody and registers nothing at a start without messages', async () => {
    await start([]);
    await vi.waitFor(() => expect(messages.state()).toBe('off'));
    expect(push.subscribe).not.toHaveBeenCalled();
    http.verify();
  });

  it('switches on with the agreed settings', async () => {
    await start([]);
    await vi.waitFor(() => expect(messages.state()).toBe('off'));
    void messages.switchOn();
    expect(push.subscribe, 'called in the tap itself').toHaveBeenCalledWith('key');
    const put = await request('PUT', CURRENT);
    expect(put.request.body).toEqual({
      endpoint: 'https://push.example/new', p256dh: 'p', auth: 'a', name: 'Browser',
      timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone, mode: 'question', quietTime: QUIET,
    });
    put.flush(device());
    await vi.waitFor(() => expect(messages.state()).toBe('on'));
    expect(kept()?.endpoint).toBe('https://push.example/new');
  });

  it('ends the subscription when the server refuses the phone, and tries again', async () => {
    await start([]);
    await vi.waitFor(() => expect(messages.state()).toBe('off'));
    void messages.switchOn();
    (await request('PUT', CURRENT)).flush({ error: 'push-device-limit' }, { status: 409, statusText: 'Conflict' });
    await vi.waitFor(() => expect(messages.failure()?.message).toBe('That did not work.'));
    expect(push.endpoint).toBeNull();
    expect(messages.state()).toBe('off');
    messages.failure()!.retry();
    (await request('PUT', CURRENT)).flush(device());
    await vi.waitFor(() => expect(messages.state()).toBe('on'));
    expect(messages.failure()).toBeNull();
  });

  it('registers again once, with the kept settings, when the server lost the phone', async () => {
    push.endpoint = 'https://push.example/one';
    keep('anna', push.endpoint);
    await start([]);
    const put = await request('PUT', CURRENT);
    expect(put.request.body).toMatchObject({ endpoint: 'https://push.example/one', mode: 'number' });
    put.flush(device({ mode: 'number' }));
    await vi.waitFor(() => expect(messages.state()).toBe('on'));
    http.verify();
  });

  it('sends a renewed endpoint and keeps the settings of the server', async () => {
    push.endpoint = 'https://push.example/two';
    keep('anna', 'https://push.example/one', 'question');
    await start([device({ mode: 'number' })]);
    const put = await request('PUT', CURRENT);
    expect(put.request.body).toMatchObject({ endpoint: 'https://push.example/two', mode: 'number' });
    put.flush(device({ mode: 'number' }));
    await vi.waitFor(() => expect(messages.state()).toBe('on'));
    expect(kept()?.endpoint).toBe('https://push.example/two');
  });

  it('removes the phone when the browser has no subscription', async () => {
    keep('anna', 'https://push.example/one');
    await start([device()]);
    (await request('DELETE', `${PUSH}/devices/d1`)).flush(null, { status: 204, statusText: 'No Content' });
    await vi.waitFor(() => expect(messages.state()).toBe('off'));
    expect(kept()).toBeNull();
  });

  it('does not switch messages on for another person who signs in later', async () => {
    push.endpoint = 'https://push.example/one';
    keep('anna', push.endpoint);
    await start([], 'ben');
    await vi.waitFor(() => expect(messages.state()).toBe('off'));
    expect(push.end).toHaveBeenCalledOnce();
    expect(kept()).toBeNull();
    http.verify();
  });

  it('returns to the confirmed settings when a change fails', async () => {
    await startOn();
    void messages.change({ mode: 'number' });
    expect(messages.device()?.mode).toBe('number');
    (await request('PUT', CURRENT)).flush(null, { status: 500, statusText: 'Error' });
    await vi.waitFor(() => expect(messages.failure()).not.toBeNull());
    expect(messages.device()?.mode).toBe('question');
  });

  it('sends two quick changes in order and does not show the answer of the first one', async () => {
    await startOn();
    void messages.change({ mode: 'number' });
    void messages.change({ quietTime: { ...QUIET, from: '21:00' } });
    (await request('PUT', CURRENT)).flush(device({ mode: 'number' }));
    const second = await request('PUT', CURRENT);
    expect(messages.device()?.quietTime.from).toBe('21:00');
    expect(second.request.body).toMatchObject({ mode: 'number', quietTime: { from: '21:00' } });
    second.flush(device({ mode: 'number', quietTime: { ...QUIET, from: '21:00' } }));
  });

  it('switches off in the browser even when the server does not answer', async () => {
    await startOn();
    void messages.switchOff();
    (await request('DELETE', `${PUSH}/devices/d1`)).flush(null, { status: 500, statusText: 'Error' });
    await vi.waitFor(() => expect(messages.busy()).toBe(false));
    expect(push.endpoint).toBeNull();
    expect(messages.state()).toBe('off');
    expect(messages.failure()).toBeNull();
  });

  it('says why a fourth test message in a minute is not sent', async () => {
    await startOn();
    void messages.test();
    (await request('POST', `${PUSH}/devices/d1/test`)).flush(null, { status: 429, statusText: 'Too Many Requests' });
    await vi.waitFor(() => expect(messages.failure()?.message).toContain('three test messages per minute'));
    expect(messages.tested()).toBe(false);
  });

  it('subscribes again with the kept settings after a sign-out that failed', async () => {
    await startOn();
    push.endpoint = null;
    void messages.restore();
    const put = await request('PUT', CURRENT);
    expect(put.request.body).toMatchObject({ endpoint: 'https://push.example/new', mode: 'question' });
    put.flush(device());
    (await request('GET', PUSH)).flush({ publicKey: 'key', devices: [device()] });
    await vi.waitFor(() => expect(messages.state()).toBe('on'));
  });

  it('is unavailable when the installation has switched push messages off', async () => {
    messages = TestBed.inject(MobileMessagesService);
    TestBed.inject(AuthSessionState).status.set(person('anna'));
    TestBed.tick();
    (await request('GET', PUSH)).flush({ error: 'push-disabled' }, { status: 404, statusText: 'Not Found' });
    await vi.waitFor(() => expect(messages.state()).toBe('unavailable'));
  });
});
