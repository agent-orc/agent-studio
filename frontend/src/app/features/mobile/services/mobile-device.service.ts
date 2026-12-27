import { Injectable, effect, inject, untracked } from '@angular/core';
import { AuthSessionState, STORAGE_PERSON_KEY, deletePersonalStorage, type AuthStatus } from '../../../services/auth.service';
import { DeviceCopyStore } from './device-copy.store';
import { MobileRouteService } from './mobile-route.service';
import { personOf } from './person';

function storedPerson(): string | null {
  try { return localStorage.getItem(STORAGE_PERSON_KEY); } catch { return null; }
}

/**
 * Ties what this device stores to the signed-in person (AGT-5399). The phone
 * view starts with the remembered session, so its pages show their copy before
 * the server answers. Signing out, a refused session and another person delete
 * the copy; this runs on the desktop too.
 */
@Injectable({ providedIn: 'root' })
export class MobileDeviceService {
  private readonly session = inject(AuthSessionState);
  private readonly copy = inject(DeviceCopyStore);
  private readonly route = inject(MobileRouteService);
  /** The person whose data this page shows. */
  private shown: string | null = null;

  constructor() {
    if (this.route.active()) {
      void this.copy.restore().then(status => {
        if (!status) return;
        this.session.restore(status);
        if (this.session.status() === status) this.shown = personOf(status);
      });
    }
    effect(() => {
      const status = this.session.status();
      const confirmed = this.session.confirmed();
      const answered = this.session.answered();
      const phone = this.route.active();
      untracked(() => {
        if (confirmed) void this.settle(status!, phone);
        else if (answered && status === null) void this.copy.clear();
      });
    });
  }

  private async settle(status: AuthStatus, phone: boolean): Promise<void> {
    const person = personOf(status);
    const before = this.shown;
    this.shown = person;
    if (person === null) {
      await this.copy.clear();
      return;
    }
    const owner = storedPerson();
    if (owner !== null && owner !== person) {
      deletePersonalStorage();
      this.session.signedOut.next();
    }
    if (owner !== person) try { localStorage.setItem(STORAGE_PERSON_KEY, person); } catch { /* Storage blocked: nothing is kept. */ }
    const changed = before !== null && before !== person;
    // The desktop keeps no copy; it only deletes one that belongs to somebody else.
    // No step may wait before this one: a sign-out meanwhile must come after the claim.
    if (phone && this.session.studioAllowed()) await this.copy.claim(person, status);
    else if (owner !== null && owner !== person) await this.copy.clear();
    // The open pages still hold the answers of the person before.
    if (changed) this.reload();
  }

  protected reload(): void {
    window.location.reload();
  }
}
