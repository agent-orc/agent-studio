import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { OUTCOME_LABEL, type DecisionBatchOutcome } from '../decision-batch/decision-batch.model';

/** One card of a group answer: before the submission with its reason, after it with its own outcome. */
export interface DecisionMemberRow {
  id: string;
  key: string;
  title: string;
  /** Why the card waits. */
  note?: string | null;
  reason: string;
  selected: boolean;
  stale?: boolean;
  outcome?: DecisionBatchOutcome | null;
  cause?: string | null;
}

const OUTCOME_TONE: Record<DecisionBatchOutcome, StatusTone> = {
  applied: 'success', skipped: 'warning', failed: 'danger', pending: 'running', 'not-run': 'warning', deselected: 'neutral',
};

/** The cards of a group answer (AGT-4309) and of an Owner acceptance (AGT-5490), each with its reason and its outcome. */
@Component({
  selector: 'app-decision-member-list',
  imports: [StatusIndicatorComponent],
  templateUrl: './decision-member-list.html',
  styleUrl: './decision-member-list.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DecisionMemberListComponent {
  readonly rows = input.required<readonly DecisionMemberRow[]>();
  /** Offers a checkbox for each card. */
  readonly selectable = input(false);
  /** Offers the reason of each selected card for editing; otherwise it is shown as text. */
  readonly editable = input(false);
  readonly disabled = input(false);
  readonly selectedChange = output<{ index: number; selected: boolean }>();
  readonly reasonChange = output<{ index: number; reason: string }>();
  protected readonly outcomeLabel = OUTCOME_LABEL;
  protected readonly outcomeTone = OUTCOME_TONE;
}
