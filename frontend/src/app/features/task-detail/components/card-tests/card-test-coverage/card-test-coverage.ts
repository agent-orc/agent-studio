import { DatePipe, DecimalPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, input, signal } from '@angular/core';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import type { CardTestsView } from '../../../../../models/card-tests.model';
import { MISSING, missingDelivery, splitPath } from '../card-tests-text';

const FIRST_ROWS = 8;

/** The measured lines and branches of each changed file, most lines without a test first. */
@Component({
  selector: 'app-card-test-coverage',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DatePipe, DecimalPipe, DisclosureMarkerComponent],
  templateUrl: './card-test-coverage.html',
  styleUrl: './card-test-coverage.scss',
})
export class CardTestCoverageComponent {
  readonly view = input.required<CardTestsView>();
  /** Address of the Code tab of this card; null when the card has no shareable key. */
  readonly codeHref = input<string | null>(null);

  protected readonly firstRows = FIRST_ROWS;
  protected readonly all = signal(false);
  protected readonly coverage = computed(() => this.view().coverage);
  protected readonly empty = computed(() => {
    const missing = missingDelivery(this.view());
    if (missing) return missing;
    if (!this.coverage().measured) return 'No coverage has been measured for this project yet.';
    return this.coverage().files.length ? null : 'None of the files this card changed has been measured yet.';
  });
  protected readonly rows = computed(() => this.coverage().files
    .slice(0, this.all() ? undefined : FIRST_ROWS)
    .map(file => ({
      ...splitPath(file.path), path: file.path,
      share: 100 * file.coveredLines / file.lines,
      without: file.lines - file.coveredLines,
      branches: file.branches ? `${file.coveredBranches} of ${file.branches}` : MISSING,
    })));
}
