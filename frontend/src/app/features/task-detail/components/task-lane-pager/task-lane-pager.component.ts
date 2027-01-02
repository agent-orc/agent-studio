import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import { TooltipDirective } from 'coding-agent-chat/shared';
import { laneTone } from '../../../../models/lane-presentation';
import { stateLabel } from '../../../../services/format.util';
import type { LanePagerEntry } from '../../state/lane-pager.service';
import type { StudioTabPager, TaskToolbar } from '../../state/task-toolbar.model';

/** Previous and next card of a lane, with the list that picks a card or another lane. */
@Component({
  selector: 'app-task-lane-pager',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [TooltipDirective],
  templateUrl: './task-lane-pager.component.html',
  styleUrl: './task-lane-pager.component.scss',
})
export class TaskLanePagerComponent {
  readonly pager = input.required<StudioTabPager>();
  readonly laneOptions = input.required<TaskToolbar['laneOptions']>();
  readonly peers = input<readonly LanePagerEntry[]>([]);
  readonly currentTaskKey = input.required<string>();

  readonly previousTask = output<void>();
  readonly nextTask = output<void>();
  readonly laneChange = output<Event>();
  readonly jump = output<number>();

  readonly laneTone = laneTone;
  readonly stateLabel = stateLabel;

  /** A lane the dropdown already lists; anything else gets an extra option. */
  isStandardLane(state: string): boolean {
    return this.laneOptions().some(option => option.state === state);
  }
}
