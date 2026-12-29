import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { sendConfirmed, type StepUpRequestContent } from '../../../models/step-up.model';
import { stepUpMessage } from '../../../services/step-up-error';
import type { ConfirmationLevelChange, OperatorConfirmationLevelView } from '../models/confirmation-level.model';

const LEVELS = '/api/auth/iam/operator-confirmation-levels';

type LoadState = 'idle' | 'loading' | 'ready' | 'denied' | 'error';

/**
 * The Owner's confirmation levels (AGT-4748). One save sends every changed
 * level in one request, which spends one fresh second factor; a refused
 * change refuses the whole save, so nothing is half saved.
 */
@Injectable({ providedIn: 'root' })
export class ConfirmationLevelsService {
  private readonly http = inject(HttpClient);

  readonly levels = signal<readonly OperatorConfirmationLevelView[]>([]);
  readonly state = signal<LoadState>('idle');
  readonly error = signal<string | null>(null);
  readonly saving = signal(false);
  readonly saveError = signal<string | null>(null);

  async load(): Promise<void> {
    if (this.saving()) return;
    this.state.set('loading');
    this.error.set(null);
    try {
      this.levels.set(await firstValueFrom(this.http.get<OperatorConfirmationLevelView[]>(LEVELS)));
      this.state.set('ready');
    } catch (failure: unknown) {
      const status = failure instanceof HttpErrorResponse ? failure.status : 0;
      if (status === 401 || status === 403 || status === 404) {
        this.levels.set([]);
        this.state.set('denied');
        return;
      }
      this.error.set(stepUpMessage(failure, 'Confirmation levels could not be loaded.'));
      this.state.set('error');
    }
  }

  /** One request for every change, so one confirmation covers exactly this list. */
  request(changes: readonly ConfirmationLevelChange[], note: string): StepUpRequestContent {
    return { method: 'PUT', url: LEVELS, body: note ? { changes, note } : { changes } };
  }

  /** Saves the changes with the fresh second factor the caller verified; true when every change was saved. */
  async save(changes: readonly ConfirmationLevelChange[], note: string): Promise<boolean> {
    if (this.saving() || changes.length === 0) return false;
    this.saving.set(true);
    this.saveError.set(null);
    try {
      const saved = await firstValueFrom(sendConfirmed<OperatorConfirmationLevelView[]>(this.http, this.request(changes, note)));
      const byOperation = new Map(saved.map(view => [view.operation, view]));
      this.levels.update(levels => levels.map(view => byOperation.get(view.operation) ?? view));
      return true;
    } catch (failure: unknown) {
      this.saveError.set(`Nothing was saved. ${stepUpMessage(failure, 'Studio could not save the levels.')}`);
      return false;
    } finally {
      this.saving.set(false);
    }
  }
}
