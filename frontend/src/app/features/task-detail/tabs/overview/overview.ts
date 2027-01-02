import { ChangeDetectionStrategy, Component, input, viewChild } from '@angular/core';
import type { TaskDetailComponent } from '../../task-detail';
import { TaskProtocolSectionComponent } from '../protocol/protocol';
import { EscalationSummaryComponent } from '../../components/escalation-summary/escalation-summary.component';
import { ParkedBlockerComponent } from '../../components/parked-blocker/parked-blocker.component';
import { DecisionCardPanelComponent } from '../../components/decision-card-panel/decision-card-panel.component';
import { DecisionBlockedNoticeComponent } from '../../components/decision-blocked-notice/decision-blocked-notice.component';
import { CauseBreakerRecheckComponent } from '../../components/cause-breaker-recheck/cause-breaker-recheck.component';
import { TaskSummaryTilesComponent } from '../../components/task-summary-tiles/task-summary-tiles.component';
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
    TaskSummaryTilesComponent, ReviewCapabilityBlockersComponent, TaskLiveStatusComponent,
    RemoteDispatchRejectionComponent, ArchivedTaskNoticeComponent, TaskPromptSectionComponent,
  ],
  templateUrl: './overview.html',
  styleUrl: './overview.scss',
})
export class TaskOverviewTabComponent {
  readonly card = input.required<TaskDetailComponent>();
  readonly escalation = viewChild(EscalationSummaryComponent);
}
