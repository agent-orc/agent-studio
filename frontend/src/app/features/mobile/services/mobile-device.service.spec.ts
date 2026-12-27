import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import {
  AuthSessionState, DECISION_DRAFTS_STORAGE_KEY, MOBILE_READING_STORAGE_KEY, STORAGE_PERSON_KEY, type AuthStatus,
} from '../../../services/auth.service';
import { FakeDeviceCopy } from './device-copy.fake';
import { DeviceCopyStore } from './device-copy.store';
import { MobileDeviceService } from './mobile-device.service';
import { MobileRouteService } from './mobile-route.service';

const signedIn = (id: string) => ({ profile: 'networked', bootstrapRequired: false, authenticated: true,
  user: { id, username: id, displayName: id, role: 'owner', projects: [], disabled: false, mustChangePassword: false } }) as AuthStatus;
const KEYS = [DECISION_DRAFTS_STORAGE_KEY, MOBILE_READING_STORAGE_KEY, STORAGE_PERSON_KEY];
const wipe = () => KEYS.forEach(key => localStorage.removeItem(key));

describe('MobileDeviceService', () => {
  let copy: FakeDeviceCopy;
  let session: AuthSessionState;
  const reload = vi.fn();

  beforeEach(() => { wipe(); copy = new FakeDeviceCopy(); reload.mockReset(); });
  afterEach(() => { TestBed.resetTestingModule(); wipe(); vi.restoreAllMocks(); });

  async function start(phone = true): Promise<void> {
    TestBed.configureTestingModule({ providers: [
      provideZonelessChangeDetection(), { provide: DeviceCopyStore, useValue: copy },
      { provide: MobileRouteService, useValue: { active: signal(phone) } },
    ] });
    session = TestBed.inject(AuthSessionState);
    vi.spyOn(MobileDeviceService.prototype as unknown as { reload(): void }, 'reload').mockImplementation(reload);
    TestBed.inject(MobileDeviceService);
    await settle();
  }
  const settle = async () => { TestBed.tick(); await new Promise(resolve => setTimeout(resolve)); TestBed.tick(); };
  const answer = async (status: AuthStatus | null) => { session.answered.set(true); session.status.set(status); await settle(); };

  it('starts the phone with the remembered session and claims the copy when the server confirms it', async () => {
    copy.remembered = signedIn('a');
    await start();
    expect(session.studioAllowed()).toBe(true);
    expect(session.confirmed()).toBe(false);
    expect(copy.calls).toEqual([]);
    await answer(signedIn('a'));
    expect(copy.calls).toEqual(['claim user:a']);
    expect(reload).not.toHaveBeenCalled();
  });

  it('deletes the copy when the server refuses the remembered session', async () => {
    copy.remembered = signedIn('a');
    await start();
    session.expireNetworkedSession();
    await settle();
    expect(copy.calls).toEqual(['clear']);
    expect(session.studioAllowed()).toBe(false);
  });

  it('starts the page anew when the server names another person than the remembered one', async () => {
    copy.remembered = signedIn('a');
    localStorage.setItem(STORAGE_PERSON_KEY, 'user:a');
    localStorage.setItem(MOBILE_READING_STORAGE_KEY, '{"x":1}');
    localStorage.setItem(DECISION_DRAFTS_STORAGE_KEY, '{"x":1}');
    await start();
    const gone = vi.fn();
    session.signedOut.subscribe(gone);
    await answer(signedIn('b'));
    expect(copy.calls).toEqual(['claim user:b']);
    expect(gone).toHaveBeenCalledOnce();
    expect(reload).toHaveBeenCalledOnce();
    expect(KEYS.map(key => localStorage.getItem(key))).toEqual([null, null, 'user:b']);
  });

  it('keeps reading marks for the same person after an expired session, and keeps no copy on the desktop', async () => {
    localStorage.setItem(STORAGE_PERSON_KEY, 'user:a');
    localStorage.setItem(MOBILE_READING_STORAGE_KEY, '{"x":1}');
    await start(false);
    await answer(signedIn('a'));
    session.expireNetworkedSession();
    await settle();
    await answer(signedIn('a'));
    expect(localStorage.getItem(MOBILE_READING_STORAGE_KEY)).toBe('{"x":1}');
    expect(copy.calls).toEqual(['clear']);
    await answer(signedIn('b'));
    expect(localStorage.getItem(MOBILE_READING_STORAGE_KEY)).toBeNull();
    expect(copy.calls).toEqual(['clear', 'clear']);
  });
});
