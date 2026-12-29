import { sendConfirmed, type StepUpRequestContent } from '../../../models/step-up.model';
import { stepUpMessage } from '../../../services/step-up-error';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, inject, signal } from '@angular/core';
import { firstValueFrom, type Observable } from 'rxjs';
import type { CreateStandingGrant, OperatorCatalogue, StandingGrant } from '../models/standing-grant.model';

const CATALOGUE = '/api/auth/iam/operator-catalogue';
const GRANTS = '/api/auth/iam/standing-grants';

type LoadState = 'idle' | 'loading' | 'ready' | 'denied' | 'error';

/**
 * The operator operation catalogue and the Owner's standing grants (SM-4).
 * Issuing or renewing a grant requires a verified session. Revoking needs no step-up. A refusal hides the section.
 */
@Injectable({ providedIn: 'root' })
export class StandingGrantsService {
  private readonly http = inject(HttpClient);

  readonly catalogue = signal<OperatorCatalogue | null>(null);
  readonly grants = signal<readonly StandingGrant[]>([]);
  readonly state = signal<LoadState>('idle');
  readonly busy = signal(false);
  readonly error = signal<string | null>(null);

  async load(): Promise<void> {
    this.state.set('loading');
    this.error.set(null);
    try {
      const [catalogue, grants] = await Promise.all([
        firstValueFrom(this.http.get<OperatorCatalogue>(CATALOGUE)),
        firstValueFrom(this.http.get<StandingGrant[]>(GRANTS)),
      ]);
      this.catalogue.set(catalogue);
      this.grants.set(grants);
      this.state.set('ready');
    } catch (failure: unknown) {
      if (this.refused(failure)) return;
      this.state.set('error');
      this.error.set(stepUpMessage(failure, 'Standing grants could not be loaded.'));
    }
  }

  issueRequest(grant: CreateStandingGrant): StepUpRequestContent {
    return { method: 'POST', url: GRANTS, body: grant };
  }

  renewRequest(grantId: string, expiresInDays: number): StepUpRequestContent {
    return { method: 'POST', url: `${GRANTS}/${encodeURIComponent(grantId)}/renew`, body: { expiresInDays } };
  }

  issue(grant: CreateStandingGrant): Promise<StandingGrant | null> {
    return this.mutate(() => sendConfirmed<StandingGrant>(this.http, this.issueRequest(grant)));
  }

  renew(grantId: string, expiresInDays: number): Promise<StandingGrant | null> {
    return this.mutate(() => sendConfirmed<StandingGrant>(this.http, this.renewRequest(grantId, expiresInDays)));
  }

  /** Revocation takes authority away and needs no second factor. */
  revoke(grantId: string, reason: string): Promise<StandingGrant | null> {
    return this.mutate(() => this.http.post<StandingGrant>(
      `${GRANTS}/${encodeURIComponent(grantId)}/revoke`, reason ? { reason } : {}));
  }

  private async mutate<T>(request: () => Observable<T>): Promise<T | null> {
    this.busy.set(true);
    this.error.set(null);
    try {
      const result = await firstValueFrom(request());
      await this.load();
      return result;
    } catch (failure: unknown) {
      if (!this.refused(failure, false)) this.error.set(stepUpMessage(failure, 'The grant could not be saved.'));
      return null;
    } finally {
      this.busy.set(false);
    }
  }

  /** A read refusal or a missing route hides the section; a refused change (step-up, owner) is an ordinary error. */
  private refused(failure: unknown, hide = true): boolean {
    const status = failure instanceof HttpErrorResponse ? failure.status : 0;
    if (!hide || (status !== 401 && status !== 403 && status !== 404)) return false;
    this.catalogue.set(null);
    this.grants.set([]);
    this.state.set('denied');
    return true;
  }
}
