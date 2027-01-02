import { DestroyRef, Injectable, effect, inject, signal } from '@angular/core';
import type { MobilePageId } from '../models/mobile-route';

/** Not every browser has a number on the app icon. */
interface BadgeNavigator {
  setAppBadge?(count: number): Promise<void>;
  clearAppBadge?(): Promise<void>;
}

function showOnAppIcon(count: number): void {
  const app = navigator as BadgeNavigator;
  const shown = count > 0 ? app.setAppBadge?.(count) : app.clearAppBadge?.();
  shown?.catch(() => { /* The device shows no number, for example without a permission. */ });
}

/**
 * The counts the navigation bar shows on its tabs, for example the open
 * questions on Decide. A page sets its own count; zero or null hides it. The
 * app icon shows the count of Decide while the phone view runs (AGT-5447).
 */
@Injectable({ providedIn: 'root' })
export class MobileBadgesService {
  private readonly state = signal<Partial<Record<MobilePageId, number>>>({});
  readonly counts = this.state.asReadonly();

  constructor() {
    effect(() => showOnAppIcon(this.counts().decide ?? 0));
    inject(DestroyRef).onDestroy(() => showOnAppIcon(0));
  }

  set(page: MobilePageId, count: number | null): void {
    this.state.update(counts => ({ ...counts, [page]: count && count > 0 ? count : undefined }));
  }
}
