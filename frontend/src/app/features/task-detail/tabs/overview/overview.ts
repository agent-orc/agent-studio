import { ChangeDetectionStrategy, Component, computed, input, viewChild } from '@angular/core';
import type { TaskDetailComponent } from '../../task-detail';
import { TaskProtocolSectionComponent } from '../protocol/protocol';
import { EscalationSummaryComponent } from '../../components/escalation-summary/escalation-summary.component';
import { ParkedBlockerComponent } from '../../components/parked-blocker/parked-blocker.component';
import { DecisionCardPanelComponent } from '../../components/decision-card-panel/decision-card-panel.component';
import { DecisionBlockedNoticeComponent } from '../../components/decision-blocked-notice/decision-blocked-notice.component';
import { CauseBreakerRecheckComponent } from '../../components/cause-breaker-recheck/cause-breaker-recheck.component';
import { CardNowComponent } from '../../components/card-now/card-now';
import { cardWay } from '../../components/card-now/card-way/card-way.model';
import { CardFiguresComponent } from '../../components/card-figures/card-figures';
import { cardFigureTiles } from '../../components/card-figures/card-figures.model';
import { AcceptedWhenComponent } from '../../components/card-team/accepted-when/accepted-when';
import { TeamSaysComponent } from '../../components/card-team/team-says/team-says';
import { CardWaitingLineComponent } from '../../../../components/card-waiting-line/card-waiting-line';
import { TaskState } from '../../../../models/task.model';
import { ReviewCapabilityBlockersComponent } from '../../../../components/review-capability-blockers/review-capability-blockers';
import { TaskLiveStatusComponent } from '../../../../components/task-live-status/task-live-status.component';
import { RemoteDispatchRejectionComponent } from '../../../../components/remote-dispatch-rejection/remote-dispatch-rejection.component';
import { ArchivedTaskNoticeComponent } from '../../../retention/components/archived-task-notice/archived-task-notice.component';
import { TaskPromptSectionComponent } from '../prompt/prompt';

@Component({
  selector: 'app-task-overview-tab',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    TaskProtocolSectionComponent, EscalationSummaryComponent, ParkedBlockerComponent,
    DecisionCardPanelComponent, DecisionBlockedNoticeComponent, CauseBreakerRecheckComponent,
    AcceptedWhenComponent, TeamSaysComponent, CardNowComponent, CardFiguresComponent, CardWaitingLineComponent, ReviewCapabilityBlockersComponent, TaskLiveStatusComponent,
    RemoteDispatchRejectionComponent, ArchivedTaskNoticeComponent, TaskPromptSectionComponent,
  ],
  templateUrl: './overview.html',
  styleUrl: './overview.scss',
})
export class TaskOverviewTabComponent {
  readonly card = input.required<TaskDetailComponent>();
  readonly escalation = viewChild(EscalationSummaryComponent);

  protected readonly way = computed(() => cardWay(this.card().detail().info, this.card().now(), this.card().figures.value()));
  protected readonly tiles = computed(() => cardFigureTiles(this.card().figures.value(), this.card().figures.loadState() !== 'idle',
    [this.card().modelName(), this.card().modelLevel()].filter(part => part).join(', ')));
  /** The live step says more only while Studio works on the card or looks for a place for it. */
  protected readonly inWork = computed(() => {
    const info = this.card().liveRunInfo();
    return info.state === TaskState.Ready || info.state === TaskState.Progress || info.state === TaskState.AutoReview
      || !!info.pickupHold || this.card().effectiveRunActive();
  });
}
