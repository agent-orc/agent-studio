import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { TaskState } from '../../../models/task.model';
import { RECENT_COMPLETED_DAYS, WORK_GROUPS, type ProjectWorkRow, type ProjectWorkTable, type WorkGroupId } from '../../../models/work-lanes';

/**
 * Projects with their open cards by group (Overview) and a total row that is
 * the column sum of the rows (R3). A project name opens the project hub.
 */
@Component({
  selector: 'app-work-project-table',
  imports: [StatusIndicatorComponent],
  templateUrl: './work-project-table.html',
  styleUrl: './work-project-table.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class WorkProjectTableComponent {
  readonly table = input.required<ProjectWorkTable>();
  readonly openProject = output<string>();

  protected readonly groups = WORK_GROUPS;
  protected readonly recentDays = RECENT_COMPLETED_DAYS;

  protected groupTotal(row: ProjectWorkRow, id: WorkGroupId): number {
    return row.summary.groups.find(group => group.id === id)?.total ?? 0;
  }

  protected totalGroup(id: WorkGroupId): number {
    return this.table().totals.groups.find(group => group.id === id)?.total ?? 0;
  }

  protected laneCount(row: ProjectWorkRow, state: string): number {
    return row.summary.lanes.find(lane => lane.state === state)?.count ?? 0;
  }

  protected escalated(row: ProjectWorkRow): number {
    return this.laneCount(row, TaskState.Escalated);
  }

  protected review(row: ProjectWorkRow): number {
    return this.laneCount(row, TaskState.HumanReview);
  }
}
