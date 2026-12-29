import { Injectable, signal } from '@angular/core';
import { firstValueFrom, type Observable } from 'rxjs';
import type { StepUpAction, StepUpTarget } from '../models/step-up.model';
import { refusedStepUp } from './step-up-error';

/**
 * Sends a request that may need a second factor (AGT-5465). The server decides
 * whether it does: a refusal opens `app-step-up-dialog` for exactly the refused
 * request, and the confirmed request is sent again unchanged. The caller's form
 * stays as it is, so closing the dialog loses no entry.
 */
@Injectable({ providedIn: 'root' })
export class StepUpRequestsService {
  /** The request that waits for a confirmation; the dialog shows it. */
  readonly target = signal<StepUpTarget | null>(null);
  private settle: ((confirmed: boolean) => void) | null = null;

  /** The answer, or null when the person closed the dialog. Other failures reject as usual. */
  async send<T>(request: Observable<T>, action: StepUpAction, sentence: string): Promise<{ readonly value: T } | null> {
    for (;;) {
      try {
        return { value: await firstValueFrom(request) };
      } catch (failure: unknown) {
        const target = refusedStepUp(failure, action, sentence);
        if (!target) throw failure;
        if (!await this.ask(target)) return null;
      }
    }
  }

  confirm(): void { this.finish(true); }

  cancel(): void { this.finish(false); }

  private ask(target: StepUpTarget): Promise<boolean> {
    this.cancel();
    return new Promise(resolve => {
      this.settle = resolve;
      this.target.set(target);
    });
  }

  private finish(confirmed: boolean): void {
    const settle = this.settle;
    this.settle = null;
    this.target.set(null);
    settle?.(confirmed);
  }
}
