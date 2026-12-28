import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { MobileInstallService } from './mobile-install.service';

const VISITS = 'atp.studio.mobile.visits';

describe('MobileInstallService', () => {
  beforeEach(() => localStorage.removeItem(VISITS));
  afterEach(() => { localStorage.removeItem(VISITS); TestBed.resetTestingModule(); });

  function visit(): MobileInstallService {
    TestBed.resetTestingModule();
    const service = TestBed.inject(MobileInstallService);
    service.countVisit();
    service.countVisit();
    return service;
  }

  it('offers the home screen on the first five visits', () => {
    expect(Array.from({ length: 7 }, () => visit().offered())).toEqual([true, true, true, true, true, false, false]);
  });

  it('uses the prompt of the browser once and stops offering after the installation', async () => {
    const service = visit();
    expect(service.canPrompt()).toBe(false);
    const event = Object.assign(new Event('beforeinstallprompt', { cancelable: true }), {
      prompt: vi.fn(() => Promise.resolve()), userChoice: Promise.resolve({ outcome: 'accepted' as const }),
    });
    window.dispatchEvent(event);
    expect(event.defaultPrevented).toBe(true);
    expect(service.canPrompt()).toBe(true);
    await service.prompt();
    expect(event.prompt).toHaveBeenCalledOnce();
    expect(service.canPrompt()).toBe(false);
    expect(service.offered()).toBe(false);
  });
});
