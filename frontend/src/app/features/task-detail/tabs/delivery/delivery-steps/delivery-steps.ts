import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import type { CardDelivery } from '../../../../../models/card-delivery.model';
import { deliverySteps, type DeliveryStepState } from '../delivery-view.model';

const STATE_WORDS: Readonly<Record<DeliveryStepState, string>> = { done: 'Done', now: 'Present step', failed: 'Needs work', open: 'Later' };

/** "Where the change is": how far the delivery came on its way to production. */
@Component({
  selector: 'app-delivery-steps',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [StudioIconComponent],
  templateUrl: './delivery-steps.html',
  styleUrl: './delivery-steps.scss',
})
export class DeliveryStepsComponent {
  readonly delivery = input.required<CardDelivery>();
  protected readonly steps = computed(() => deliverySteps(this.delivery()));
  protected readonly words = STATE_WORDS;
}
