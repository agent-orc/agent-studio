import { computed, inject, Injectable, signal } from '@angular/core';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Observable, Subject, catchError, defer, firstValueFrom, map, of, switchMap, tap, timeout } from 'rxjs';
import { sendConfirmed, stepUpPurpose, type StepUpPurpose, type StepUpRequestContent, type StepUpTarget } from '../models/step-up.model';
import { PushSubscriptionService } from './push-subscription.service';
import { getPasskey, PasskeyAssertion, PasskeyOptions, PasskeyRegistration } from './webauthn';

export interface AuthSessionSummary {
  id?: string;
  sessionId?: string;
  device?: string | null;
  address?: string | null;
  createdAt: string;
  lastUseAt: string;
  current: boolean;
}

export interface AuthUser {
  id: string;
  username: string;
  displayName: string;
  role: 'owner' | 'operator' | 'contributor' | 'viewer';
  projects: string[];
  disabled: boolean;
  mustChangePassword: boolean;
  hasFactor?: boolean;
  hasPasskey?: boolean;
  factorChangedAt?: string | null;
  /**
   * AGT-3670: projects where this user reviews through the Reviewer role and
   * holds no card write; `*` is every project. Absent outside a networked
   * session.
   */
  reviewerProjects?: string[];
}

export interface AuthStatus {
  standaloneTaskServer?: boolean;
  profile: 'local' | 'networked' | 'public-demo-readonly';
  bootstrapRequired: boolean;
  authenticated: boolean;
  /** The standalone Task Server arms an installer code for its first owner. */
  bootstrapCodeRequired?: boolean;
  user?: AuthUser | null;
  secondFactorEnrollmentRequired?: boolean;
  recoveryCodesRemaining?: number | null;
  recoveryEnrollmentAllowed?: boolean;
  restoreNotice?: { archiveId: string; archiveCreatedAt: string; restoredAt: string } | null;
}

export interface InvitationPreview {
  username: string;
  displayName: string;
  inviter: string;
  role: string;
  projects: string[];
  expiresAt: string;
  secondFactorRequired: boolean;
}

interface StandaloneAuthUser {
  hasPasskey?: boolean;
  hasFactor?: boolean;
  userId: string;
  username: string;
  displayName: string;
  role: AuthUser['role'];
  projectIds: string[];
  disabled: boolean;
  mustChangePassword: boolean;
}

interface StandaloneAuthStatus {
  bootstrapRequired: boolean;
  authenticated: boolean;
  bootstrapCodeRequired?: boolean;
  user?: StandaloneAuthUser | null;
  secondFactorEnrollmentRequired?: boolean;
}

interface StandaloneAuthSession {
  status: StandaloneAuthStatus;
  recoveryCode?: string;
}

function normalizeStatus(response: AuthStatus | StandaloneAuthStatus): AuthStatus {
  if ('profile' in response) return response;
  const user = response.user;
  return {
    profile: 'networked', standaloneTaskServer: true, bootstrapRequired: response.bootstrapRequired,
    authenticated: response.authenticated,
    bootstrapCodeRequired: response.bootstrapRequired && response.bootstrapCodeRequired === true,
    secondFactorEnrollmentRequired: response.secondFactorEnrollmentRequired === true,
    user: user ? {
      id: user.userId, username: user.username, displayName: user.displayName,
      role: user.role, projects: user.projectIds ?? [], disabled: user.disabled,
      mustChangePassword: user.mustChangePassword, hasPasskey: user.hasPasskey, hasFactor: user.hasFactor,
    } : null,
  };
}

function normalizeSession(response: AuthStatus | StandaloneAuthSession): AuthStatus {
  return 'status' in response ? normalizeStatus(response.status) : normalizeStatus(response);
}

/** AGT-3668: the one sentence a Product session sees when it has no project. */
export const PRODUCT_NO_PROJECT_MESSAGE = 'You have no project yet; ask a workspace owner to add you to one.';

/** What the phone reader remembers per document on this device (AGT-5396). */
export const MOBILE_READING_STORAGE_KEY = 'atp.studio.mobile.reading.v1';
/** Answers to Dossier questions that are not sent yet. */
export const DECISION_DRAFTS_STORAGE_KEY = 'atp.workbench-decision-drafts.v1';
/** The registration for push messages and its settings (AGT-5447). */
export const MOBILE_MESSAGES_STORAGE_KEY = 'atp.studio.mobile.messages';
/** The person the entries above belong to. */
export const STORAGE_PERSON_KEY = 'atp.studio.person';

/** Deletes what this browser keeps for one person in local storage (AGT-5399). The phone copy deletes itself. */
export function deletePersonalStorage(): void {
  for (const key of [MOBILE_READING_STORAGE_KEY, DECISION_DRAFTS_STORAGE_KEY, MOBILE_MESSAGES_STORAGE_KEY, STORAGE_PERSON_KEY]) {
    try { localStorage.removeItem(key); } catch { /* Storage blocked: nothing was kept. */ }
  }
}

/** Ending the push subscription may not hold up a sign-out for longer. */
const END_PUSH_LIMIT_MS = 3000;

function refused(error: unknown): boolean {
  return error instanceof HttpErrorResponse && [401, 403, 404].includes(error.status);
}

/** Credential-free browser auth state shared with the 401 response interceptor. */
@Injectable({ providedIn: 'root' })
export class AuthSessionState {
  /** The dialog whose confirmation the session holds; Studio keeps one at a time. */
  readonly stepUpHolder = signal<object | null>(null);
  readonly waitingForDevice = signal(false);
  /** The person signed out, or another person signed in; an expired session does not count. */
  readonly signedOut = new Subject<void>();
  private signInCount = 0;
  get signInRevision(): number { return this.signInCount; }
  readonly status = signal<AuthStatus | null>(null);
  readonly loading = signal(true);
  /** The server answered who is signed in, or refused to; a lost connection is no answer. */
  readonly answered = signal(false);
  private readonly restored = signal<AuthStatus | null>(null);
  /** The status comes from the server, not from the copy on this device. */
  readonly confirmed = computed(() => this.status() !== null && this.status() !== this.restored());
  /** One-time owner recovery code; memory only until the owner acknowledges custody. */
  readonly ownerRecoveryCode = signal<string | null>(null);
  readonly factorRecommendation = signal(false);
  readonly studioAllowed = computed(() => {
    const status = this.status();
    // public-demo-readonly has no sign-in flow at all - every visitor is an
    // anonymous, unauthenticated read-only viewer by design (W34 §8 S4). The
    // server edge (PublicDemoEdgeMiddleware) is the actual boundary; letting
    // the shell render here is what makes the demo browsable in the first
    // place.
    return !this.ownerRecoveryCode() && !this.factorRecommendation() && !status?.restoreNotice && (status?.profile === 'local'
      || status?.profile === 'public-demo-readonly'
      || (status?.authenticated === true && !status.user?.mustChangePassword && !status.secondFactorEnrollmentRequired));
  });
  readonly networkedAuthenticated = computed(() => {
    const status = this.status();
    return status?.profile === 'networked' && status.authenticated === true;
  });
  /** The person may use pages for the Owner: the local profile has no roles, and the server decides as well. */
  readonly owner = computed(() => {
    const status = this.status();
    return status?.profile === 'local' || (this.networkedAuthenticated() && status?.user?.role === 'owner');
  });
  /** AGT-3668: the session holds the Product (contributor) role. */
  readonly productSession = computed(() => this.status()?.user?.role === 'contributor');
  /**
   * AGT-3668: a signed-in account that holds no project. Removing a Product
   * user's last project binding leaves no role at all, which the session
   * summary reports as a viewer without projects; an owner always sees all.
   */
  readonly withoutProject = computed(() => {
    const user = this.status()?.authenticated ? this.status()?.user : null;
    return !!user && user.role !== 'owner' && (user.projects?.length ?? 0) === 0;
  });

  /** AGT-5399: start with the session this device remembers until the server answers. */
  restore(status: AuthStatus): void {
    if (this.answered() || this.status() !== null) return;
    this.restored.set(status);
    this.status.set(status);
  }

  startSession(status: AuthStatus): void {
    this.signInCount++;
    this.status.set(status);
  }

  expireNetworkedSession(): void {
    const status = this.status();
    if (status?.profile !== 'networked' || !status.authenticated) return;
    this.status.set({
      profile: 'networked',
      bootstrapRequired: status.bootstrapRequired,
      bootstrapCodeRequired: status.bootstrapCodeRequired,
      authenticated: false,
      user: null,
    });
  }
}

@Injectable({ providedIn: 'root' })
export class AuthService {
  private readonly http = inject(HttpClient);
  private readonly session = inject(AuthSessionState);
  private readonly push = inject(PushSubscriptionService);
  private authRoot = '/api/v1/studio/auth';
  readonly status = this.session.status;
  readonly loading = this.session.loading;
  readonly studioAllowed = this.session.studioAllowed;
  readonly networkedAuthenticated = this.session.networkedAuthenticated;
  readonly ownerRecoveryCode = this.session.ownerRecoveryCode;
  readonly factorRecommendation = this.session.factorRecommendation;

  acknowledgeRestoreNotice(archiveId: string): Observable<void> {
    return this.http.post<void>('/api/auth/restore-notice/acknowledge', { archiveId }).pipe(tap(() => {
      this.status.update(status => status ? { ...status, restoreNotice: null } : status);
    }));
  }

  acknowledgeRecoveryCode(): void { this.ownerRecoveryCode.set(null); }

  initialize(): void {
    this.loading.set(true);
    this.http.get<AuthStatus>('/api/auth/status').subscribe({
      next: status => {
        if (status.profile === 'networked') {
          this.authRoot = '/api/auth';
          this.settle(normalizeStatus(status));
        } else this.loadStandaloneStatus(status);
      },
      error: error => this.loadStandaloneStatus(null, refused(error)),
    });
  }

  /** Refresh the networked user's current binding projection after a refused board read. */
  refreshAccessStatus(): Observable<AuthStatus> {
    const url = this.status()?.standaloneTaskServer ? '/api/v1/studio/auth/status' : '/api/auth/status';
    return this.http.get<AuthStatus | StandaloneAuthStatus>(url).pipe(
      map(normalizeStatus),
      tap(status => this.settle(status)),
    );
  }

  private settle(status: AuthStatus | null): void {
    this.session.answered.set(true);
    this.status.set(status);
    this.loading.set(false);
  }

  private loadStandaloneStatus(localStatus: AuthStatus | null, wasRefused = false): void {
    this.http.get<AuthStatus | StandaloneAuthStatus>('/api/v1/studio/auth/status').subscribe({
      next: status => this.settle(normalizeStatus(status)),
      error: error => {
        if (localStatus || wasRefused || refused(error)) this.settle(localStatus);
        // Nobody answered: a session restored from this device stays until somebody does.
        else this.loading.set(false);
      },
    });
  }

  login(username: string, password: string, secondFactorCode?: string): Observable<AuthStatus> {
    return this.http.post<AuthStatus | StandaloneAuthSession>(`${this.authRoot}/login`, { username, password, secondFactorCode })
      .pipe(map(normalizeSession), tap(status => this.session.startSession(status)));
  }

  passkeyLoginOptions(username: string): Observable<PasskeyOptions> {
    return this.http.post<PasskeyOptions>(`${this.authRoot}/passkeys/assertion-options`, { username });
  }

  loginWithPasskey(username: string, password: string, passkey: PasskeyAssertion): Observable<AuthStatus> {
    return this.http.post<AuthStatus | StandaloneAuthSession>(`${this.authRoot}/login`, { username, password, passkey })
      .pipe(map(normalizeSession), tap(status => this.session.startSession(status)));
  }

  passkeyRegistrationOptions(): Observable<PasskeyOptions> {
    return sendConfirmed<PasskeyOptions>(this.http, this.enrollmentRequest('passkey'));
  }

  registerPasskey(passkey: PasskeyRegistration): Observable<{ recoveryCodes: string[] }> {
    return this.http.post<{ recoveryCodes: string[] }>(`${this.authRoot}/passkeys/register`, passkey).pipe(
      tap(() => this.status.update(status => status?.user
        ? { ...status, user: { ...status.user, hasPasskey: true, hasFactor: true } } : status)),
    );
  }

  /** Confirms one action with a fresh second factor; the confirmation admits only the request of `target`, once. */
  async verifyStepUp(factor: { code: string } | { passkey: true }, target: StepUpTarget): Promise<void> {
    const purpose = stepUpPurpose(target);
    if ('code' in factor) {
      const code = factor.code.trim();
      if (!code) throw new Error('Enter an authenticator or recovery code.');
      await firstValueFrom(this.stepUp({ code, purpose }));
      return;
    }
    if (!this.status()?.user?.hasPasskey) throw new Error('No passkey is registered. Enter an authenticator or recovery code.');
    const options = await firstValueFrom(this.passkeyStepUpOptions(purpose));
    const proof = await getPasskey(options);
    await firstValueFrom(this.stepUp({ passkey: proof }));
  }

  passkeyStepUpOptions(purpose: StepUpPurpose, authRoot = this.authRoot): Observable<PasskeyOptions> {
    return this.http.post<PasskeyOptions>(`${authRoot}/passkeys/step-up-options`, { purpose });
  }

  /** A code names its purpose; a passkey answers a challenge that already carries it. */
  stepUp(factor: { code: string; purpose: StepUpPurpose } | { passkey: PasskeyAssertion }, authRoot = this.authRoot): Observable<unknown> {
    return this.http.post(`${authRoot}/step-up`, factor);
  }

  finishFactorEnrollment(): void {
    this.status.update(status => status ? { ...status, secondFactorEnrollmentRequired: false } : status);
    this.factorRecommendation.set(false);
  }

  dismissFactorRecommendation(): void { this.factorRecommendation.set(false); }

  previewInvitation(token: string): Observable<InvitationPreview> {
    return this.http.get<InvitationPreview>(
      `/api/v1/studio/auth/invite/preview?token=${encodeURIComponent(token)}`);
  }

  listSessions(userId?: string | null): Observable<AuthSessionSummary[]> {
    const path = userId ? `/users/${encodeURIComponent(userId)}/sessions` : '/sessions';
    return this.http.get<AuthSessionSummary[]>(`${this.authRoot}${path}`);
  }

  revokeSession(id: string, userId?: string | null): Observable<unknown> {
    return sendConfirmed(this.http, this.revocationRequest(userId, id));
  }

  revokeOtherSessions(userId?: string | null): Observable<unknown> {
    return sendConfirmed(this.http, this.revocationRequest(userId));
  }

  /** The request that revokes one session, or every other one when `id` is absent. */
  revocationRequest(userId?: string | null, id?: string): StepUpRequestContent {
    const root = this.authRoot + (userId ? `/users/${encodeURIComponent(userId)}/sessions` : '/sessions');
    return id ? { method: 'DELETE', url: `${root}/${encodeURIComponent(id)}` } : { method: 'POST', url: `${root}/revoke-others`, body: {} };
  }

  /** The request that starts the setup of a new factor. */
  enrollmentRequest(kind: 'totp' | 'passkey'): StepUpRequestContent {
    return { method: 'POST', url: this.authRoot + (kind === 'totp' ? '/totp/start' : '/passkeys/register-options'), body: {} };
  }

  beginTotp(): Observable<{ secret: string }> {
    return sendConfirmed<{ secret: string }>(this.http, this.enrollmentRequest('totp'));
  }

  confirmTotp(code: string): Observable<{ recoveryCodes: string[] }> {
    return this.http.post<{ recoveryCodes: string[] }>(`${this.authRoot}/totp/confirm`, { code });
  }

  acceptInvitation(token: string, newPassword: string): Observable<AuthStatus> {
    return this.http.post<AuthStatus | StandaloneAuthSession>('/api/v1/studio/auth/invite/accept', { token, newPassword })
      .pipe(map(normalizeSession), tap(status => {
        this.session.startSession(status);
        if (!status.secondFactorEnrollmentRequired) this.factorRecommendation.set(true);
      }));
  }

  bootstrap(username: string, password: string, displayName: string, bootstrapCode?: string): Observable<AuthStatus> {
    return this.http.post<AuthStatus | StandaloneAuthSession>(`${this.authRoot}/bootstrap`,
      { username, password, displayName, ...(bootstrapCode ? { bootstrapCode } : {}) })
      .pipe(tap(response => {
        if ('recoveryCode' in response && response.recoveryCode)
          this.ownerRecoveryCode.set(response.recoveryCode);
      }), map(normalizeSession), tap(status => this.session.startSession(status)));
  }

  changePassword(currentPassword: string, newPassword: string): Observable<AuthUser> {
    return this.http.post<AuthUser | StandaloneAuthUser>(`${this.authRoot}/change-password`, { currentPassword, newPassword })
      .pipe(map(user => 'userId' in user ? {
        id: user.userId, username: user.username, displayName: user.displayName,
        role: user.role, projects: user.projectIds ?? [], disabled: user.disabled,
        mustChangePassword: user.mustChangePassword, hasPasskey: user.hasPasskey, hasFactor: user.hasFactor,
      } : user), tap((user) => {
        const status = this.status();
        if (status) this.status.set({ ...status, authenticated: true, user });
      }));
  }

  logout(): Observable<void> {
    const signOut = defer(() => this.http.post<void>(`${this.authRoot}/logout`, {}));
    // A signed-out browser must not show messages, also when the desktop signs out (AGT-5447).
    const ended = this.push.supported
      ? defer(() => this.push.end()).pipe(timeout(END_PUSH_LIMIT_MS), catchError(() => of(undefined))) : of(undefined);
    return ended.pipe(switchMap(() => signOut),
      tap(() => {
        // Here and not in the phone view, so a sign-out on the desktop deletes it too.
        deletePersonalStorage();
        this.session.signedOut.next();
        this.session.expireNetworkedSession();
      }));
  }
}
