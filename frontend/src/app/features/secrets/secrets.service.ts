import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, inject, signal } from '@angular/core';
import { type Observable, map, of, catchError } from 'rxjs';

/** One version as metadata. The API has no value field on any human route. */
export interface SecretVersion {
  version: number;
  origin: 'put' | 'rotate';
  active: boolean;
  createdAt: string;
  createdBy: string;
  revokedAt: string | null;
  revokedBy: string | null;
  lastUsedAt: string | null;
}

export interface SecretMetadata {
  reference: string;
  /** Stored scope key; a project scope names the project id (AGT-3987). */
  scope: string;
  /** The scope as routes and the selectors name it: the project's display name. */
  routeScope?: string | null;
  scopeKind: 'workspace' | 'project' | 'environment';
  name: string;
  status: 'active' | 'revoked';
  currentVersion: number | null;
  createdAt: string;
  createdBy: string;
  updatedAt: string;
  updatedBy: string;
  rotatedAt: string | null;
  rotatedBy: string | null;
  lastUsedAt: string | null;
  lastUsedBy: string | null;
  lastUsedPurpose: string | null;
  versions: readonly SecretVersion[];
}

/** A stored item that failed its key or integrity check. Scope and name are unverified claims. */
export interface UnreadableSecret {
  id: string;
  scope: string | null;
  name: string | null;
  problem: 'key-unavailable' | 'integrity-failed' | 'read-failed';
  reason: string;
}

export interface SecretOverview {
  store: string;
  keySource: string;
  canWriteWorkspace: boolean;
  secrets: readonly SecretMetadata[];
  unreadable: readonly UnreadableSecret[];
  backends: readonly SecretBackendBinding[];
  backendHealth: readonly SecretBackendHealth[];
}

export interface SecretBackendBinding {
  scope: string;
  kind: 'builtin' | 'vault' | 'onepassword';
  url: string;
  mount: string | null;
  vaultId: string | null;
  credentialReference: string | null;
  credentialEnvironmentVariable: string | null;
  ttlSeconds: number;
}

export interface SecretBackendHealth {
  scope: string;
  kind: string;
  state: 'healthy' | 'unavailable';
  reason: string | null;
}

/** `workspace`, `<project>` or `<project>/<environment>`. */
export type SecretScopeKey = string;

/** `name` is the environment's declared name (schema 2 `staging` has the id `stage`); show it, route by id (F20). */
export interface SecretEnvironment { id: string; kind: string; name?: string }

/** The one name an environment shows on every surface: its declared name, else its id. */
export function environmentLabel(environment: SecretEnvironment): string {
  return environment.name?.trim() || environment.id;
}

/** Route prefix of one scope, matching the backend scope groups. */
export function secretScopeRoute(scope: SecretScopeKey): string {
  if (scope === 'workspace') return '/api/secrets/workspace';
  const [project, environment] = scope.split('/', 2);
  const base = `/api/projects/${encodeURIComponent(project)}`;
  return environment
    ? `${base}/environments/${encodeURIComponent(environment)}/secrets`
    : `${base}/secrets`;
}

/**
 * Secrets in the Access area of Settings. Values are write-only: they leave
 * the browser in a put or rotate request and are never read back.
 */
@Injectable({ providedIn: 'root' })
export class SecretsService {
  private readonly http = inject(HttpClient, { optional: true });
  readonly overview = signal<SecretOverview | null>(null);
  readonly state = signal<'idle' | 'loading' | 'ready' | 'unavailable'>('idle');
  readonly error = signal<string | null>(null);

  load(): void {
    if (!this.http) {
      this.state.set('unavailable');
      return;
    }
    this.state.set('loading');
    this.error.set(null);
    this.http.get<SecretOverview>('/api/secrets').subscribe({
      next: overview => {
        this.overview.set(overview);
        this.state.set('ready');
      },
      error: (error: unknown) => {
        this.overview.set(null);
        this.error.set(messageOf(error));
        this.state.set('unavailable');
      },
    });
  }

  /** Declaration kind determines whether a binding needs production approval. */
  environments(project: string): Observable<readonly SecretEnvironment[]> {
    if (!this.http) return of([]);
    return this.http.get<{ environments: readonly { declaration: SecretEnvironment }[] }>(
      `/api/projects/${encodeURIComponent(project)}/environments`,
    ).pipe(
      map(response => response.environments.map(item => item.declaration)),
      catchError(() => of([] as readonly SecretEnvironment[])),
    );
  }

  add(scope: SecretScopeKey, name: string, value: string): Observable<SecretMetadata> {
    return this.mutate(this.http!.post<SecretMetadata>(secretScopeRoute(scope), { name, value }));
  }

  rotate(scope: SecretScopeKey, name: string, value: string): Observable<SecretMetadata> {
    return this.mutate(this.http!.post<SecretMetadata>(
      `${secretScopeRoute(scope)}/${encodeURIComponent(name)}/rotate`, { value }));
  }

  revoke(scope: SecretScopeKey, name: string, version: number | null): Observable<SecretMetadata> {
    return this.mutate(this.http!.post<SecretMetadata>(
      `${secretScopeRoute(scope)}/${encodeURIComponent(name)}/revoke`, { version }));
  }

  /** Removes the secret with every version. One that is already gone counts as removed. */
  remove(scope: SecretScopeKey, name: string): Observable<void> {
    this.error.set(null);
    return this.http!.delete<void>(`${secretScopeRoute(scope)}/${encodeURIComponent(name)}`).pipe(
      catchError((error: unknown) => {
        if (error instanceof HttpErrorResponse && error.status === 404) return of(undefined);
        throw error;
      }),
      map(() => {
        const current = this.overview();
        if (current) {
          this.overview.set({ ...current, secrets: current.secrets.filter(item => item.reference !== `secret://${scope}/${name}`) });
        }
      }),
      catchError((error: unknown) => {
        this.error.set(messageOf(error));
        throw error;
      }),
    );
  }

  selectBackend(binding: SecretBackendBinding): Observable<SecretBackendBinding> {
    this.error.set(null);
    return this.http!.put<SecretBackendBinding>('/api/secrets/backends', binding).pipe(
      map(saved => { this.load(); return saved; }),
      catchError((error: unknown) => {
        this.error.set(messageOf(error));
        throw error;
      }),
    );
  }

  private mutate(request: Observable<SecretMetadata>): Observable<SecretMetadata> {
    this.error.set(null);
    return request.pipe(
      map(record => {
        this.merge(record);
        return record;
      }),
      catchError((error: unknown) => {
        this.error.set(messageOf(error));
        throw error;
      }),
    );
  }

  private merge(record: SecretMetadata): void {
    const current = this.overview();
    if (!current) return;
    const others = current.secrets.filter(item => item.reference !== record.reference);
    this.overview.set({ ...current, secrets: [...others, record] });
  }
}

function messageOf(error: unknown): string {
  if (error instanceof HttpErrorResponse) {
    const body = error.error as { message?: string } | null;
    return body?.message ?? `Request failed (${error.status}).`;
  }
  return 'Request failed.';
}
