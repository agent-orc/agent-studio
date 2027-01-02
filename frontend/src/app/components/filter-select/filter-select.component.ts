import { ChangeDetectionStrategy, Component, ElementRef, afterRenderEffect, input, output, viewChild } from '@angular/core';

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

  private readonly picker = viewChild.required<ElementRef<HTMLSelectElement>>('picker');

  constructor() {
    // Moving a selected option can reset the native selection without changing its Angular binding.
    afterRenderEffect(() => {
      const value = this.value();
      const options = this.options();
      if (options.some(item => item.value === value)) this.picker().nativeElement.value = value;
    });
  }

  protected pick(event: Event): void {
    this.valueChange.emit((event.target as HTMLSelectElement).value);
  }
}
