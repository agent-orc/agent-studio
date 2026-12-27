import { DestroyRef, Injectable, computed, effect, inject, signal, untracked, type Signal } from '@angular/core';
import { AuthService } from '../../../services/auth.service';
import { ServerConnectionService } from '../../../services/server-connection.service';
import { stateLine, type MobilePageState } from '../models/state-line';

const FIRST_PROBE_MS = 1000;
const SLOWEST_PROBE_MS = 30_000;
/** A connection that broke again within this time is asked for less often. */
const CALM_MS = 60_000;

/**
 * Whether the phone reaches the server (AGT-5399). While it does not, the
 * service asks who is signed in until the server answers; the answer also
 * confirms or ends a session that was restored from this device. Then
 * `returns` counts up and the open page reads its data again.
 */
@Injectable({ providedIn: 'root' })
export class MobileConnectionService {
  private readonly auth = inject(AuthService);
  private readonly server = inject(ServerConnectionService);
  private readonly page = signal<Signal<MobilePageState> | null>(null);
  private readonly returnCount = signal(0);
  private timer: ReturnType<typeof setTimeout> | undefined;
  private asking = false;
  private delay = FIRST_PROBE_MS;
  private returnedAt = 0;

  readonly offline = this.server.lost.asReadonly();
  readonly returns = this.returnCount.asReadonly();
  /** The quiet line at the top, or null when the page shows the current state. */
  readonly line = computed(() => stateLine(this.offline(), this.page()?.() ?? null, new Date()));

  constructor() {
    const onOffline = () => this.server.lost.set(true);
    const onNow = () => { if (this.offline() && document.visibilityState === 'visible') this.probe(); };
    window.addEventListener('offline', onOffline);
    window.addEventListener('online', onNow);
    document.addEventListener('visibilitychange', onNow);
    inject(DestroyRef).onDestroy(() => {
      clearTimeout(this.timer);
      window.removeEventListener('offline', onOffline);
      window.removeEventListener('online', onNow);
      document.removeEventListener('visibilitychange', onNow);
    });
    effect(() => {
      if (!this.offline()) return;
      untracked(() => {
        if (Date.now() - this.returnedAt > CALM_MS) this.delay = FIRST_PROBE_MS;
        this.plan();
      });
    });
  }

  /** The page component whose data the line describes; call it in its constructor. */
  describe(state: Signal<MobilePageState>): void {
    this.page.set(state);
    inject(DestroyRef).onDestroy(() => this.page.update(current => current === state ? null : current));
  }

  /** Runs `read` every time the connection came back; call it in a constructor. */
  onReturn(read: () => void): void {
    const seen = untracked(this.returns);
    effect(() => {
      if (this.returns() > seen) untracked(read);
    });
  }

  private plan(): void {
    clearTimeout(this.timer);
    this.timer = setTimeout(() => this.probe(), this.delay);
    this.delay = Math.min(this.delay * 2, SLOWEST_PROBE_MS);
  }

  private probe(): void {
    if (this.asking) return;
    clearTimeout(this.timer);
    if (document.visibilityState === 'hidden') return;
    this.asking = true;
    this.auth.refreshAccessStatus().subscribe({
      next: () => {
        this.asking = false;
        this.returnedAt = Date.now();
        this.server.lost.set(false);
        this.returnCount.update(count => count + 1);
      },
      error: () => {
        this.asking = false;
        this.plan();
      },
    });
  }
}
