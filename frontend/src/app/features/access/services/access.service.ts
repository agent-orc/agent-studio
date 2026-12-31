import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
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
import { ALL_RUNNER_PROJECTS, RUN_HOST_SCOPE, principalName, scopeLabel, withRepositoryAccess, projectNames, roleName } from '../models/access.model';
import type { ApiTokenRole, CreatedApiToken } from '../models/api-token.model';
import { STEP_UP_ACTIONS, type StepUpAction } from '../../../models/step-up.model';
import { needsStepUp } from '../../../services/step-up-error';
import { StepUpRequestsService } from '../../../services/step-up-requests.service';

const IAM = '/api/auth/iam';

/** What the person confirms when the server asks for a second factor for this change. */
interface Confirmation { readonly action: StepUpAction; readonly sentence: string }

/** Access area state: one overview read, mutations that reload it, and the last error. */
@Injectable({ providedIn: 'root' })
export class AccessService {
  private readonly http = inject(HttpClient);
  private readonly stepUp = inject(StepUpRequestsService);
  private loadVersion = 0;
  private lastSuccessfulLoad = 0;
  private accessVersion = 0;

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
    const version = ++this.loadVersion;
    this.state.set('loading');
    this.error.set(null);
    try {
      const [overview, projects, hosts] = await Promise.all([
        firstValueFrom(this.http.get<AccessOverview>(IAM)),
        this.secondary(this.http.get<AccessProject[]>('/api/projects'),
          'Projects could not be loaded, so project and environment scopes cannot be chosen.', [] as AccessProject[]),
        this.secondary(forkJoin([
          this.http.get<RunnerEnrollment[]>('/api/auth/runner-enrollments'),
          this.http.get<EnrolledRunner[]>('/api/auth/runners'),
        ]), 'Runner enrollments and runners could not be loaded.',
        [[], []] as [RunnerEnrollment[], EnrolledRunner[]]),
      ]);
      if (version !== this.loadVersion) return;
      this.overview.set(overview);
      this.projectsError.set(projects.error);
      this.runnersError.set(hosts.error);
      this.projects.set(projects.data.map(project => ({ id: project.id, displayName: project.displayName })));
      const [enrollments, runners] = hosts.data;
      this.enrollments.set(enrollments);
      this.runners.set(runners);
      this.lastSuccessfulLoad = version;
      this.state.set('ready');
    } catch (error: unknown) {
      const status = error instanceof HttpErrorResponse ? error.status : 0;
      const denied = status === 401 || status === 403;
      // Only a newer successful load supersedes a denial. Leave a pending reload free to finish.
      if (denied && version > this.lastSuccessfulLoad) this.clearProtectedState();
      if (version !== this.loadVersion) return;
      this.state.set(denied ? 'denied' : 'error');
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
    }), confirm(STEP_UP_ACTIONS.userInvite, `invite ${username} with ${this.grantNames(bindings)}`));
  }

  addBinding(principalKind: IamPrincipalKind, principalId: string, role: string, scope: IamScope): Promise<RoleBinding | null> {
    return this.mutate(this.http.post<RoleBinding>(`${IAM}/bindings`, { principalKind, principalId, role, scope }),
      confirm(STEP_UP_ACTIONS.roleBindingAdd, `give ${this.nameOf(principalKind, principalId)} ${this.grantNames([{ role, scope }])}`));
  }

  removeBinding(id: string): Promise<unknown> {
    return this.mutate(this.http.delete(`${IAM}/bindings/${encodeURIComponent(id)}`),
      confirm(STEP_UP_ACTIONS.roleBindingRemove, `remove role binding ${id}`));
  }

  createGroup(name: string, description: string, members: readonly string[]): Promise<AccessGroup | null> {
    return this.mutate(this.http.post<AccessGroup>(`${IAM}/groups`, { name, description, members }));
  }

  updateGroupMembers(id: string, members: readonly string[]): Promise<AccessGroup | null> {
    return this.mutate(this.http.put<AccessGroup>(`${IAM}/groups/${encodeURIComponent(id)}`, { members }),
      confirm(STEP_UP_ACTIONS.groupMembersAdd, this.addedMembers(id, members)));
  }

  deleteGroup(id: string): Promise<unknown> {
    return this.mutate(this.http.delete(`${IAM}/groups/${encodeURIComponent(id)}`));
  }

  createServiceAccount(name: string, description: string, bindings: readonly IamGrant[]): Promise<ServiceAccount | null> {
    return this.mutate(this.http.post<ServiceAccount>(`${IAM}/service-accounts`, { name, description, bindings }),
      confirm(STEP_UP_ACTIONS.serviceAccountCreate, `create the service account ${name} with ${this.grantNames(bindings)}`));
  }

  createToken(accountId: string, name: string, expiresAt: string | null): Promise<OneTimeServiceAccountToken | null> {
    return this.mutate(this.http.post<OneTimeServiceAccountToken>(
      `${IAM}/service-accounts/${encodeURIComponent(accountId)}/tokens`, { name, expiresAt }),
      confirm(STEP_UP_ACTIONS.serviceAccountTokenCreate, `create a token for the service account ${this.nameOf('service-account', accountId)}`));
  }

  /** An API token for a tool (AGT-4748): the secret comes back once; the overview reloads with its service account. */
  createApiToken(name: string, role: ApiTokenRole, projects: readonly string[], expiresAt: string): Promise<CreatedApiToken | null> {
    return this.mutate(this.http.post<CreatedApiToken>('/api/auth/api-tokens', { name, role, projects, expiresAt }),
      confirm(STEP_UP_ACTIONS.apiTokenCreate, `create the API token ${name} with the role ${role === 'operator' ? 'Operator' : 'Viewer'} for ${this.projectList(projects)}`));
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
      `/api/auth/users/${encodeURIComponent(userId)}/reset-password`, {}),
      confirm(STEP_UP_ACTIONS.userPasswordReset, `reset the password of ${this.nameOf('user', userId)}`));
  }

  /** Sends only `disabled`, so the user's role bindings stay as they are. */
  setUserDisabled(userId: string, disabled: boolean): Promise<unknown> {
    return this.mutate(this.http.put(`/api/auth/users/${encodeURIComponent(userId)}`, { disabled }),
      disabled ? undefined : confirm(STEP_UP_ACTIONS.userAccessWiden, `enable ${this.nameOf('user', userId)} again`));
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
    }), confirm(STEP_UP_ACTIONS.runnerEnrollmentCreate, `create an enrollment code for ${name}${
      kind === 'orchestrator' ? '' : ` for ${this.projectList(projects)}`}`));
  }

  issueRunnerCredential(id: string, scopes?: readonly string[]): Promise<IssuedRunnerCredential | null> {
    return this.mutate(this.http.post<IssuedRunnerCredential>(
      `/api/auth/runners/${encodeURIComponent(id)}/credentials`, { scopes }),
      confirm(STEP_UP_ACTIONS.runnerCredentialIssue, `issue a new credential for ${this.runnerName(id)}`), issued => {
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
    return this.mutate(this.http.put(`/api/auth/runners/${encodeURIComponent(id)}/projects`, { projects }),
      confirm(STEP_UP_ACTIONS.runnerProjectsAdd, `let ${this.runnerName(id)} work for ${this.projectList(projects)}`));
  }

  setRunnerRenewal(id: string, enabled: boolean): Promise<unknown> {
    return this.mutate(this.http.put(`/api/auth/runners/${encodeURIComponent(id)}/renewal`, { enabled }),
      !enabled ? undefined : confirm(STEP_UP_ACTIONS.runnerRenewalEnable, `let ${this.runnerName(id)} renew its credential by itself`));
  }

  revokeEnrollment(id: string): Promise<unknown> {
    return this.mutate(this.http.delete(`/api/auth/runner-enrollments/${encodeURIComponent(id)}`));
  }

  revokeRunner(id: string): Promise<unknown> {
    return this.mutate(this.http.delete(`/api/auth/runners/${encodeURIComponent(id)}`));
  }

  /** Publish optional lists and their errors only with the overview they belong to. */
  private async secondary<T>(request: Observable<T>, fallback: string, empty: T): Promise<{ data: T; error: string | null }> {
    try {
      return { data: await firstValueFrom(request), error: null };
    } catch (failure: unknown) {
      return { data: empty, error: accessErrorMessage(failure, fallback) };
    }
  }

  private nameOf(kind: IamPrincipalKind, id: string): string {
    return principalName(kind, id, this.overview());
  }

  private runnerName(id: string): string {
    return this.runners().find(runner => runner.id === id)?.name ?? id;
  }

  private grantNames(grants: readonly IamGrant[]): string {
    return grants.map(grant => `the role ${roleName(this.overview(), grant.role)} in ${scopeLabel(grant.scope, this.projects())}`).join(' and ');
  }

  private projectList(projects: readonly string[]): string {
    const names = projectNames(projects, this.projects());
    return projects.includes(ALL_RUNNER_PROJECTS) || projects.length === 0 ? names.toLowerCase() : names;
  }

  private addedMembers(groupId: string, members: readonly string[]): string {
    const known = this.overview()?.groups.find(group => group.id === groupId)?.members ?? [];
    const added = members.filter(member => !known.includes(member)).map(member => this.nameOf('user', member));
    return `add ${added.join(', ') || 'members'} to the group ${this.nameOf('group', groupId)}`;
  }

  /**
   * Runs one mutation, reloads the overview on success, and keeps the server's
   * message on failure. A mutation that can widen access names what the person
   * confirms; closing that dialog ends it without an error.
   */
  private async mutate<T>(request: Observable<T>, confirmation?: Confirmation, update?: (result: T) => void): Promise<T | null> {
    const accessVersion = this.accessVersion;
    this.busy.set(true);
    this.error.set(null);
    try {
      const sent = confirmation ? await this.stepUp.send(request, confirmation.action, confirmation.sentence)
        : { value: await firstValueFrom(request) };
      if (!sent || accessVersion !== this.accessVersion) return null;
      const result = sent.value;
      if (update) update(result);
      else await this.load();
      return accessVersion === this.accessVersion ? result : null;
    } catch (error: unknown) {
      if (accessVersion !== this.accessVersion) return null;
      if (!needsStepUp(error) && error instanceof HttpErrorResponse && (error.status === 401 || error.status === 403)) {
        this.loadVersion++; // A refused change invalidates all pending reads.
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
    // Discard pending writes even if the Owner signs back in before they finish.
    this.accessVersion++;
    this.overview.set(null);
    this.projects.set([]);
    this.projectsError.set(null);
    this.runnersError.set(null);
    this.enrollments.set([]);
    this.runners.set([]);
  }
}

function confirm(action: StepUpAction, change: string): Confirmation {
  return { action, sentence: `You confirm: ${change}.` };
}

/** The server's `message` from an error body, or the fallback. */
export function accessErrorMessage(error: unknown, fallback: string): string {
  if (error instanceof HttpErrorResponse) {
    const body = error.error as { message?: unknown } | null;
    if (body && typeof body.message === 'string' && body.message) return body.message;
  }
  return fallback;
}
