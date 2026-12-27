import { Injectable, signal } from '@angular/core';
import type { MobilePageId } from '../models/mobile-route';

/**
 * The counts the navigation bar shows on its tabs, for example the open
 * questions on Decide. A page sets its own count; zero or null hides it.
 */
@Injectable({ providedIn: 'root' })
export class MobileBadgesService {
  private readonly state = signal<Partial<Record<MobilePageId, number>>>({});
  readonly counts = this.state.asReadonly();

  set(page: MobilePageId, count: number | null): void {
    this.state.update(counts => ({ ...counts, [page]: count && count > 0 ? count : undefined }));
  }
}
