import { HttpErrorResponse, type HttpRequest } from '@angular/common/http';
import type { StepUpAction, StepUpRequestContent, StepUpTarget } from '../models/step-up.model';

/** The content of each request refused for a missing confirmation, kept with its failure. */
const refusedRequests = new WeakMap<object, StepUpRequestContent>();

/** The monolith uses "error" and the standalone Task Server uses "code". */
export function stepUpErrorCode(failure: unknown): string | undefined {
  return failure instanceof HttpErrorResponse ? failure.error?.error ?? failure.error?.code : undefined;
}

/** True when the action needs a confirmation of its own: none is left, or the last one was given for something else. */
export function needsStepUp(failure: unknown): boolean {
  const code = stepUpErrorCode(failure);
  return code === 'step-up-required' || code === 'step-up-other-action';
}

/** Called by the session interceptor, which sees the request as it is sent. */
export function rememberRefusedRequest(failure: HttpErrorResponse, request: HttpRequest<unknown>): void {
  refusedRequests.set(failure, { method: request.method, url: request.urlWithParams, body: request.body });
}

/** What to confirm so the refused request can be sent again unchanged; null when the failure asks for no confirmation. */
export function refusedStepUp(failure: unknown, action: StepUpAction, sentence: string): StepUpTarget | null {
  const request = needsStepUp(failure) ? refusedRequests.get(failure as object) : undefined;
  return request ? { ...request, action, sentence } : null;
}

export function stepUpMessage(failure: unknown, fallback: string): string {
  switch (stepUpErrorCode(failure)) {
    case 'totp-already-used':
      return 'That authenticator code has already been used. Wait for the next code or enter an unused recovery code.';
    case 'invalid-second-factor':
      return 'The code is incorrect. Enter the current authenticator code or an unused recovery code.';
    case 'step-up-required':
      return 'This action needs a fresh verification. The previous verification may have expired or been used. Verify again, then retry the action.';
    case 'step-up-other-action':
      return 'Your verification was given for another action or for other content. Verify again for this action, then retry it.';
    case 'passkey-challenge-expired':
      return 'Passkey verification expired. Select Use passkey to start again.';
    case 'invalid-passkey':
      return `${failure instanceof HttpErrorResponse && failure.error?.message || 'Passkey verification failed.'} Use a registered passkey or enter a code.`;
  }
  if (failure instanceof HttpErrorResponse && typeof failure.error?.message === 'string') return failure.error.message;
  return fallback;
}
