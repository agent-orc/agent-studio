import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { BenchLight } from '../models/bench-run';

/**
 * The six check lights of one run (AGT-5182): function, change, incident,
 * security, operations and quality. Each is a status indicator, so the state
 * reads from icon and label as well as colour; the tooltip names the gate and
 * the failed checks.
 */
@Component({
  selector: 'app-bench-check-lights',
  imports: [StatusIndicatorComponent],
  templateUrl: './bench-check-lights.html',
  styleUrl: './bench-check-lights.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class BenchCheckLightsComponent {
  readonly lights = input.required<readonly BenchLight[]>();
}
