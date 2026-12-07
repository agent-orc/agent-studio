import { Injectable, signal } from '@angular/core';

/** How long a Dossier view may still answer a request once its document loads. */
export const DOSSIER_ANCHOR_HOLD_MS = 15_000;

export interface DossierAnchorRequest {
  readonly projectName: string;
  readonly workbenchId: string;
  readonly anchor: string;
  readonly until: number;
}

/**
 * AGT-4756: a link to a Dossier decision or slice opens the Dossier view and
 * asks it to scroll to one anchor. The Dossier document lives in a sandboxed
 * frame, so the view answers once the frame reports that the anchor exists.
 */
@Injectable({ providedIn: 'root' })
export class DossierAnchorRequestService {
  private readonly pending = signal<DossierAnchorRequest | null>(null);
  readonly request = this.pending.asReadonly();

  ask(projectName: string, workbenchId: string, anchor: string): void {
    this.pending.set({ projectName, workbenchId, anchor, until: Date.now() + DOSSIER_ANCHOR_HOLD_MS });
  }

  /** The open request for this Dossier, if any and not expired. */
  wanted(projectName: string, workbenchId: string): string | null {
    const request = this.pending();
    if (!request || Date.now() > request.until) return null;
    return request.projectName === projectName && request.workbenchId === workbenchId ? request.anchor : null;
  }

  clear(): void {
    if (this.pending()) this.pending.set(null);
  }
}
