import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import type { ShortBrief } from '../../../../models/short-brief';

/** AGT-5865: the brief in short. Goal, what gets built, when it is accepted and what is left out. */
@Component({
  selector: 'app-short-brief',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './short-brief.component.html',
  styleUrl: './short-brief.component.scss',
})
export class ShortBriefComponent {
  readonly brief = input.required<ShortBrief>();
  /** How many orders came after the start of the card. */
  readonly orders = input(0);

  protected readonly ordersNote = computed(() => {
    const count = this.orders();
    if (count === 0) return null;
    return count === 1
      ? '1 further order came after the start. It is in the full version.'
      : `${count} further orders came after the start. They are in the full version.`;
  });
}
