import { ChangeDetectionStrategy, Component, computed, inject, input, output, viewChild } from '@angular/core';
import type { DecisionsView } from '../../../core/navigation/studio-tab';
import { TaskService } from '../../../services/task.service';
import { laneName } from '../../../models/lane-presentation';
import { TaskState } from '../../../models/task.model';
import { OperatorAttentionService } from '../services/operator-attention.service';
import { groupAttention } from '../models/operator-attention.model';
import type { DecisionTaskLink } from '../decision-desk/decision-detail';
import { DecisionDeskComponent } from '../decision-desk/decision-desk';
import { sumSentence } from '../../../models/work-lanes';
import { DecisionActivityComponent } from '../decision-activity/decision-activity';

type OwnerRequest = Parameters<DecisionDeskComponent['openOwner']['emit']>[0];

/**
 * Increment 3 Decisions area (AGT-5020): one view with the tabs Needs
 * decision, Log, Changes and Activity, each on its own hash route. The tabs
 * embed the Decision Desk (operator-attention) pinned to one of its views;
 * Needs decision adds the sums of what waits, including the Concept review
 * group (E3) when a concept card waits.
 */
@Component({
  selector: 'app-decisions-area',
  imports: [DecisionDeskComponent, DecisionActivityComponent],
  templateUrl: './decisions-area.html',
  styleUrl: './decisions-area.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DecisionsAreaComponent {
  readonly view = input.required<DecisionsView>();
  readonly allowed = input.required<boolean>();
  readonly openShortcuts = output<void>();
  readonly openOwner = output<OwnerRequest>();
  readonly openLinkedTask = output<{ task: DecisionTaskLink; event: MouseEvent }>();
  readonly openStandingGrants = output<void>();
  readonly desk = viewChild(DecisionDeskComponent);

  private readonly tasks = inject(TaskService);
  private readonly attention = inject(OperatorAttentionService);

  /** Board lanes that wait for a person: Escalated + Human review (R3). */
  protected readonly laneSum = computed(() => {
    const grouped = this.tasks.grouped();
    return sumSentence([
      { label: laneName(TaskState.Escalated), value: grouped.escalated?.length ?? 0 },
      { label: laneName(TaskState.HumanReview), value: grouped.humanReview?.length ?? 0 },
    ]);
  });
  /** Decision queue by class, in the desk's class order; Concept review is its own group (E3). */
  protected readonly groups = computed(() => groupAttention(this.attention.decisions())
    .map(group => ({ key: group.spec.key, label: group.spec.label, count: group.items.length })));
  protected readonly queueSum = computed(() => sumSentence(this.groups().map(group => ({ label: group.label, value: group.count }))));

  protected readonly deskView = computed(() => {
    switch (this.view()) {
      case 'log': return 'answered' as const;
      case 'changes': return 'changes' as const;
      default: return 'open' as const;
    }
  });
  protected readonly heading = computed(() => {
    switch (this.view()) {
      case 'log': return 'Decision log';
      case 'changes': return 'Changes';
      default: return 'Needs decision';
    }
  });
}
