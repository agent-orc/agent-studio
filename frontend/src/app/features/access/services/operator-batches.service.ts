import { stepUpMessage } from '../../../services/step-up-error';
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

  async load(): Promise<void> {
    try {
      this.batches.set(await firstValueFrom(this.http.get<OperatorBatch[]>(PATH)));
    } catch {
      this.error.set('Operator batches could not be loaded.');
    }
  }

  async decide(id: string, selected: number[], approve: boolean): Promise<boolean> {
    this.busy.set(true);
    this.error.set(null);
    try {
      await firstValueFrom(this.http.post<OperatorBatch>(`${PATH}/${encodeURIComponent(id)}/decide`, { selected, approve }));
      await this.load();
      return true;
    } catch (failure) {
      await this.load();
      this.error.set(stepUpMessage(failure, 'The batch was not confirmed. Refresh the batch and retry.'));
      return false;
    } finally {
      this.busy.set(false);
    }
  }
}
