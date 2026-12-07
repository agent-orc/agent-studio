import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { TooltipDirective } from 'coding-agent-chat/shared';
import {
  RUN_TIME_CATEGORIES,
  RUN_TIME_CATEGORY_LABELS,
  type RunTimeCategory,
  type RunTimeComposition,
} from '../../models/project-run-time.model';
import { formatHours, formatMinutes, formatShare, shareSegments, type ShareSegment } from '../cycle-time-run-time/run-time-format';

interface ShareBar {
  kind: RunTimeComposition['kind'];
  title: string;
  detail: string;
  segments: ShareSegment[];
}

interface ShareRow {
  category: RunTimeCategory;
  label: string;
  cells: { seconds: number; share: number }[];
}

/**
 * Stacked share bars of the run-time report: where the wall time of coding
 * runs and reviews goes, one exclusive category per instant. The table under
 * the bars carries the same numbers for reading and copying.
 */
@Component({
  selector: 'app-run-time-shares',
  standalone: true,
  imports: [TooltipDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './run-time-shares.component.html',
  styleUrl: './run-time-shares.component.scss',
})
export class RunTimeSharesComponent {
  readonly composition = input.required<readonly RunTimeComposition[]>();

  readonly bars = computed<ShareBar[]>(() => this.composition().map(c => ({
    kind: c.kind,
    title: c.kind === 'coding' ? 'Coding runs' : 'Reviews',
    detail: `${c.attemptsWithCommands} of ${c.attempts} with command events · ${formatHours(c.wallSeconds)}`
      + (c.p50WallSeconds !== null ? ` · median ${formatMinutes(c.p50WallSeconds)}` : ''),
    segments: shareSegments(c.categories),
  })));

  readonly rows = computed<ShareRow[]>(() => RUN_TIME_CATEGORIES
    .filter(category => this.composition().some(c => c.categories.some(s => s.category === category && s.seconds > 0)))
    .map(category => ({
      category,
      label: RUN_TIME_CATEGORY_LABELS[category],
      cells: this.composition().map(c => {
        const share = c.categories.find(s => s.category === category);
        return { seconds: share?.seconds ?? 0, share: share?.share ?? 0 };
      }),
    })));

  readonly hours = formatHours;
  readonly share = formatShare;

  tooltip(segment: ShareSegment): string {
    return `${segment.label}: ${formatShare(segment.share)} · ${formatHours(segment.seconds)}`;
  }
}
