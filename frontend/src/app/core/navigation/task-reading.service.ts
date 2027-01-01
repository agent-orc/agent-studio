import { Injectable, signal } from '@angular/core';

const preference = 'studio.task.reading';

@Injectable({ providedIn: 'root' })
export class TaskReadingService {
  readonly active = signal(this.read());

  toggle(): void {
    this.active.update(value => !value);
    try {
      localStorage.setItem(preference, String(this.active()));
    } catch { /* Browser storage is optional. */ }
  }

  private read(): boolean {
    try {
      return localStorage.getItem(preference) === 'true';
    } catch {
      return false;
    }
  }
}
