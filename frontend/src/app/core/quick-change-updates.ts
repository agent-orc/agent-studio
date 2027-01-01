import { Injectable, signal } from '@angular/core';

/** A refresh hint shared by the shell connection and the two deploy views. */
@Injectable({ providedIn: 'root' })
export class QuickChangeUpdates {
  readonly revision = signal(0);
  readonly connected = signal(false);

  refresh(): void {
    this.revision.update(value => value + 1);
  }
}
