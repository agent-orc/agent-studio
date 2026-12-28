import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';

export interface LookOption<T> {
  readonly key: string;
  readonly label: string;
  readonly image: string;
  readonly value: T;
}

/** A row of small pictures, one of which can be chosen. */
@Component({
  selector: 'app-look-options',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './look-options.html',
  styleUrl: './look-options.scss',
})
export class LookOptionsComponent<T> {
  /** Name of the group in the page. */
  readonly group = input.required<string>();
  readonly label = input.required<string>();
  readonly options = input.required<readonly LookOption<T>[]>();
  /** Key of the present choice; none is marked while it is not among the options. */
  readonly chosen = input.required<string>();
  readonly optionChosen = output<T>();
}
