import { DestroyRef, Injectable, computed, inject, signal } from '@angular/core';
import { SwUpdate } from '@angular/service-worker';

/**
 * A new version of the app that is ready on this device (AGT-5399). Only the
 * person reloads, and the offer waits while an answer is open.
 */
@Injectable({ providedIn: 'root' })
export class MobileUpdateService {
  private readonly updates = inject(SwUpdate, { optional: true });
  private readonly ready = signal(false);
  private readonly answers = signal(0);
  readonly offered = computed(() => this.ready() && this.answers() === 0);

  constructor() {
    const updates = this.updates;
    if (!updates?.isEnabled) return;
    const ready = updates.versionUpdates.subscribe(event => { if (event.type === 'VERSION_READY') this.ready.set(true); });
    // The files of the running version are gone from the device; only a reload helps.
    const broken = updates.unrecoverable.subscribe(() => this.ready.set(true));
    // An installed app stays open for days, and the browser looks for a new version only at its start.
    const look = () => {
      if (document.visibilityState === 'visible') updates.checkForUpdate().catch(() => { /* Offline: the next return looks again. */ });
    };
    document.addEventListener('visibilitychange', look);
    inject(DestroyRef).onDestroy(() => {
      ready.unsubscribe();
      broken.unsubscribe();
      document.removeEventListener('visibilitychange', look);
    });
  }

  /** An answer is being given or sent; call the returned function when that has ended. */
  holdForAnswer(): () => void {
    let held = true;
    this.answers.update(count => count + 1);
    return () => {
      if (held) this.answers.update(count => count - 1);
      held = false;
    };
  }

  async reload(): Promise<void> {
    try { await this.updates?.activateUpdate(); } catch { /* The reload itself loads the newest version, too. */ }
    if (this.answers() === 0) window.location.reload();
  }
}
