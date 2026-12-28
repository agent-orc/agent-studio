import { sendConfirmed, type StepUpRequestContent } from '../../../models/step-up.model';
import { stepUpMessage } from '../../../services/step-up-error';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import type { TerminalSignInConfirmation, TerminalSignInLookup } from '../models/terminal-sign-in.model';

const SIGN_INS = '/api/auth/iam/operator-sign-ins';

export interface TerminalSignInChoice {
  code: string;
  operatorAgentId: string;
  classes: readonly string[];
  lifetimeHours: number;
}

/**
 * The Owner's side of a terminal sign-in (ES-3): look up an entered code,
 * confirm it after a fresh step-up, or deny it. The server counts wrong codes
 * and locks code entry after five within 15 minutes; its messages are shown
 * as they come.
 */
@Injectable({ providedIn: 'root' })
export class TerminalSignInService {
  private readonly http = inject(HttpClient);

  readonly lookup = signal<TerminalSignInLookup | null>(null);
  readonly confirmed = signal<TerminalSignInConfirmation | null>(null);
  readonly denied = signal(false);
  readonly busy = signal(false);
  readonly error = signal<string | null>(null);
  /** The server's refusal code, for example `signin-locked`. */
  readonly errorCode = signal<string | null>(null);

  reset(): void {
    this.lookup.set(null);
    this.confirmed.set(null);
    this.denied.set(false);
    this.error.set(null);
    this.errorCode.set(null);
  }

  async find(code: string): Promise<TerminalSignInLookup | null> {
    return this.run('The code could not be checked.', async () => {
      const found = await firstValueFrom(this.http.post<TerminalSignInLookup>(`${SIGN_INS}/lookup`, { code }));
      this.lookup.set(found);
      return found;
    }, () => this.lookup.set(null));
  }

  confirmRequest(choice: TerminalSignInChoice): StepUpRequestContent {
    return { method: 'POST', url: `${SIGN_INS}/confirm`, body: choice };
  }

  async confirm(choice: TerminalSignInChoice): Promise<TerminalSignInConfirmation | null> {
    return this.run('The sign-in was not confirmed.', async () => {
      const confirmed = await firstValueFrom(sendConfirmed<TerminalSignInConfirmation>(this.http, this.confirmRequest(choice)));
      this.confirmed.set(confirmed);
      return confirmed;
    });
  }

  async deny(code: string): Promise<boolean> {
    return (await this.run('The sign-in was not denied.', async () => {
      await firstValueFrom(this.http.post(`${SIGN_INS}/deny`, { code }));
      this.denied.set(true);
      return true;
    })) ?? false;
  }

  private async run<T>(fallback: string, action: () => Promise<T>, onError?: () => void): Promise<T | null> {
    this.busy.set(true);
    this.error.set(null);
    this.errorCode.set(null);
    try {
      return await action();
    } catch (failure: unknown) {
      const body = failure instanceof HttpErrorResponse ? failure.error as { error?: unknown; message?: unknown } | null : null;
      this.errorCode.set(typeof body?.error === 'string' ? body.error : null);
      this.error.set(stepUpMessage(failure, failure instanceof HttpErrorResponse && failure.status === 0 ? 'Studio is reconnecting; try again.' : fallback));
      onError?.();
      return null;
    } finally {
      this.busy.set(false);
    }
  }

}
