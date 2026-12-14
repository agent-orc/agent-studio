import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { DecisionCostView, DecisionInspectorView } from '../../decision-breakdown.util';

/**
 * One decision record at a glance (AGT-5028): question, chosen and rejected
 * options, reason, decider and mode, second opinion, cost and models,
 * version pins and impact. Fields the record lacks are left out.
 */
@Component({
  selector: 'app-decision-inspector-panel',
  standalone: true,
  imports: [StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './decision-inspector-panel.component.html',
  styleUrl: './decision-inspector-panel.component.scss',
})
export class DecisionInspectorPanelComponent {
  readonly view = input.required<DecisionInspectorView>();
  readonly cost = input<DecisionCostView | null>(null);
  readonly costLoading = input(false);
}
