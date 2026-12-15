import { ChangeDetectionStrategy, Component, computed, effect, inject, input, output, viewChild } from '@angular/core';
import type { DecisionsView } from '../../../core/navigation/studio-tab';
import { TaskService } from '../../../services/task.service';
import { OperatorAttentionService } from '../services/operator-attention.service';
import type { DecisionTaskLink } from '../decision-desk/decision-detail';
import { DecisionDeskComponent } from '../decision-desk/decision-desk';
import { DecisionActivityComponent } from '../decision-activity/decision-activity';
import { decisionQueue } from '../decision-desk/decision-queue';
import { decisionWaitingGroups } from '../decision-desk/decision-waiting';
import { DecisionListReads } from './decision-list-reads';

type OwnerRequest = Parameters<DecisionDeskComponent['openOwner']['emit']>[0];

@Component({
  selector: 'app-decisions-area',
  imports: [DecisionDeskComponent, DecisionActivityComponent],
  providers: [DecisionListReads],
  templateUrl: './decisions-area.html',
  styleUrl: './decisions-area.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DecisionsAreaComponent {
  readonly view = input.required<DecisionsView>();
  readonly allowed = input(false);
  readonly openShortcuts = output<void>();
  readonly openOwner = output<OwnerRequest>();
  readonly openLinkedTask = output<{ task: DecisionTaskLink; event: MouseEvent }>();
  readonly openStandingGrants = output<void>();
  readonly showLog = output<void>();
  readonly desk = viewChild(DecisionDeskComponent);

  private readonly tasks = inject(TaskService);
  private readonly attention = inject(OperatorAttentionService);
  private readonly reads = inject(DecisionListReads);
  protected readonly queue = computed(() => decisionQueue(this.allowed() ? this.attention.decisions() : []));
  protected readonly panels = computed(() => this.allowed() ? decisionWaitingGroups(this.queue(), this.tasks.grouped()) : []);
  readonly tabCounts = computed<Partial<Record<DecisionsView, number>>>(() => ({
    needs: this.panels().reduce((sum, panel) => sum + panel.count, 0),
    log: this.reads.log.hasValue() ? this.reads.log.value().length : undefined,
    changes: this.reads.changes.hasValue() ? this.reads.changes.value().length : undefined,
  }));

  constructor() {
    effect(() => this.reads.allowed.set(this.allowed()));
  }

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
