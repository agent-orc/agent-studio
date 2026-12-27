import { ChangeDetectionStrategy, Component, computed, input, signal } from '@angular/core';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { instructionSourceLabel, isUntrustedSource, requestLine, type OperatorApproval } from '../../models/operator-approval.model';
import { tierLabel } from '../../models/standing-grant.model';

/**
 * What an approval changes, in plain words (AGT-5467): the effect, whether it
 * can be undone, and the agent's reason marked as its own words. The exact
 * request stays below "Show the request". The page that shows it writes the
 * sentence of the approval as its heading.
 */
@Component({
  selector: 'app-approval-explanation',
  imports: [DisclosureMarkerComponent],
  templateUrl: './approval-explanation.html',
  styleUrl: './approval-explanation.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ApprovalExplanationComponent {
  readonly approval = input.required<OperatorApproval>();
  readonly requestOpen = signal(false);
  readonly requestId = computed(() => 'approval-request-' + this.approval().id);
  readonly agent = computed(() => this.approval().principalName ?? this.approval().principalId);
  readonly untrusted = computed(() => isUntrustedSource(this.approval().instructionSource));
  readonly source = computed(() => instructionSourceLabel(this.approval().instructionSource));
  readonly tier = computed(() => tierLabel(this.approval().tier));
  readonly line = computed(() => requestLine(this.approval()));
}
