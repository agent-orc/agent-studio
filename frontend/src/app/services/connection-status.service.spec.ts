import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { AuthSessionState, type AuthUser } from './auth.service';
import { ConnectionStatusService } from './connection-status.service';
import { JobsHubClient } from './jobs-hub-client.service';

describe('ConnectionStatusService', () => {
  const user = (role: AuthUser['role'], projects: string[]): AuthUser => ({
    id: 'usr-1', username: 'dana', displayName: 'Dana', role, projects, disabled: false, mustChangePassword: false,
  });

  const started = signal(true);

  beforeEach(() => {
    started.set(true);
    vi.useFakeTimers();
    TestBed.configureTestingModule({ providers: [
      provideZonelessChangeDetection(),
      { provide: JobsHubClient, useValue: { connected: signal(false), started } },
    ] });
  });
  afterEach(() => vi.useRealTimers());

  function offlineAfterGraceFor(account: AuthUser): boolean {
    TestBed.inject(AuthSessionState).status.set({ profile: 'networked', bootstrapRequired: false, authenticated: true, user: account });
    const status = TestBed.inject(ConnectionStatusService);
    TestBed.tick();
    vi.advanceTimersByTime(5_000);
    return status.offline();
  }

  it('declares a refused socket offline for an account with a project', () => {
    expect(offlineAfterGraceFor(user('contributor', ['PROJ-1']))).toBe(true);
  });

  it('does not take a connection nobody started for an outage, as in the phone view (AGT-5396)', () => {
    started.set(false);
    expect(offlineAfterGraceFor(user('contributor', ['PROJ-1']))).toBe(false);
    const status = TestBed.inject(ConnectionStatusService);

    // The desktop starts it, loses it, and leaves for the phone view again.
    started.set(true);
    TestBed.tick();
    vi.advanceTimersByTime(5_000);
    expect(status.offline()).toBe(true);
    started.set(false);
    TestBed.tick();
    expect(status.offline()).toBe(false);
  });

  it('does not report an outage to an account without a project (AGT-3668)', () => {
    expect(offlineAfterGraceFor(user('viewer', []))).toBe(false);
  });

  it('knows no outage while no socket was started, as in the phone view (AGT-5395)', () => {
    started.set(false);
    expect(offlineAfterGraceFor(user('owner', []))).toBe(false);
    // The desktop reported an outage, then the person opened the phone view.
    started.set(true);
    TestBed.tick();
    vi.advanceTimersByTime(5_000);
    expect(TestBed.inject(ConnectionStatusService).offline()).toBe(true);
    started.set(false);
    TestBed.tick();
    expect(TestBed.inject(ConnectionStatusService).offline()).toBe(false);
  });
});
