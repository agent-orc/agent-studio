import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import type { TaskInfo } from '../../../../models/task.model';
import { ReferencesSectionComponent } from '../references-section/references-section.component';

/**
 * The Relations pane of the Increment 3 task detail (AGT-5021): the card's
 * dependencies, references, follow-ups, blocking links, release gate and wiki
 * pages, with their add and remove actions. It used to sit in the Overview.
 */
@Component({
  selector: 'app-relations-pane',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [AppTooltipDirective, ReferencesSectionComponent],
  templateUrl: './relations-pane.component.html',
  styleUrl: './relations-pane.component.scss',
})
export class RelationsPaneComponent {
  readonly versionPins = input<readonly { id: string; version: string; sourcePath: string }[] | null>(null);
  readonly info = input.required<TaskInfo>();
  readonly linkedBy = input<readonly { key: string; title?: string | null; word: string }[]>([]);
  readonly changed = output<void>();
}
