import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ScreenLock } from './screen-lock';

class FakeLock extends EventTarget {
  readonly release = vi.fn(() => {
    this.dispatchEvent(new Event('release'));
    return Promise.resolve();
  });
}

describe('ScreenLock (AGT-5595)', () => {
  let locks: FakeLock[];
  let visibility: DocumentVisibilityState;
  const request = vi.fn();
  const settle = () => new Promise(resolve => setTimeout(resolve));
  const provide = (value: unknown) => Object.defineProperty(navigator, 'wakeLock', { configurable: true, value });
  const show = async (state: DocumentVisibilityState) => {
    visibility = state;
    // The browser drops the lock of a page that hides.
    if (state === 'hidden') locks.at(-1)?.release();
    document.dispatchEvent(new Event('visibilitychange'));
    await settle();
  };
  let screen: ScreenLock;

  beforeEach(() => {
    locks = [];
    visibility = 'visible';
    vi.spyOn(document, 'visibilityState', 'get').mockImplementation(() => visibility);
    request.mockReset().mockImplementation(() => {
      locks.push(new FakeLock());
      return Promise.resolve(locks.at(-1));
    });
    provide({ request });
    screen = new ScreenLock();
  });
  afterEach(() => {
    screen.release();
    vi.restoreAllMocks();
    Reflect.deleteProperty(navigator, 'wakeLock');
  });

  it('asks in the same call, once, and gives the lock back', async () => {
    screen.hold();
    expect(request, 'Safari needs the tap').toHaveBeenCalledExactlyOnceWith('screen');
    screen.hold();
    await settle();
    expect(screen.mayTurnOff()).toBe(false);
    screen.release();
    expect(locks[0].release).toHaveBeenCalledOnce();
    expect(screen.mayTurnOff()).toBe(false);
    await show('hidden');
    await show('visible');
    expect(request).toHaveBeenCalledOnce();
  });

  it('asks again when the page is visible again, and says nothing about the time between', async () => {
    screen.hold();
    await settle();
    await show('hidden');
    expect(screen.mayTurnOff()).toBe(false);
    expect(request).toHaveBeenCalledOnce();
    await show('visible');
    expect(request).toHaveBeenCalledTimes(2);
    expect(screen.mayTurnOff()).toBe(false);
  });

  it('tells when the API is missing, refuses, or drops the lock of a visible page', async () => {
    provide(undefined);
    screen.hold();
    await settle();
    expect(screen.mayTurnOff()).toBe(true);
    screen.release();
    expect(screen.mayTurnOff()).toBe(false);

    provide({ request });
    request.mockRejectedValueOnce(new DOMException('No.', 'NotAllowedError'));
    screen.hold();
    await settle();
    expect(screen.mayTurnOff()).toBe(true);
    await show('hidden');
    await show('visible');
    expect(screen.mayTurnOff(), 'the next try worked').toBe(false);
    locks.at(-1)!.release();
    expect(screen.mayTurnOff()).toBe(true);
  });

  it('gives a lock back that arrives after the end', async () => {
    screen.hold();
    screen.release();
    await settle();
    expect(locks[0].release).toHaveBeenCalledOnce();
    expect(screen.mayTurnOff()).toBe(false);
  });
});
