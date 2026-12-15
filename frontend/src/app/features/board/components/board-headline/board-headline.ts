import { DecimalPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { SegmentedControlComponent, type SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';
import { LaneCollapseService, type BoardView } from '../../state/lane-collapse.service';
import { TaskState, type TaskStateKey } from '../../../../models/task.model';
import { boardOpenSumText, DONE_GROUP_ID, type BoardLaneGroup } from '../board-lane-layout.util';

const VIEW_OPTIONS: readonly SegmentedOption<BoardView>[] = [
  { value: 'board', label: 'Board', testid: 'board-view-board' },
  { value: 'list', label: 'List', testid: 'board-view-list' },
];

/**
 * Taskboard headline (Increment 3, AGT-5020): the open total as the sum of
 * Plan, Run and Decide, and the Board / List switch.
 */
@Component({
  selector: 'app-board-headline',
  imports: [DecimalPipe, SegmentedControlComponent],
  templateUrl: './board-headline.html',
  styleUrl: './board-headline.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class BoardHeadlineComponent {
  readonly groups = input.required<readonly BoardLaneGroup[]>();
  /** The Dossier grouping replaces the lanes, so it has no List view. */
  readonly switchable = input(true);
  private readonly collapse = inject(LaneCollapseService);
  protected readonly view = this.collapse.boardView;
  protected readonly options = VIEW_OPTIONS;
  protected readonly sum = computed(() => boardOpenSumText(this.groups()));

  protected readonly finished = computed(() => {
    const lanes = this.groups().find(group => group.id === DONE_GROUP_ID)?.lanes;
    const count = (state: TaskStateKey) => {
      const lane = lanes?.find(candidate => candidate.state === state);
      return lane?.total ?? lane?.jobs.length ?? 0;
    };
    return { completed: count(TaskState.Completed), archived: count(TaskState.Archive) };
  });

  protected select(view: BoardView): void {
    this.collapse.setBoardView(view);
  }
}
