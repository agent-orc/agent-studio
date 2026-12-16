import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, computed, inject, signal, type WritableSignal } from '@angular/core';
import { firstValueFrom, forkJoin, type Observable } from 'rxjs';
import type {
  AccessGroup,
  AccessOverview,
  AccessProject,
  CreatedEnrollment,
  EnrolledRunner,
  EnrollmentKind,
  IamGrant,
  IamPrincipalKind,
  IamScope,
  InvitationResult,
  OneTimeServiceAccountToken,
  IssuedRunnerCredential,
  RoleBinding,
  RunnerEnrollment,
  ServiceAccount,
} from '../models/access.model';
import { RUN_HOST_SCOPE, withRepositoryAccess } from '../models/access.model';
import type { ApiTokenRole, CreatedApiToken } from '../models/api-token.model';

const IAM = '/api/auth/iam';

/** Access area state: one overview read, mutations that reload it, and the last error. */
@Injectable({ providedIn: 'root' })
export class AccessService {
  private readonly http = inject(HttpClient);

  readonly overview = signal<AccessOverview | null>(null);
  readonly projects = signal<readonly AccessProject[]>([]);
  readonly enrollments = signal<readonly RunnerEnrollment[]>([]);
  readonly runners = signal<readonly EnrolledRunner[]>([]);
  readonly state = signal<'idle' | 'loading' | 'ready' | 'denied' | 'error'>('idle');
  readonly busy = signal(false);
  readonly error = signal<string | null>(null);
  /** Set when the project list failed to load; project and environment scopes then have no choices. */
  readonly projectsError = signal<string | null>(null);
  /** Set when runner enrollments or enrolled runners failed to load. */
  readonly runnersError = signal<string | null>(null);
  readonly pendingInvitations = computed(() => {
    const overview = this.overview();
    if (!overview) return new Set<string>();
    return new Set(overview.invitations.filter(invitation => !invitation.used).map(invitation => invitation.userId));
  });

  async load(): Promise<void> {
    this.state.set('loading');
    this.error.set(null);
    try {
      const [overview, projects, [enrollments, runners]] = await Promise.all([
        firstValueFrom(this.http.get<AccessOverview>(IAM)),
        this.secondary(this.http.get<AccessProject[]>('/api/projects'), this.projectsError,
          'Projects could not be loaded, so project and environment scopes cannot be chosen.', [] as AccessProject[]),
        this.secondary(forkJoin([
          this.http.get<RunnerEnrollment[]>('/api/auth/runner-enrollments'),
          this.http.get<EnrolledRunner[]>('/api/auth/runners'),
        ]), this.runnersError, 'Runner enrollments and runners could not be loaded.',
        [[], []] as [RunnerEnrollment[], EnrolledRunner[]]),
      ]);
      this.overview.set(overview);
      this.projects.set(projects.map(project => ({ id: project.id, displayName: project.displayName })));
      this.enrollments.set(enrollments);
      this.runners.set(runners);
      this.state.set('ready');
    } catch (error: unknown) {
      const status = error instanceof HttpErrorResponse ? error.status : 0;
      if (status === 401 || status === 403) this.clearProtectedState();
      this.state.set(status === 401 || status === 403 ? 'denied' : 'error');
      this.error.set(status === 401
        ? 'Access settings, runner enrollments, and production approval need a signed-in Owner.'
        : status === 403 ? 'Your account cannot view access settings.'
          : status === 404 ? 'This Studio uses a standalone Task Server, which keeps its own accounts.'
            : accessErrorMessage(error, 'Access settings could not be loaded.'));
    }
  }

  invite(username: string, displayName: string, bindings: readonly IamGrant[]): Promise<InvitationResult | null> {
    return this.mutate(this.http.post<InvitationResult>('/api/auth/invitations', {
      username, displayName, role: '', projects: null, bindings,
    }));
  }

  addBinding(principalKind: IamPrincipalKind, principalId: string, role: string, scope: IamScope): Promise<RoleBinding | null> {
    return this.mutate(this.http.post<RoleBinding>(`${IAM}/bindings`, { principalKind, principalId, role, scope }));
  }

  removeBinding(id: string): Promise<unknown> {
    return this.mutate(this.http.delete(`${IAM}/bindings/${encodeURIComponent(id)}`));
  }

  createGroup(name: string, description: string, members: readonly string[]): Promise<AccessGroup | null> {
    return this.mutate(this.http.post<AccessGroup>(`${IAM}/groups`, { name, description, members }));
  }

  updateGroupMembers(id: string, members: readonly string[]): Promise<AccessGroup | null> {
    return this.mutate(this.http.put<AccessGroup>(`${IAM}/groups/${encodeURIComponent(id)}`, { members }));
  }

  deleteGroup(id: string): Promise<unknown> {
    return this.mutate(this.http.delete(`${IAM}/groups/${encodeURIComponent(id)}`));
  }

  createServiceAccount(name: string, description: string, bindings: readonly IamGrant[]): Promise<ServiceAccount | null> {
    return this.mutate(this.http.post<ServiceAccount>(`${IAM}/service-accounts`, { name, description, bindings }));
  }

  createToken(accountId: string, name: string, expiresAt: string | null): Promise<OneTimeServiceAccountToken | null> {
    return this.mutate(this.http.post<OneTimeServiceAccountToken>(
      `${IAM}/service-accounts/${encodeURIComponent(accountId)}/tokens`, { name, expiresAt }));
  }

  /** An API token for a tool (AGT-4748): the secret comes back once; the overview reloads with its service account. */
  createApiToken(name: string, role: ApiTokenRole, projects: readonly string[], expiresAt: string): Promise<CreatedApiToken | null> {
    return this.mutate(this.http.post<CreatedApiToken>('/api/auth/api-tokens', { name, role, projects, expiresAt }));
  }

  revokeToken(accountId: string, tokenId: string): Promise<unknown> {
    return this.mutate(this.http.delete(
      `${IAM}/service-accounts/${encodeURIComponent(accountId)}/tokens/${encodeURIComponent(tokenId)}`));
  }

  disableServiceAccount(accountId: string): Promise<unknown> {
    return this.mutate(this.http.delete(`${IAM}/service-accounts/${encodeURIComponent(accountId)}`));
  }

  /** A new one-time password; the old sessions of the user end. */
  resetPassword(userId: string): Promise<{ temporaryPassword: string } | null> {
    return this.mutate(this.http.post<{ temporaryPassword: string }>(
      `/api/auth/users/${encodeURIComponent(userId)}/reset-password`, {}));
  }

  /** Sends only `disabled`, so the user's role bindings stay as they are. */
  setUserDisabled(userId: string, disabled: boolean): Promise<unknown> {
    return this.mutate(this.http.put(`/api/auth/users/${encodeURIComponent(userId)}`, { disabled }));
  }

  /**
   * A runner or run host code names its projects; none named binds none. The
   * engine is not project-bound. A run host code carries only runner.deploy (F4).
   */
  createEnrollment(name: string, kind: EnrollmentKind, projects: readonly string[] = []): Promise<CreatedEnrollment | null> {
    const scopes = kind === 'orchestrator' ? ['orchestration.write']
      : kind === 'deploy' ? [RUN_HOST_SCOPE]
        : withRepositoryAccess(kind === 'coding' ? 'write' : 'read');
    return this.mutate(this.http.post<CreatedEnrollment>('/api/auth/runner-enrollments', {
      name, scopes, projects: kind === 'orchestrator' ? undefined : projects,
    }));
  }

  issueRunnerCredential(id: string, scopes?: readonly string[]): Promise<IssuedRunnerCredential | null> {
    return this.mutate(this.http.post<IssuedRunnerCredential>(
      `/api/auth/runners/${encodeURIComponent(id)}/credentials`, { scopes }), issued => {
        // The POST already supplied the authoritative new credential metadata.
        // A second request must not prevent the Owner from seeing its one-time value.
        this.runners.update(runners => runners.map(runner => runner.id !== issued.runnerId ? runner : {
          ...runner, credentials: [...runner.credentials, {
            id: issued.credentialId, scopes: issued.scopes, expiresAt: issued.expiresAt,
          }],
        }));
      });
  }

  updateRunnerProjects(id: string, projects: readonly string[]): Promise<unknown> {
    return this.mutate(this.http.put(`/api/auth/runners/${encodeURIComponent(id)}/projects`, { projects }));
  }

  setRunnerRenewal(id: string, enabled: boolean): Promise<unknown> {
    return this.mutate(this.http.put(`/api/auth/runners/${encodeURIComponent(id)}/renewal`, { enabled }));
  }

  revokeEnrollment(id: string): Promise<unknown> {
    return this.mutate(this.http.delete(`/api/auth/runner-enrollments/${encodeURIComponent(id)}`));
  }

  revokeRunner(id: string): Promise<unknown> {
    return this.mutate(this.http.delete(`/api/auth/runners/${encodeURIComponent(id)}`));
  }

  /**
   * Loads a list the area can show without: on failure the list is empty and
   * its error signal names the failure, so the section shows an error state
   * instead of an empty table.
   */
  private async secondary<T>(request: Observable<T>, error: WritableSignal<string | null>, fallback: string, empty: T): Promise<T> {
    try {
      const value = await firstValueFrom(request);
      error.set(null);
      return value;
    } catch (failure: unknown) {
      error.set(accessErrorMessage(failure, fallback));
      return empty;
    }
  }

  /** Runs one mutation, reloads the overview on success, and keeps the server's message on failure. */
  private async mutate<T>(request: Observable<T>, update?: (result: T) => void): Promise<T | null> {
    this.busy.set(true);
    this.error.set(null);
    try {
      const result = await firstValueFrom(request);
      if (update) update(result);
      else await this.load();
      return result;
    } catch (error: unknown) {
      if (error instanceof HttpErrorResponse && (error.status === 401 || error.status === 403)) {
        this.clearProtectedState();
        this.state.set('denied');
      }
      this.error.set(accessErrorMessage(error, 'The change could not be saved.'));
      return null;
    } finally {
      this.busy.set(false);
    }
  }

  private clearProtectedState(): void {
    this.overview.set(null);
    this.projects.set([]);
    this.enrollments.set([]);
    this.runners.set([]);
  }
}

/** The server's `message` from an error body, or the fallback. */
export function accessErrorMessage(error: unknown, fallback: string): string {
  if (error instanceof HttpErrorResponse) {
    const body = error.error as { message?: unknown } | null;
    if (body && typeof body.message === 'string' && body.message) return body.message;
  }
  return fallback;
}
