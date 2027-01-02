import { Injectable, signal } from '@angular/core';

/** How the phone shows the five stages of a project. */
export type LoopView = 'ring' | 'line';

/** A setting of this device, like the theme; it stays after a sign-out. */
const LOOP_VIEW_KEY = 'atp.studio.mobile.stages';

function stored(): LoopView {
  try { return localStorage.getItem(LOOP_VIEW_KEY) === 'line' ? 'line' : 'ring'; } catch { return 'ring'; }
}

/** The choice between the ring and the line with the five names (AGT-5590). */
@Injectable({ providedIn: 'root' })
export class LoopViewService {
  private readonly state = signal<LoopView>(stored());
  readonly view = this.state.asReadonly();

  set(view: LoopView): void {
    this.state.set(view);
    try { localStorage.setItem(LOOP_VIEW_KEY, view); } catch { /* Storage blocked: the choice lasts until the next page load. */ }
  }
}
