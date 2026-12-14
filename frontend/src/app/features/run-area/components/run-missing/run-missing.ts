import { ChangeDetectionStrategy, Component, input } from '@angular/core';

/** A prototype part the Studio has no data source for yet, and what is missing. */
export interface RunMissingSource {
  readonly part: string;
  readonly missing: string;
}

/**
 * AGT-5023: the Run pages show no sample content. A prototype part without a
 * Studio data source is listed here with the source it needs.
 */
@Component({
  selector: 'app-run-missing',
  templateUrl: './run-missing.html',
  styleUrl: './run-missing.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RunMissingComponent {
  readonly items = input.required<readonly RunMissingSource[]>();
}
