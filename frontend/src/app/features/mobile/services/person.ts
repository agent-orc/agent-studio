import { effect, inject, untracked } from '@angular/core';
import { AuthSessionState, type AuthStatus } from '../../../services/auth.service';

/** Who may own what this device stores. Null for a refused session and for the public demo, which has no person. */
export function personOf(status: AuthStatus | null): string | null {
  if (status?.profile === 'local') return 'local';
  return status?.profile === 'networked' && status.authenticated && status.user ? `user:${status.user.id}` : null;
}

/** For a store that outlives the phone view: `forget` runs when its person signed out or another one came. Call it in a constructor. */
export function onPersonGone(forget: () => void): void {
  const session = inject(AuthSessionState);
  let person = personOf(untracked(session.status));
  effect(() => {
    const next = personOf(session.status());
    untracked(() => { if (person !== null && next !== person) forget(); });
    person = next;
  });
}
