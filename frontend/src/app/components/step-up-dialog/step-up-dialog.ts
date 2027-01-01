import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, afterRenderEffect, inject, viewChild } from '@angular/core';
import { DialogComponent } from '@studio/ui/components/dialog/dialog.component';
import { AuthSessionState } from '../../services/auth.service';
import { StepUpRequestsService } from '../../services/step-up-requests.service';
import { OwnerStepUpComponent } from '../owner-step-up/owner-step-up';

/** Asks for the second factor while a request waits in `StepUpRequestsService`, over the page with its form. */
@Component({
  selector: 'app-step-up-dialog',
  imports: [DialogComponent, OwnerStepUpComponent],
  templateUrl: './step-up-dialog.html',
  styleUrl: './step-up-dialog.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class StepUpDialogComponent {
  readonly session = inject(AuthSessionState);
  readonly requests = inject(StepUpRequestsService);
  private readonly panel = viewChild(OwnerStepUpComponent);
  private readonly panelElement = viewChild(OwnerStepUpComponent, { read: ElementRef<HTMLElement> });

  constructor() {
    // The code is the only entry, so typing starts there, and again after a
    // refused code: the input is disabled while it is checked and loses the focus.
    afterRenderEffect(() => {
      if (this.panel()?.pending() !== null) return;
      this.panelElement()?.nativeElement.querySelector('input')?.focus({ preventScroll: true });
    });
    // Leaving the page is the same as closing the dialog.
    inject(DestroyRef).onDestroy(() => this.requests.cancel());
  }
}
