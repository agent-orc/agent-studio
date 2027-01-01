import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { ChangeDetectionStrategy, Component, computed, inject, OnInit, signal } from '@angular/core';
import { DomSanitizer } from '@angular/platform-browser';
import { FormsModule } from '@angular/forms';
import { HttpErrorResponse } from '@angular/common/http';
import { Observable, firstValueFrom } from 'rxjs';
import { AuthService, type InvitationPreview } from '../../services/auth.service';
import { createPasskey, getPasskey } from '../../services/webauthn';
import { totpProvisioningUri, totpQrDataUrl } from '../../services/totp-provisioning';
export { AuthService } from '../../services/auth.service';

/** Shown when a gate request never reached the server. */
export const AUTH_GATE_RECONNECTING = 'Studio is reconnecting; try again.';

/**
 * The text for a failed gate request. Status 0 means the server never answered:
 * the offline guard refused the request, or the network failed. Say so instead
 * of blaming the code or password the user typed.
 */
export function authGateFailure(error: unknown, fallback: string): string {
  if (error instanceof HttpErrorResponse && error.status === 0) return AUTH_GATE_RECONNECTING;
  if (error instanceof HttpErrorResponse && error.error?.code === 'invalid-second-factor')
    return 'The authenticator code is invalid.';
  if (error instanceof HttpErrorResponse) return error.error?.message ?? fallback;
  return error instanceof Error ? error.message : fallback;
}

@Component({
  selector: 'app-auth-gate',
  imports: [StatusIndicatorComponent, FormsModule],
  templateUrl: './auth-gate.html',
  styleUrl: './auth-gate.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AuthGateComponent implements OnInit {
  readonly auth = inject(AuthService);
  private readonly sanitizer = inject(DomSanitizer);
  readonly inviteToken = new URLSearchParams(window.location.search).get('invite');
  username = '';
  displayName = '';
  password = '';
  bootstrapCode = '';
  newPassword = '';
  secondFactorCode = '';
  readonly totpSecret = signal('');
  readonly totpUri = signal('');
  readonly totpLink = computed(() => this.sanitizer.bypassSecurityTrustUrl(this.totpUri()));
  readonly totpQr = signal('');
  readonly recoveryCodes = signal<string[]>([]);
  readonly submitting = signal(false);
  readonly error = signal('');
  readonly invitation = signal<InvitationPreview | null>(null);
  readonly invitationExpiry = signal('');
  readonly invitationLoading = signal(false);

  ngOnInit(): void {
    if (!this.inviteToken) return;
    this.invitationLoading.set(true);
    this.auth.previewInvitation(this.inviteToken).subscribe({
      next: preview => {
        this.invitation.set(preview);
        this.invitationExpiry.set(new Intl.DateTimeFormat('en-GB', {
          day: 'numeric', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit',
          hour12: false, timeZone: 'UTC',
        }).format(new Date(preview.expiresAt)) + ' UTC');
        this.invitationLoading.set(false);
      },
      error: error => { this.error.set(authGateFailure(error, 'Invitation is invalid or expired.')); this.invitationLoading.set(false); },
    });
  }
  readonly bootstrapErrors = signal<Partial<Record<string, string[]>>>({});

  submit(): void {
    const status = this.auth.status();
    if ((status?.secondFactorEnrollmentRequired || this.auth.factorRecommendation()) && !status?.user?.mustChangePassword) {
      this.confirmTotp();
      return;
    }
    this.error.set('');
    this.bootstrapErrors.set({});
    if (status?.bootstrapRequired && !this.inviteToken) {
      const errors: Record<string, string[]> = {};
      const username = this.username.trim();
      if (!/^[\p{L}\p{N}._-]{3,64}$/u.test(username))
        errors['username'] = ['Username must be 3 to 64 letters, digits, dots, underscores, or hyphens.'];
      const passwordErrors: string[] = [];
      if (this.password.length < 12 || this.password.length > 128)
        passwordErrors.push('Password must be 12 to 128 characters.');
      if (username && this.password.toLowerCase().includes(username.toLowerCase()))
        passwordErrors.push('Password must not contain the username.');
      if (passwordErrors.length) errors['password'] = passwordErrors;
      if (status.bootstrapCodeRequired && !this.bootstrapCode.trim())
        errors['bootstrapCode'] = ['Installer owner code is required.'];
      if (Object.keys(errors).length) { this.bootstrapErrors.set(errors); return; }
    }
    this.submitting.set(true);
    this.error.set('');
    const request: Observable<unknown> = this.inviteToken
      ? this.auth.acceptInvitation(this.inviteToken, this.newPassword)
      : status?.bootstrapRequired
      ? this.auth.bootstrap(this.username, this.password, this.displayName, this.bootstrapCode)
      : status?.user?.mustChangePassword
        ? this.auth.changePassword(this.password, this.newPassword)
        : this.auth.login(this.username, this.password, this.secondFactorCode);
    request.subscribe({
      next: () => {
        if (this.inviteToken) window.history.replaceState(null, '', window.location.pathname + window.location.hash);
        this.password = ''; this.newPassword = ''; this.bootstrapCode = ''; this.secondFactorCode = ''; this.submitting.set(false);
      },
      error: (error: unknown) => {
        if (status?.bootstrapRequired && error instanceof HttpErrorResponse && error.error?.errors)
          this.bootstrapErrors.set(error.error.errors);
        this.error.set(authGateFailure(error, 'Sign-in failed.'));
        this.submitting.set(false);
      },
    });
  }

  beginTotp(): void {
    this.submitting.set(true);
    this.error.set('');
    this.auth.beginTotp().subscribe({
      next: result => {
        this.totpSecret.set(result.secret);
        const uri = totpProvisioningUri(result.secret, this.auth.status()?.user?.username ?? this.username);
        this.totpUri.set(uri);
        void totpQrDataUrl(uri).then(qr => this.totpQr.set(qr)).catch(() => this.error.set('QR code could not be created. Use the link or secret.'));
        this.submitting.set(false);
      },
      error: (error: unknown) => { this.error.set(authGateFailure(error, 'Authenticator setup failed.')); this.submitting.set(false); },
    });
  }

  private confirmTotp(): void {
    this.submitting.set(true);
    this.error.set('');
    this.auth.confirmTotp(this.secondFactorCode).subscribe({
      next: result => { this.recoveryCodes.set(result.recoveryCodes); this.secondFactorCode = ''; this.submitting.set(false); },
      error: (error: unknown) => {
        this.error.set(error instanceof HttpErrorResponse && error.status === 400
          ? 'The authenticator code is invalid.'
          : authGateFailure(error, 'Authenticator verification failed.'));
        this.submitting.set(false);
      },
    });
  }

  acknowledgeFactorRecoveryCodes(): void {
    this.recoveryCodes.set([]);
    this.auth.finishFactorEnrollment();
  }

  skipRecommendedFactor(): void { this.auth.dismissFactorRecommendation(); }

  async registerPasskey(): Promise<void> {
    this.submitting.set(true);
    this.error.set('');
    try {
      const options = await firstValueFrom(this.auth.passkeyRegistrationOptions());
      const proof = await createPasskey(options);
      const result = await firstValueFrom(this.auth.registerPasskey(proof));
      this.recoveryCodes.set(result.recoveryCodes);
    } catch (error) {
      this.error.set(authGateFailure(error, 'Passkey setup failed.'));
    } finally { this.submitting.set(false); }
  }

  async signInWithPasskey(): Promise<void> {
    this.submitting.set(true);
    this.error.set('');
    try {
      const options = await firstValueFrom(this.auth.passkeyLoginOptions(this.username));
      const proof = await getPasskey(options);
      await firstValueFrom(this.auth.loginWithPasskey(this.username, this.password, proof));
      this.password = '';
    } catch (error) {
      this.error.set(authGateFailure(error, 'Passkey sign-in failed.'));
    } finally { this.submitting.set(false); }
  }

  acknowledgeRecoveryCode(): void { this.auth.acknowledgeRecoveryCode(); }

  reviewRestoreNotice(archiveId: string): void {
    this.submitting.set(true);
    this.error.set('');
    this.auth.acknowledgeRestoreNotice(archiveId).subscribe({
      next: () => {
        window.location.hash = '#/workspace/settings/access?section=people';
        this.submitting.set(false);
      },
      error: (error: unknown) => {
        this.error.set(authGateFailure(error, 'Could not acknowledge the restore notice.'));
        this.submitting.set(false);
      },
    });
  }
}
