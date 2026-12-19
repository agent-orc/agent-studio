import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { ModelLevelIndicatorComponent } from '../../../../components/model-level-indicator/model-level-indicator.component';
import { laneName, laneTone } from '../../../../models/lane-presentation';
import type { TaskInfo } from '../../../../models/task.model';
import { laneAge, laneSince } from '../../../../models/work-lanes';
import { DONE_GROUP_ID, countedLanes, type BoardLane, type BoardLaneGroup } from '../board-lane-layout.util';

interface ListRow { readonly task: TaskInfo; readonly lane: string; readonly order: number }

/**
 * Taskboard List view (Increment 3, AGT-5020): the open cards the board shows,
 * as one table. Rows follow the board's filters and lanes; the decide lanes
 * come first, and inside a lane the card that waited longest comes first.
 */
@Component({
  selector: 'app-board-task-list',
  imports: [ModelLevelIndicatorComponent],
  templateUrl: './board-task-list.html',
  styleUrl: './board-task-list.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class BoardTaskListComponent {
  readonly groups = input.required<readonly BoardLaneGroup[]>();
  readonly nowMs = input.required<number>();
  readonly jobClick = output<TaskInfo>();
  readonly loadingMore = input(false);
  readonly showMore = output<BoardLane>();
  protected readonly moreLanes = computed(() => this.groups()
    .filter(group => group.id !== DONE_GROUP_ID).flatMap(countedLanes)
    .filter(lane => (lane.total ?? 0) > lane.jobs.length));

  protected readonly rows = computed<ListRow[]>(() => {
    const lanes = this.groups().filter(group => group.id !== DONE_GROUP_ID).flatMap(countedLanes);
    return lanes
      .flatMap((lane, index) => lane.jobs.map(task => ({ task, lane: lane.state, order: index })))
      .sort((a, b) => b.order - a.order || laneSince(a.task) - laneSince(b.task));
  });
  protected readonly laneName = laneName;
  protected readonly laneTone = laneTone;
  protected readonly age = laneAge;

  protected key(task: TaskInfo): string {
    return task.key || task.displayKey || task.id;
  }
}
