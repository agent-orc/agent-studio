import { HttpClient } from '@angular/common/http';
import { Injectable, computed, inject } from '@angular/core';
import type { Observable } from 'rxjs';
import { AuthSessionState } from '../../services/auth.service';
import { SecretsService, type SecretMetadata } from './secrets.service';

/** Name of the secret in the workspace scope; the server reads it as `SecretAccessPolicy.GeminiApiKeyName`. */
export const GEMINI_KEY_NAME = 'gemini-api-key';
export const GEMINI_SETTINGS_HREF = '#/workspace/settings/gemini';

export type GeminiKeyResult = 'ok' | 'refused' | 'quota' | 'unreachable';
/** `unknown` until the server answered; `unreadable` is stored, but its store cannot open it. */
export type GeminiKeyState = 'unknown' | 'missing' | 'stored' | 'unreadable';

/** The one Google Gemini key of the workspace, on top of the existing secret routes. */
@Injectable({ providedIn: 'root' })
export class GeminiKeyService {
  private readonly http = inject(HttpClient);
  private readonly secrets = inject(SecretsService);
  private readonly auth = inject(AuthSessionState);

  readonly error = this.secrets.error;
  readonly unavailable = computed(() => this.secrets.state() === 'unavailable');
  /** The local profile has no sign-in: its user is the Owner. */
  readonly isOwner = computed(() => {
    const status = this.auth.status();
    return status?.profile === 'local' || status?.user?.role === 'owner';
  });
  /** The active key; one revoked under Secrets no longer counts. */
  readonly record = computed<SecretMetadata | null>(() => this.secrets.overview()?.secrets
    ?.find(item => item.scope === 'workspace' && item.name === GEMINI_KEY_NAME && item.status === 'active') ?? null);
  readonly state = computed<GeminiKeyState>(() => {
    const overview = this.secrets.overview();
    if (!overview) return 'unknown';
    if (this.record()) return 'stored';
    return overview.unreadable?.some(item => item.scope === 'workspace' && item.name === GEMINI_KEY_NAME) ? 'unreadable' : 'missing';
  });

  load(): void {
    this.secrets.load();
  }

  /** Stores the key and revokes the one before. */
  save(key: string): Observable<SecretMetadata> {
    return this.secrets.add('workspace', GEMINI_KEY_NAME, key);
  }

  remove(): Observable<void> {
    return this.secrets.remove('workspace', GEMINI_KEY_NAME);
  }

  test(): Observable<{ result: GeminiKeyResult }> {
    return this.http.post<{ result: GeminiKeyResult }>('/api/workspace/gemini/test', null);
  }
}
