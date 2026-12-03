import { HttpErrorResponse } from '@angular/common/http';

/** The monolith uses "error" and the standalone Task Server uses "code". */
export function stepUpErrorCode(failure: unknown): string | undefined {
  return failure instanceof HttpErrorResponse ? failure.error?.error ?? failure.error?.code : undefined;
}

export function stepUpMessage(failure: unknown, fallback: string): string {
  switch (stepUpErrorCode(failure)) {
    case 'totp-already-used':
      return 'That authenticator code has already been used. Wait for the next code or enter an unused recovery code.';
    case 'invalid-second-factor':
      return 'The code is incorrect. Enter the current authenticator code or an unused recovery code.';
    case 'step-up-required':
      return 'This action needs a fresh verification. The previous verification may have expired or been used. Verify again, then retry the action.';
    case 'passkey-challenge-expired':
      return 'Passkey verification expired. Select Use passkey to start again.';
    case 'invalid-passkey':
      return `${failure instanceof HttpErrorResponse && failure.error?.message || 'Passkey verification failed.'} Use a registered passkey or enter a code.`;
  }
  if (failure instanceof HttpErrorResponse && typeof failure.error?.message === 'string') return failure.error.message;
  return fallback;
}
