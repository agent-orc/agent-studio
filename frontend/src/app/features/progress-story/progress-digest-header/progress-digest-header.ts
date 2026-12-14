import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { areaBars, autonomyLabel, formatCount, type MilestoneSummary } from '../models/milestone';

/**
 * The digest header of Progress & Story (AGT-5026): unread milestones, open
 * course corrections and autonomy share from the API summary, and the code
 * change by area over the listed milestones, one bar per area.
 */
@Component({
  selector: 'app-progress-digest-header',
  templateUrl: './progress-digest-header.html',
  styleUrl: './progress-digest-header.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ProgressDigestHeaderComponent {
  readonly summary = input.required<MilestoneSummary>();
  /** Milestones the current filter lists; the area totals cover these. */
  readonly listed = input.required<number>();

  protected readonly autonomy = computed(() => autonomyLabel(this.summary().autonomyShare));
  protected readonly bars = computed(() => areaBars(this.summary().codeChangeByArea));
  protected readonly totals = computed(() => this.summary().codeChangeByArea.reduce(
    (sum, area) => ({
      added: sum.added + area.linesAdded,
      removed: sum.removed + area.linesRemoved,
      files: sum.files + area.filesChanged,
    }),
    { added: 0, removed: 0, files: 0 }));
  protected readonly count = formatCount;
}
