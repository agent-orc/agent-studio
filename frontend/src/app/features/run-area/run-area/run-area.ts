import { NgTemplateOutlet } from '@angular/common';
import { ChangeDetectionStrategy, Component, input, type TemplateRef } from '@angular/core';
import type { RunPageTab } from '../../../core/navigation/studio-tab';
import type { FirstLoadRead } from '../../../utils/first-load';
import type { RunUsageSnapshot } from '../models/run-sources';
import { RunDeliveryComponent } from '../components/run-delivery/run-delivery';
import { RunDevelopmentComponent } from '../components/run-development/run-development';
import { RunDistributionComponent } from '../components/run-distribution/run-distribution';
import { RunHostsComponent } from '../components/run-hosts/run-hosts';
import { RunOperationsComponent } from '../components/run-operations/run-operations';
import { RunStudioVersionComponent } from '../components/run-studio-version/run-studio-version';
import { RunUsageComponent } from '../components/run-usage/run-usage';

/**
 * Increment 3 Run pages (AGT-5023): Development, Delivery and Operations, one
 * tab per hash route (`#/<area>[/<view>]`). The shell's view bar carries the
 * tabs; this component renders the open one.
 */
@Component({
  selector: 'app-run-area',
  imports: [NgTemplateOutlet, RunDeliveryComponent, RunDevelopmentComponent, RunDistributionComponent, RunHostsComponent, RunOperationsComponent, RunStudioVersionComponent, RunUsageComponent],
  templateUrl: './run-area.html',
  styleUrl: './run-area.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RunAreaComponent {
  readonly tab = input.required<RunPageTab>();
  /** Owner and operator sessions; the Run items were operator surfaces before. */
  readonly allowed = input(false);
  /** The usage snapshot the shell's footer reads (`GET /api/usage/cockpit`); the Run pages do not poll it again. */
  readonly usage = input<RunUsageSnapshot | null>(null);
  readonly usageRead = input.required<FirstLoadRead>();
  readonly securityContent = input<TemplateRef<unknown> | null>(null);
  readonly infrastructureContent = input<TemplateRef<unknown> | null>(null);
}
