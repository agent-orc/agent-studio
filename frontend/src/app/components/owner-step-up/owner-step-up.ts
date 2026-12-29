import { ChangeDetectionStrategy, Component, computed, inject, input, output, signal } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { stepUpPurpose, type StepUpTarget } from '../../models/step-up.model';
import { AuthService, AuthSessionState } from '../../services/auth.service';
import { stepUpMessage } from '../../services/step-up-error';

/**
 * Asks for a second factor for one named action (AGT-5464). The sentence says
 * what the person confirms, and the confirmation admits only that request:
 * when its content changes, the dialog asks again. A projected button, such as
 * Cancel, stands in the row of the dialog's own buttons.
 */
@Component({
  selector: 'app-owner-step-up',
  imports: [PendingButtonDirective],
  templateUrl: './owner-step-up.html',
  styleUrl: './owner-step-up.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class OwnerStepUpComponent {
  private readonly auth = inject(AuthService);
  private readonly session = inject(AuthSessionState);
  readonly hasPasskey = computed(() => this.auth.status()?.user?.hasPasskey === true);
  /** The action to confirm; null while the page has no complete request to confirm yet. */
  readonly purpose = input.required<StepUpTarget | null>();
  /** Shown instead of the action while `purpose` is null. */
  readonly missingText = input('Complete the entries first. Your confirmation is given for exactly them.');
  readonly disabled = input(false);
  readonly securityKeyOnly = input(false);
  readonly codeLabel = input('Verify code');
  readonly inputTestId = input<string>();
  /** The status after a verified factor; a page whose action needs more than the factor names the next step here. */
  readonly acceptedText = input('Verification completed.');
  readonly verified = output<void>();
  readonly pendingChange = output<boolean>();
  readonly code = signal('');
  readonly pending = signal<'code' | 'passkey' | null>(null);
  readonly error = signal('');
  /** The content of the last verified request. */
  readonly confirmed = signal<string | null>(null);
  private readonly content = computed(() => {
    const target = this.purpose();
    return target ? JSON.stringify(stepUpPurpose(target)) : null;
  });
  readonly accepted = computed(() => this.confirmed() !== null && this.confirmed() === this.content()
    && this.session.stepUpHolder() === this);
  readonly blocked = computed(() => this.disabled() || !!this.pending() || !this.purpose());

  async verify(method: 'code' | 'passkey'): Promise<void> {
    const target = this.purpose();
    const content = this.content();
    if (!target || this.blocked()) return;
    const code = this.code().trim();
    if (method === 'code' ? this.securityKeyOnly() || !code : !this.hasPasskey()) return;
    this.pending.set(method);
    this.pendingChange.emit(true);
    this.error.set('');
    this.confirmed.set(null);
    try {
      await this.auth.verifyStepUp(method === 'code' ? { code } : { passkey: true }, target);
      this.code.set('');
      if (content !== this.content()) {
        this.error.set('The action changed while you verified. Check it and verify again.');
        return;
      }
      this.confirmed.set(content);
      this.session.stepUpHolder.set(this);
      this.verified.emit();
    } catch (failure) {
      if (this.securityKeyOnly()) {
        this.error.set('Security key verification failed or was cancelled. Use your registered security key and try again.');
        return;
      }
      const fallback = method === 'code' ? 'Verification failed. Check the connection and retry.'
        : 'No passkey was available or verification was cancelled. Choose your registered passkey or enter a code.';
      this.error.set(stepUpMessage(failure, failure instanceof Error && !(failure instanceof HttpErrorResponse)
        && !(failure instanceof DOMException) ? failure.message + ' Try again or enter a code.' : fallback));
    } finally {
      this.pending.set(null);
      this.pendingChange.emit(false);
    }
  }
}
