import { afterNextRender, ChangeDetectionStrategy, Component, computed, DestroyRef, inject, Injector, input, linkedSignal, output, signal } from '@angular/core';
import { ErrorDialogRefusalOverride, ErrorDialogState } from '../../models/error-dialog.model';
import { ModalStackService } from '../../services/modal-stack.service';
import { DialogComponent } from '../dialog/dialog.component';
import { DisclosureMarkerComponent } from '../disclosure-marker/disclosure-marker.component';

/**
 * Error overlay used by the global ErrorDialogService. The parent
 * watches `errorDialog.activeError()` and renders this component when
 * an error is present. An expected refusal (AGT-3624) renders its plain
 * sentence and next action, with the raw payload behind Technical details.
 * A refusal with an override (AGT-5128) offers it in place behind a
 * one-line written reason; the caller's request answers in plain words.
 */
@Component({
  selector: 'sui-error-dialog, app-error-dialog',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DialogComponent, DisclosureMarkerComponent],
  templateUrl: './error-dialog.component.html',
  styleUrl: './error-dialog.component.scss',
})
export class ErrorDialogComponent {
  readonly error = input.required<ErrorDialogState>();
  readonly canOpenCliConfig = input(false);
  readonly copyButtonLabel = input<string>('Copy details');

  readonly closeRequest = output<void>();
  readonly copyRequest = output<void>();
  readonly openCliConfig = output<void>();

  /** Technical details of a refusal start collapsed. */
  readonly technicalOpen = signal(false);

  /** AGT-5128: the override of the shown refusal; its form state resets with it. */
  readonly override = computed(() => this.error().refusal?.override ?? null);
  readonly overrideOpen = linkedSignal({ source: this.override, computation: () => false });
  readonly overrideReason = linkedSignal({ source: this.override, computation: () => '' });
  readonly overrideBusy = signal(false);
  readonly overrideError = linkedSignal<ErrorDialogRefusalOverride | null, string | null>(
    { source: this.override, computation: () => null });
  readonly overrideReasonUsable = computed(() => {
    const override = this.override();
    return !!override && this.overrideReason().trim().length >= override.minReasonLength;
  });

  private readonly injector = inject(Injector);

  constructor() {
    const modalStack = inject(ModalStackService);
    const destroyRef = inject(DestroyRef);
    // Restoring the refused task can remount its detail after this component
    // is constructed. Register after that render so Escape reaches the error
    // dialog before the detail's own close handler.
    afterNextRender(() => {
      modalStack.pushUntilDestroyed('error-dialog', () => this.closeRequest.emit(), destroyRef);
      document.querySelector<HTMLElement>('[data-testid="error-dialog"]')?.focus();
    });
  }

  openOverride(): void {
    this.overrideOpen.set(true);
    this.overrideError.set(null);
    afterNextRender(() => document.querySelector<HTMLElement>('[data-testid="error-dialog-override-reason"]')?.focus(),
      { injector: this.injector });
  }

  /** Sends the override once per click; a short reason or a request in flight sends nothing. */
  async submitOverride(event?: Event): Promise<void> {
    event?.preventDefault();
    const override = this.override();
    if (!override || this.overrideBusy() || !this.overrideReasonUsable()) return;
    this.overrideBusy.set(true);
    this.overrideError.set(null);
    const failure = await this.send(override, this.overrideReason().trim());
    this.overrideBusy.set(false);
    // A newer error replaced this refusal meanwhile: leave that dialog alone.
    if (this.override() !== override) return;
    if (failure === null) this.closeRequest.emit();
    else this.overrideError.set(failure);
  }

  private async send(override: ErrorDialogRefusalOverride, reason: string): Promise<string | null> {
    try {
      return await override.submit(reason);
    } catch {
      return 'The request could not be sent. Try again.';
    }
  }
}
