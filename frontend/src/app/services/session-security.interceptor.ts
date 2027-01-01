import { inject } from '@angular/core';
import { HttpErrorResponse, HttpInterceptorFn } from '@angular/common/http';
import { catchError, throwError } from 'rxjs';
import { needsStepUp, rememberRefusedRequest, stepUpErrorCode } from './step-up-error';
import { AuthSessionState } from './auth.service';
import { readCsrfCookie } from './csrf-cookie';

const SAFE_METHODS = new Set(['GET', 'HEAD', 'OPTIONS']);

/** Adds the per-session CSRF proof to same-origin mutations. Passwords and session credentials never enter browser storage. */
export const sessionSecurityInterceptor: HttpInterceptorFn = (req, next) => {
  const auth = inject(AuthSessionState);
  if (!req.url.startsWith('/api/')) return next(req);
  // A refusal belongs to the session that sent the request.
  const signInRevision = auth.signInRevision;
  const csrf = readCsrfCookie();
  const secured = SAFE_METHODS.has(req.method.toUpperCase())
    ? req.clone({ withCredentials: true })
    : req.clone({
      withCredentials: true,
      setHeaders: csrf ? { 'X-CSRF-Token': csrf } : {},
    });
  return next(secured).pipe(catchError((error: unknown) => {
    const code = stepUpErrorCode(error);
    if (code === 'confirming-device-required') {
      auth.waitingForDevice.set(true);
      auth.stepUpHolder.set(null);
    } else if (error instanceof HttpErrorResponse && needsStepUp(error)) {
      rememberRefusedRequest(error, req);
      // A confirmation for another action stays valid for its own.
      if (code === 'step-up-required') auth.stepUpHolder.set(null);
    } else if (error instanceof HttpErrorResponse
        && error.status === 401
        && auth.signInRevision === signInRevision
        && (!auth.status()?.standaloneTaskServer || req.url.startsWith('/api/v1/'))
        && !(req.url.endsWith('/auth/step-up') && ['totp-already-used', 'invalid-second-factor', 'second-factor-required',
          'invalid-passkey', 'passkey-challenge-expired'].includes(code ?? ''))
        && !req.url.endsWith('/api/v1/studio/auth/login')
        && !req.url.endsWith('/api/v1/studio/auth/bootstrap')
        && !req.url.endsWith('/api/auth/login')
        && !req.url.endsWith('/api/auth/bootstrap')) {
      auth.expireNetworkedSession();
    }
    return throwError(() => error);
  }));
};
