import { signal } from '@angular/core';

/**
 * Keeps the screen on while a conversation runs, with the Screen Wake Lock API. The conversation never depends on
 * it: when the browser gives no lock, `mayTurnOff` tells the person. The system can ignore a lock without an error,
 * for example in a battery saver, and no page can see that.
 */
export class ScreenLock {
  /** The conversation runs and the browser gives no lock. */
  readonly mayTurnOff = signal(false);
  private held = false;
  private lock: WakeLockSentinel | null = null;
  /** Counts the requests, so a lock that arrives late is given back. */
  private request = 0;
  private readonly onVisible = () => {
    // The browser drops the lock of every hidden page.
    if (document.visibilityState === 'visible' && !this.lock) void this.ask();
  };

  /** Call it directly from a tap: Safari refuses the first request without one. */
  hold(): void {
    if (this.held) return;
    this.held = true;
    document.addEventListener('visibilitychange', this.onVisible);
    void this.ask();
  }

  release(): void {
    this.held = false;
    this.request++;
    document.removeEventListener('visibilitychange', this.onVisible);
    const lock = this.lock;
    this.lock = null;
    this.mayTurnOff.set(false);
    void lock?.release().catch(() => undefined);
  }

  private async ask(): Promise<void> {
    const request = ++this.request;
    try {
      // Without the API this throws, which counts as a refusal.
      const lock = await navigator.wakeLock.request('screen');
      if (request !== this.request) {
        void lock.release().catch(() => undefined);
        return;
      }
      this.lock = lock;
      this.mayTurnOff.set(false);
      lock.addEventListener('release', () => {
        if (this.lock !== lock) return;
        this.lock = null;
        // A hidden page gets a new lock when it is visible again.
        if (document.visibilityState === 'visible') this.mayTurnOff.set(true);
      });
    } catch {
      if (request === this.request) this.mayTurnOff.set(true);
    }
  }
}
