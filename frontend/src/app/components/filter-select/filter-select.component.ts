import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';

/** One choice of a filter select. */
export interface FilterSelectOption {
  readonly value: string;
  readonly label: string;
}

/**
 * A labelled single-choice filter whose first option clears it (`''`), for
 * filters with a data-driven number of choices such as Project and Model
 * (AGT-5116). Fixed, short choice sets use the segmented control instead.
 */
@Component({
  selector: 'app-filter-select',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './filter-select.component.html',
  styleUrl: './filter-select.component.scss',
})
export class FilterSelectComponent {
  readonly label = input.required<string>();
  /** The first option, which clears the filter; `null` when a choice is always needed. */
  readonly allLabel = input.required<string | null>();
  readonly options = input.required<readonly FilterSelectOption[]>();
  /** The chosen value; `''` selects the first option. */
  readonly value = input('');
  readonly testid = input<string | null>(null);
  readonly valueChange = output<string>();

  protected pick(event: Event): void {
    this.valueChange.emit((event.target as HTMLSelectElement).value);
  }
}
