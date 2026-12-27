import { Injectable, inject, signal } from '@angular/core';
import { StudioTabStateService } from '../core/navigation/studio-tab-state.service';
import { ShellAccessService } from './shell-access.service';
import { TaskReferenceNavigationService } from './task-reference-navigation.service';

/**
 * AGT-5389: leads from a waiting card to the pending release in Needs you. The
 * desk answers the request once its list is loaded.
 */
@Injectable({ providedIn: 'root' })
export class PendingReleaseNavigationService {
  private readonly access = inject(ShellAccessService);
  private readonly tabs = inject(StudioTabStateService);
  private readonly references = inject(TaskReferenceNavigationService);
  private readonly pending = signal<string | null>(null);

  /** The key of the finished card whose item the desk should open. */
  readonly requested = this.pending.asReadonly();

  /** A session without the operator shell has no Needs you, so the finished card opens instead. */
  open(key: string): void {
    if (!this.access.operator()) {
      this.references.openReferenceOrNotify(key);
      return;
    }
    this.pending.set(key);
    this.tabs.open({ kind: 'decision-desk', view: 'needs' });
  }

  /** Ends the request. Without an item, the finished card opens; its Relations tab holds the release. */
  answer(found: boolean): void {
    const key = this.pending();
    this.pending.set(null);
    if (key && !found) this.references.openReferenceOrNotify(key);
  }
}
