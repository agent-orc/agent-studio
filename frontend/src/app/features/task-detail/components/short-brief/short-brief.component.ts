import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { CardCondition } from '../../../../models/card-team.model';
import type { ShortBrief } from '../../../../models/short-brief';
import { conditionText } from '../card-team/card-team-text';

/** AGT-5865: the brief in short. Goal, what gets built, when it is accepted and what is left out. */
@Component({
  selector: 'app-short-brief',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [StatusIndicatorComponent],
  templateUrl: './short-brief.component.html',
  styleUrl: './short-brief.component.scss',
})
export class ShortBriefComponent {
  readonly brief = input.required<ShortBrief>();
  /** How many orders came after the start of the card. */
  readonly orders = input(0);
  /** What the last review said about each acceptance condition; null while it is not known. */
  readonly conditions = input<readonly CardCondition[] | null>(null);

  /** The lines of "Accepted when". A line gets a state only when the brief still has the same conditions. */
  protected readonly accepted = computed(() => {
    const conditions = this.conditions();
    const lines = this.brief().accepted;
    return lines.map((line, index) => ({
      line, state: conditions?.length === lines.length ? conditionText(conditions[index].state) : null,
    }));
  });

  protected readonly ordersNote = computed(() => {
    const count = this.orders();
    if (count === 0) return null;
    return count === 1
      ? '1 further order came after the start. It is in the full version.'
      : `${count} further orders came after the start. They are in the full version.`;
  });
}
