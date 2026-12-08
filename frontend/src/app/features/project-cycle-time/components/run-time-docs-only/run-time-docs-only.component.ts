import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { TooltipDirective } from 'coding-agent-chat/shared';
import type {
  ProjectRunTimeDocsOnlyResponse,
  RunTimeDocsOnlyRow,
  RunTimeDocsOnlyStage,
} from '../../models/project-run-time.model';
import { dayLabel, formatMinutes, formatShare } from '../cycle-time-run-time/run-time-format';

interface Metric {
  key: string;
  label: string;
  value: string;
  detail: string;
}

/**
 * Documentation-only cards (AGT-4771): the newest accepted cards whose
 * delivery changed only documentation paths, and where their time went from
 * Ready to integrated. The backend selects and measures every card.
 */
@Component({
  selector: 'app-run-time-docs-only',
  standalone: true,
  imports: [TooltipDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './run-time-docs-only.component.html',
  styleUrl: './run-time-docs-only.component.scss',
})
export class RunTimeDocsOnlyComponent {
  readonly data = input.required<ProjectRunTimeDocsOnlyResponse>();
  readonly openTask = output<{ jobId: string; watchPath: string }>();

  readonly stages = computed<RunTimeDocsOnlyStage[]>(() => this.data().stages);
  readonly rows = computed<RunTimeDocsOnlyRow[]>(() => this.data().rows);

  readonly metrics = computed<Metric[]>(() => {
    const d = this.data();
    const measured = d.rows.filter(r => r.claimToIntegratedSeconds !== null).length;
    const sinks = d.largestTimeSinks.map(key => d.stages.find(s => s.key === key)?.label ?? key);
    return [
      { key: 'claim-to-integrated', label: 'Claim to integrated, median', value: formatMinutes(d.p50ClaimToIntegratedSeconds),
        detail: `target ${formatMinutes(d.targetSeconds)}; p90 ${formatMinutes(d.p90ClaimToIntegratedSeconds)}` },
      { key: 'within-target', label: 'Within target', value: `${d.cardsWithinTarget} of ${measured}`,
        detail: 'cards with a coding run and an integration check' },
      { key: 'cost', label: 'Model cost, median', value: formatUsd(d.p50CostUsd),
        detail: `${formatUsd(d.totalCostUsd)} over ${d.rows.length} cards` },
      { key: 'sinks', label: 'Largest time sinks', value: sinks.join(', ') || '–',
        detail: 'summed over the cards below' },
    ];
  });

  readonly minutes = formatMinutes;
  readonly share = formatShare;
  readonly usd = formatUsd;

  isLargest(stage: RunTimeDocsOnlyStage): boolean {
    return this.data().largestTimeSinks.includes(stage.key);
  }

  completed(iso: string): string {
    return dayLabel(iso);
  }

  models(row: RunTimeDocsOnlyRow): string {
    return row.reviewModels.length ? row.reviewModels.join(', ') : '–';
  }

  open(row: RunTimeDocsOnlyRow): void {
    this.openTask.emit({ jobId: row.taskId, watchPath: row.watchPath });
  }
}

function formatUsd(value: number | null | undefined): string {
  if (value === null || value === undefined || !Number.isFinite(value)) return '–';
  return `$${value.toFixed(2)}`;
}
