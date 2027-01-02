import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import {
  DEPLOY_REPORTER_TOKENS_PATH,
  listedReporterTokens,
  type CreatedDeployReporterToken,
  type DeployReporterToken,
  type ReporterTokenScope,
} from '../models/deploy-reporter-token.model';
import { accessErrorMessage } from './access.service';

type LoadState = 'idle' | 'loading' | 'ready' | 'denied' | 'error';

export type ReporterTokenOutcome<T> = { ok: true; value: T } | { ok: false; message: string };

/**
 * Owner-only deploy reporter tokens. The server refuses everyone else, and a
 * server without the route has none; both hide the section instead of
 * showing an error. The service never keeps a secret: `issue` hands it to
 * the caller, which shows it once.
 */
@Injectable({ providedIn: 'root' })
export class DeployReporterTokensService {
  private readonly http = inject(HttpClient);
  private request = 0;
  private readonly all = signal<readonly DeployReporterToken[]>([]);

  /** Unrevoked tokens, newest first. */
  readonly tokens = computed(() => listedReporterTokens(this.all()));
  readonly state = signal<LoadState>('idle');
  readonly error = signal<string | null>(null);
  readonly busy = signal(false);

  async load(): Promise<void> {
    const request = ++this.request;
    this.state.set('loading');
    this.error.set(null);
    try {
      const tokens = await firstValueFrom(this.http.get<readonly DeployReporterToken[]>(DEPLOY_REPORTER_TOKENS_PATH));
      if (request !== this.request) return;
      this.all.set(tokens ?? []);
      this.state.set('ready');
    } catch (failure: unknown) {
      if (request !== this.request) return;
      const status = failure instanceof HttpErrorResponse ? failure.status : 0;
      if (status === 401 || status === 403 || status === 404) {
        this.all.set([]);
        this.state.set('denied');
        return;
      }
      this.state.set('error');
      this.error.set(failureMessage(failure, 'Deploy reporter tokens could not be loaded.'));
    }
  }

  /** Issues a token; the list gains it at once, the secret goes only to the caller. */
  async issue(name: string, expiresAt: string | null, scope: ReporterTokenScope): Promise<ReporterTokenOutcome<CreatedDeployReporterToken>> {
    return this.mutate(async () => {
      const created = await firstValueFrom(this.http.post<CreatedDeployReporterToken>(DEPLOY_REPORTER_TOKENS_PATH, {
        name, expiresAt, scopes: [scope],
      }));
      this.all.update(tokens => [...tokens.filter(token => token.id !== created.token.id), created.token]);
      return created;
    }, 'The token could not be issued.');
  }

  /** Revokes a token and removes its row once the server confirmed it; a token the server no longer knows goes too. */
  async revoke(tokenId: string): Promise<ReporterTokenOutcome<void>> {
    return this.mutate(async () => {
      try {
        await firstValueFrom(this.http.delete<void>(`${DEPLOY_REPORTER_TOKENS_PATH}/${encodeURIComponent(tokenId)}`));
      } catch (failure: unknown) {
        if (!(failure instanceof HttpErrorResponse && failure.status === 404)) throw failure;
      }
      this.all.update(tokens => tokens.filter(token => token.id !== tokenId));
    }, 'The token could not be revoked.');
  }

  private async mutate<T>(effect: () => Promise<T>, fallback: string): Promise<ReporterTokenOutcome<T>> {
    this.busy.set(true);
    try {
      return { ok: true, value: await effect() };
    } catch (failure: unknown) {
      return { ok: false, message: failureMessage(failure, fallback) };
    } finally {
      this.busy.set(false);
    }
  }
}

/** The server's `message`, else its `error` code, else the fallback. */
function failureMessage(failure: unknown, fallback: string): string {
  const code = failure instanceof HttpErrorResponse ? (failure.error as { error?: unknown } | null)?.error : null;
  return accessErrorMessage(failure, typeof code === 'string' && code ? `${fallback} (${code})` : fallback);
}
