import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { formatCount, type MilestoneCodeChange } from '../models/milestone';

/**
 * The UI and code numbers of one milestone (AGT-5026): views changed, files,
 * lines added and removed, test files and lines, and the top files, all
 * against the previous confirmed milestone.
 */
@Component({
  selector: 'app-milestone-code-change',
  imports: [AppTooltipDirective],
  templateUrl: './milestone-code-change.html',
  styleUrl: './milestone-code-change.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class MilestoneCodeChangeComponent {
  readonly code = input.required<MilestoneCodeChange>();
  readonly viewsChanged = input.required<number>();
  protected readonly count = formatCount;
}
