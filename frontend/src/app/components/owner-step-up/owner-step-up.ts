import { ChangeDetectionStrategy, Component, computed, inject, input, output, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { HttpErrorResponse } from '@angular/common/http';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { AuthService, AuthSessionState } from '../../services/auth.service';
import { stepUpMessage } from '../../services/step-up-error';

@Component({
  selector: 'app-owner-step-up',
  imports: [PendingButtonDirective],
  templateUrl: './owner-step-up.html',
  styleUrl: './owner-step-up.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class OwnerStepUpComponent {
  private readonly auth = inject(AuthService);
  readonly hasPasskey = computed(() => this.auth.status()?.user?.hasPasskey === true);
  readonly disabled = input(false);
  readonly codeLabel = input('Verify code');
  readonly inputTestId = input<string>();
  /** The status after a verified factor; a page whose action needs more than the factor names the next step here. */
  readonly acceptedText = input('Verification completed.');
  readonly verified = output<void>();
  readonly pendingChange = output<boolean>();
  readonly code = signal('');
  readonly pending = signal<'code' | 'passkey' | null>(null);
  readonly error = signal('');
  readonly accepted = signal(false);

  constructor() {
    inject(AuthSessionState).stepUpRequired.pipe(takeUntilDestroyed()).subscribe(() => this.accepted.set(false));
  }

  async verify(method: 'code' | 'passkey'): Promise<void> {
    if (this.disabled() || this.pending()) return;
    const code = this.code().trim();
    if (method === 'code' ? !code : !this.hasPasskey()) return;
    this.pending.set(method);
    this.pendingChange.emit(true);
    this.error.set('');
    this.accepted.set(false);
    try {
      await this.auth.verifyStepUp(method === 'code' ? { code } : { passkey: true });
      this.code.set('');
      this.accepted.set(true);
      this.verified.emit();
    } catch (failure) {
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
