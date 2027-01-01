import { CurrencyPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, input, signal } from '@angular/core';
import { SegmentedControlComponent } from '@studio/ui';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';

interface BillingWindow {
  id: string;
  label: string;
  ariaLabel: string;
  usage: string;
  percentage: number | null;
  overCap: boolean;
  reset: string;
}

interface MeteredCost {
  currency: string;
  weekUsd: number | null;
  coverage: { status: string };
}

@Component({
  selector: 'app-workspace-billing',
  imports: [CurrencyPipe, LoadingSurfaceComponent, SegmentedControlComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './workspace-billing.component.html',
  styleUrl: './workspace-billing.component.scss',
})
export class WorkspaceBillingComponent {
  readonly windows = input.required<readonly BillingWindow[]>();
  readonly loading = input(false);
  readonly meteredCost = input<MeteredCost | null>(null);
  protected readonly mode = signal<'subscription' | 'metered'>('subscription');
  protected readonly options = [
    { value: 'subscription', label: 'Subscription' },
    { value: 'metered', label: 'Metered (API equivalent)' },
  ] as const;
}
