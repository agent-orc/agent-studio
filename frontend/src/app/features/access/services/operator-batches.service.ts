import { STEP_UP_ACTIONS, sendConfirmed, type StepUpTarget } from '../../../models/step-up.model';
import { needsStepUp, stepUpMessage } from '../../../services/step-up-error';
import { HttpClient } from '@angular/common/http';
import { Injectable, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import type { OperatorBatch } from '../models/operator-batch.model';

const PATH = '/api/auth/iam/operator-batches';
@Injectable({ providedIn: 'root' })
export class OperatorBatchesService {
  private readonly http = inject(HttpClient);
  readonly batches = signal<OperatorBatch[]>([]);
  readonly busy = signal(false);
  readonly error = signal<string | null>(null);
  /** The decision that waits for a second factor of its own; a click-level batch never needs one. */
  readonly stepUp = signal<StepUpTarget | null>(null);

  async load(): Promise<void> {
    try {
      this.batches.set(await firstValueFrom(this.http.get<OperatorBatch[]>(PATH)));
    } catch {
      this.error.set('Operator batches could not be loaded.');
    }
  }

  /** One decision for the shown selection. The sentence names it when it needs a second factor. */
  target(id: string, selected: number[], approve: boolean, sentence: string): StepUpTarget {
    return { action: STEP_UP_ACTIONS.operatorBatchDecide, method: 'POST', url: `${PATH}/${encodeURIComponent(id)}/decide`, body: { selected, approve }, sentence };
  }

  async decide(decision: StepUpTarget): Promise<boolean> {
    this.busy.set(true);
    this.error.set(null);
    this.stepUp.set(null);
    try {
      await firstValueFrom(sendConfirmed<OperatorBatch>(this.http, decision));
      await this.load();
      return true;
    } catch (failure) {
      await this.load();
      this.stepUp.set(needsStepUp(failure) ? decision : null);
      if (!this.stepUp()) this.error.set(stepUpMessage(failure, 'The batch was not confirmed. Refresh the batch and retry.'));
      return false;
    } finally {
      this.busy.set(false);
    }
  }
}
