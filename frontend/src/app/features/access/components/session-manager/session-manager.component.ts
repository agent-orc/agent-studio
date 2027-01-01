import { ConfirmingDevicesService } from '../../services/confirming-devices.service';
import { OwnerStepUpComponent } from '../../../../components/owner-step-up/owner-step-up';
import { DatePipe } from '@angular/common';
import { needsStepUp, stepUpMessage } from '../../../../services/step-up-error';
import { ChangeDetectionStrategy, Component, OnDestroy, OnInit, computed, inject, input, signal } from '@angular/core';
import { DomSanitizer } from '@angular/platform-browser';
import { firstValueFrom } from 'rxjs';
import { AuthService, type AuthSessionSummary } from '../../../../services/auth.service';
import { STEP_UP_ACTIONS, type StepUpTarget } from '../../../../models/step-up.model';
import { createPasskey } from '../../../../services/webauthn';
import { totpProvisioningUri, totpQrDataUrl } from '../../../../services/totp-provisioning';

@Component({
  selector: 'app-session-manager',
  standalone: true,
  imports: [OwnerStepUpComponent, DatePipe],
  templateUrl: './session-manager.component.html',
  styleUrl: './session-manager.component.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class SessionManagerComponent implements OnInit, OnDestroy {
  private readonly auth = inject(AuthService);
  readonly devices = inject(ConfirmingDevicesService, { optional: true });
  private readonly sanitizer = inject(DomSanitizer);
  readonly userId = input<string | null>(null);
  readonly recoveryMode = input(false);
  readonly watchNotices = input(false);
  /** False when another control (the desktop account menu) opens the panel. */
  readonly showToggle = input(true);
  readonly open = signal(false);
  readonly busy = signal(false);
  readonly error = signal('');
  readonly sessions = signal<AuthSessionSummary[]>([]);
  readonly totpSecret = signal('');
  readonly totpUri = signal('');
  readonly totpLink = computed(() => this.sanitizer.bypassSecurityTrustUrl(this.totpUri()));
  readonly totpQr = signal('');
  readonly totpCode = signal('');
  readonly recoveryCodes = signal<string[]>([]);
  readonly factorNotice = signal('');
  readonly notice = signal(false);
  readonly verifying = signal(false);
  readonly pendingEnrollment = signal<'totp' | 'passkey' | null>(null);
  readonly enrollmentAuthorized = signal(false);
  readonly pendingRevocation = signal<{ id?: string } | null>(null);
  /** The revocation or factor setup the dialog names and confirms. */
  readonly revocation = computed<StepUpTarget | null>(() => {
    const pending = this.pendingRevocation();
    if (!pending) return null;
    const session = this.sessions().find(entry => this.sessionId(entry) === pending.id);
    return {
      ...this.auth.revocationRequest(this.userId(), pending.id), action: STEP_UP_ACTIONS.sessionRevoke,
      sentence: pending.id ? `You confirm: revoke the session on ${session?.device || 'an unknown device'}.`
        : 'You confirm: revoke all other sessions of this user.',
    };
  });
  readonly enrollment = computed<StepUpTarget | null>(() => {
    const kind = this.pendingEnrollment();
    return kind && {
      ...this.auth.enrollmentRequest(kind),
      action: kind === 'totp' ? STEP_UP_ACTIONS.authenticatorAdd : STEP_UP_ACTIONS.passkeyAdd,
      sentence: `You confirm: add ${kind === 'totp' ? 'an authenticator' : 'a passkey'} to your account.`,
    };
  });
  private readonly noticed = new Set<string>();
  private poll: ReturnType<typeof setInterval> | null = null;

  ngOnInit(): void {
    if (!this.watchNotices()) return;
    void this.load();
    this.poll = setInterval(() => { void this.load(); }, 30_000);
  }

  ngOnDestroy(): void {
    if (this.poll) clearInterval(this.poll);
  }

  dismissNotice(): void { this.notice.set(false); }

  async toggle(): Promise<void> {
    this.open.update(value => !value);
    if (this.open()) {
      if (!this.userId()) void this.devices?.load();
      await this.load();
    } else this.devices?.pending.set(null);
  }

  async load(): Promise<void> {
    this.busy.set(true);
    this.error.set('');
    try {
      const response = await firstValueFrom(this.auth.listSessions(this.userId()));
      const sessions = Array.isArray(response) ? response : [];
      this.sessions.set(sessions);
      if (this.watchNotices()) {
        const current = sessions.find(session => session.current);
        for (const session of sessions) {
          const id = this.sessionId(session);
          if (!session.current && current && session.createdAt > current.createdAt && !this.noticed.has(id)) {
            this.notice.set(true);
            this.noticed.add(id);
          }
        }
      }
    }
    catch { this.error.set('Sessions could not be loaded.'); }
    finally { this.busy.set(false); }
  }

  async revoke(id: string): Promise<void> {
    if (this.userId()) { this.pendingRevocation.set({ id }); return; }
    await this.performRevocation(id);
  }

  private async performRevocation(id?: string): Promise<void> {
    this.busy.set(true);
    try {
      if (id) await firstValueFrom(this.auth.revokeSession(id, this.userId()));
      else await firstValueFrom(this.auth.revokeOtherSessions(this.userId()));
      this.pendingRevocation.set(null);
      await this.load();
    } catch (failure) { this.error.set(stepUpMessage(failure, 'Sessions could not be revoked. Verify again and retry.')); }
    finally { this.busy.set(false); }
  }

  async revokeOthers(): Promise<void> {
    if (this.userId()) { this.pendingRevocation.set({}); return; }
    await this.performRevocation();
  }

  async confirmStepUp(): Promise<void> {
    const action = this.pendingRevocation();
    if (action) await this.performRevocation(action.id);
  }

  sessionId(session: AuthSessionSummary): string { return session.id ?? session.sessionId ?? ''; }

  async completeConfirmedEnrollment(kind: 'totp' | 'passkey'): Promise<void> {
    this.open.set(true);
    this.pendingEnrollment.set(kind);
    await this.confirmEnrollmentStepUp();
  }

  async requestEnrollment(kind: 'totp' | 'passkey'): Promise<void> {
    if (this.auth.status()?.user?.hasFactor && !this.auth.status()?.recoveryEnrollmentAllowed
        && !this.enrollmentAuthorized()) {
      this.pendingEnrollment.set(kind);
      return;
    }
    if (kind === 'totp') await this.beginTotp();
    else await this.addPasskey();
  }

  async confirmEnrollmentStepUp(): Promise<void> {
    const kind = this.pendingEnrollment();
    if (!kind) return;
    this.enrollmentAuthorized.set(true);
    this.pendingEnrollment.set(null);
    if (kind === 'totp') await this.beginTotp();
    else await this.addPasskey();
  }

  async beginTotp(): Promise<void> {
    this.busy.set(true);
    this.error.set('');
    try {
      const secret = (await firstValueFrom(this.auth.beginTotp())).secret;
      this.totpSecret.set(secret);
      const uri = totpProvisioningUri(secret, this.auth.status()?.user?.username ?? 'account');
      this.totpUri.set(uri);
      this.totpQr.set(await totpQrDataUrl(uri).catch(() => ''));
    }
    catch (error) {
      if (this.stepUpExpired(error)) { this.pendingEnrollment.set('totp'); this.enrollmentAuthorized.set(false); }
      this.error.set(this.stepUpExpired(error) ? 'Verify your current factor again.' : stepUpMessage(error, 'Authenticator setup could not start.'));
    }
    finally { this.busy.set(false); }
  }

  async confirmTotp(): Promise<void> {
    this.busy.set(true);
    this.error.set('');
    try {
      this.recoveryCodes.set((await firstValueFrom(this.auth.confirmTotp(this.totpCode()))).recoveryCodes);
      this.totpSecret.set('');
      this.totpUri.set('');
      this.totpQr.set('');
      this.totpCode.set('');
      this.factorNotice.set('New authenticator registered. Store the new recovery codes.');
      this.enrollmentAuthorized.set(false);
      this.auth.initialize();
    } catch (error) {
      if (this.stepUpExpired(error)) {
        this.pendingEnrollment.set('totp');
        this.enrollmentAuthorized.set(false);
      }
      this.error.set(this.stepUpExpired(error) ? 'Verify your current factor again.' : 'The authenticator code is invalid.');
    }
    finally { this.busy.set(false); }
  }

  async addPasskey(): Promise<void> {
    this.busy.set(true);
    this.error.set('');
    try {
      const options = await firstValueFrom(this.auth.passkeyRegistrationOptions());
      const proof = await createPasskey(options);
      this.recoveryCodes.set((await firstValueFrom(this.auth.registerPasskey(proof))).recoveryCodes);
      this.factorNotice.set('New passkey registered.');
      this.enrollmentAuthorized.set(false);
      this.auth.initialize();
    } catch (error) {
      if (this.stepUpExpired(error)) { this.pendingEnrollment.set('passkey'); this.enrollmentAuthorized.set(false); }
      this.error.set(this.stepUpExpired(error) ? 'Verify your current factor again.'
        : stepUpMessage(error, error instanceof Error ? error.message : 'Passkey setup failed.'));
    }
    finally { this.busy.set(false); }
  }

  private stepUpExpired(error: unknown): boolean {
    return needsStepUp(error);
  }
}
