import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import type { Observable } from 'rxjs';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { NotificationService } from '@studio/ui/services/notification.service';
import type { TaskServerRunnerCapabilitySnapshot } from '../models/remote-host.model';
import { ProviderAuthStatusService } from './provider-auth-status.service';

describe('ProviderAuthStatusService', () => {
  let service: ProviderAuthStatusService;
  let notifications: NotificationService;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
      ],
    });
    service = TestBed.inject(ProviderAuthStatusService);
    notifications = TestBed.inject(NotificationService);
  });

  it('pins a device sign-in to the target runner and cancels only an active session', () => {
    const http = TestBed.inject(HttpTestingController);
    service.startDeviceLogin('host-a', 'codex', 'review-a').subscribe();
    expect(http.expectOne('/api/v1/management/device-logins').request.body)
      .toEqual({ hostId: 'host-a', provider: 'codex', targetRunnerId: 'review-a' });
    service.cancelActiveDeviceLogin({ handle: 'dlogin_done', sessionKey: 'key-done', state: 'completed' });
    service.cancelActiveDeviceLogin(null);
    service.cancelActiveDeviceLogin({ handle: 'dlogin_a', sessionKey: 'key-a', state: 'running' });
    const cancel = http.expectOne('/api/v1/management/device-logins/dlogin_a/cancel');
    expect(cancel.request.headers.get('X-Device-Login-Session')).toBe('key-a');
    http.verify();
  });

  it('sends the pasted authorization code with the initiating session key only', () => {
    const http = TestBed.inject(HttpTestingController);
    service.submitDeviceLoginCode('dlogin_a', 'key-a', 'pasted-code#state').subscribe();
    const submit = http.expectOne('/api/v1/management/device-logins/dlogin_a/code');
    expect(submit.request.method).toBe('POST');
    expect(submit.request.body).toEqual({ code: 'pasted-code#state' });
    expect(submit.request.headers.get('X-Device-Login-Session')).toBe('key-a');
    submit.flush(null);
    http.verify();
  });

  function expectSlowPoll(poll: Observable<unknown>, url: string, response: object, result: unknown): void {
    vi.useFakeTimers();
    const http = TestBed.inject(HttpTestingController);
    const verified = vi.fn();
    const subscription = poll.subscribe(verified);
    try {
      vi.advanceTimersByTime(0);
      const request = http.expectOne(url);
      vi.advanceTimersByTime(2_500);
      request.flush(response);
      expect(verified).toHaveBeenCalledWith(result);
      http.verify();
    } finally {
      subscription.unsubscribe();
      vi.useRealTimers();
    }
  }

  it('accepts a renewal receipt that takes longer than the polling interval', () => {
    expectSlowPoll(service.waitForRenewalCompletion('renewal-1'),
      '/api/v1/management/remote-hosts/provider-auth-renewals/renewal-1', { step: 'complete' }, 'complete');
  });

  it('accepts a fresh sign-in probe that takes longer than the polling interval', () => {
    expectSlowPoll(service.waitForFreshProbe('claude', ['host-berlin'], null),
      '/api/v1/management/remote-hosts', [snapshot('ready')],
      expect.objectContaining({ state: 'ok', runnerId: 'agent-runner-01' }));
  });

  it('notifies only when a previously OK provider becomes unavailable', () => {
    service.ingest([snapshot('ready')]);
    expect(notifications.notifications()).toHaveLength(0);

    service.ingest([snapshot('unavailable')]);

    expect(notifications.notifications()).toHaveLength(1);
    expect(notifications.notifications()[0].title).toBe('Claude sign-in required');
    expect(notifications.notifications()[0].message).toContain('changed from OK to unavailable');
    expect(notifications.notifications()[0].message).toContain('runner-berlin');
  });

  it('warns once when a known expiry enters the final fourteen days', () => {
    const expiresAt = new Date(Date.now() + 10 * 24 * 60 * 60_000).toISOString();

    service.ingest([snapshot('ready', expiresAt)]);
    service.ingest([snapshot('ready', expiresAt)]);

    expect(notifications.notifications()).toHaveLength(1);
    expect(notifications.notifications()[0].title).toBe('Claude authentication expires soon');
    expect(notifications.notifications()[0].message).toContain('expires in 10 days');
  });

  it('does not raise a sign-in alarm for retrying or limited states', () => {
    service.ingest([snapshot('ready', null, 'ok')]);
    service.ingest([snapshot('ready', null, 'transient-auth-error')]);
    service.ingest([snapshot('limited', null, 'rate-limited')]);

    expect(notifications.notifications()).toHaveLength(0);
  });
});

function snapshot(
  status: 'ready' | 'limited' | 'unavailable',
  expiresAt: string | null = null,
  signal: 'ok' | 'transient-auth-error' | 'rate-limited' | 'signed-out' = status === 'unavailable' ? 'signed-out' : 'ok',
): TaskServerRunnerCapabilitySnapshot {
  const now = new Date().toISOString();
  return {
    runnerId: 'agent-runner-01',
    name: 'runner-berlin',
    hostId: 'host-berlin',
    instanceId: 'coding-1',
    runnerVersion: '1.2.0',
    protocolVersion: 2,
    status: 'active',
    registeredAt: now,
    lastSeenAt: now,
    hostAdmission: { hostId: 'host-berlin', admissionState: 'open' },
    capabilities: [{
      key: 'cli-execution:claude', category: 'cli-execution', advertisedStatus: 'ready',
      healthState: 'healthy', advertisedAt: now,
      freshUntil: new Date(Date.now() + 120_000).toISOString(), isFresh: true,
      consecutiveFailures: 0, affectedClaims: [], recoveryHistory: [],
    }, {
      key: 'provider-auth:claude', category: 'provider-auth', advertisedStatus: status,
      healthState: 'healthy', advertisedAt: now,
      freshUntil: new Date(Date.now() + 120_000).toISOString(), isFresh: true,
      consecutiveFailures: status === 'unavailable' ? 2 : 0,
      detail: status === 'ready' ? 'Active session confirmed' : 'Not logged in',
      signal, expiresAt, affectedClaims: [], recoveryHistory: [],
    }],
  };
}
