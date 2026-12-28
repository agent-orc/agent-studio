import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, afterRenderEffect, inject, viewChild } from '@angular/core';
import { DialogComponent } from '@studio/ui/components/dialog/dialog.component';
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
  readonly requests = inject(StepUpRequestsService);
  private readonly panel = viewChild(OwnerStepUpComponent, { read: ElementRef<HTMLElement> });

  constructor() {
    // The code is the only entry, so typing starts there.
    afterRenderEffect(() => this.panel()?.nativeElement.querySelector('input')?.focus({ preventScroll: true }));
    // Leaving the page is the same as closing the dialog.
    inject(DestroyRef).onDestroy(() => this.requests.cancel());
  }
}
