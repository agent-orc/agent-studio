import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { shortSha } from '../../models/run-figures';
import type { StudioHistoryRow } from '../../models/studio-version-text';

/** Earlier versions of Studio with their result (AGT-5538): a table, on the phone one block per version. */
@Component({
  selector: 'app-run-studio-history',
  imports: [StatusIndicatorComponent],
  templateUrl: './run-studio-history.html',
  styleUrl: './run-studio-history.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RunStudioHistoryComponent {
  readonly rows = input.required<readonly StudioHistoryRow[]>();
  protected readonly sha = shortSha;
}
