import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { IconComponent } from '../../../components/icon/icon.component';
import { figure, resultBars } from '../../improvements';
import type { JournalEntry } from '../models/journal.model';
import { KINDS } from '../models/journal-text';

/** The small picture of a row: the new view of a change, the two values of a check, or the icon of the kind. The opened entry says the same in words. */
@Component({
  selector: 'app-journal-thumb',
  imports: [IconComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './journal-thumb.html',
  styleUrl: './journal-thumb.scss',
  host: { 'aria-hidden': 'true' },
})
export class JournalThumbComponent {
  readonly entry = input.required<JournalEntry>();

  protected readonly icon = computed(() => KINDS[this.entry().kind].icon);
  protected readonly bars = computed(() => {
    const result = this.entry().result;
    return result ? resultBars(result.before, result.after) : [];
  });
  /** Such as "29 → 18 min"; only when both weeks have a value. */
  protected readonly values = computed(() => {
    const result = this.entry().result;
    return result && result.before !== null && result.after !== null ? `${figure(result.before)} → ${figure(result.after)} min` : null;
  });
}
