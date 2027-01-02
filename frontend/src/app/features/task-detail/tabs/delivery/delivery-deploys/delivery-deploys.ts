import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { CardDelivery } from '../../../../../models/card-delivery.model';
import { MISSING, deployRows } from '../delivery-view.model';

const CHECKS: Readonly<Record<'green' | 'red' | 'running', { tone: StatusTone; label: string }>> = {
  green: { tone: 'success', label: 'Green' },
  red: { tone: 'danger', label: 'Red' },
  running: { tone: 'running', label: 'Runs' },
};

/** "Deploys": the deploy that carries the card, or the next one, beside the last four. */
@Component({
  selector: 'app-delivery-deploys',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [StatusIndicatorComponent],
  templateUrl: './delivery-deploys.html',
  styleUrl: './delivery-deploys.scss',
})
export class DeliveryDeploysComponent {
  readonly delivery = input.required<CardDelivery>();
  protected readonly rows = computed(() => deployRows(this.delivery()));
  protected readonly checks = CHECKS;
  protected readonly missing = MISSING;
}
