import { HttpErrorResponse, type HttpInterceptorFn } from '@angular/common/http';
import { Injectable, inject, signal } from '@angular/core';
import { tap } from 'rxjs';

/**
 * No server answered. Status 0 is a failed connection; the service worker
 * answers 504 in its place for a request it could not send.
 */
export function connectionLost(error: unknown): boolean {
  return error instanceof HttpErrorResponse && (error.status === 0 || error.status === 504);
}

/**
 * Whether the last requests reached the server. `ConnectionStatusService` says
 * the same for the live board connection, which the phone view does not start
 * (AGT-5399). A failed request sets `lost`; only `MobileConnectionService`
 * clears it, after the server answered its question who is signed in.
 */
@Injectable({ providedIn: 'root' })
export class ServerConnectionService {
  readonly lost = signal(typeof navigator !== 'undefined' && navigator.onLine === false);
}

/** Stands last in the chain, so an answer another interceptor made up does not count. */
export const serverConnectionInterceptor: HttpInterceptorFn = (request, next) => {
  if (!request.url.startsWith('/api/')) return next(request);
  const connection = inject(ServerConnectionService);
  return next(request).pipe(tap({ error: error => { if (connectionLost(error)) connection.lost.set(true); } }));
};
