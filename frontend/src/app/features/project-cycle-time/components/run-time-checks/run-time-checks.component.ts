import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import type { RunTimeCheckRow, RunTimeLoadBucketRow, RunTimeLoadPressureRow } from '../../models/project-run-time.model';
import { categoryLabel, formatHours, formatMinutes, formatShare } from '../cycle-time-run-time/run-time-format';

interface LoadBar {
  bucket: string;
  label: string;
  count: number;
  p50Seconds: number | null;
  timeoutShare: number;
  percent: number;
}

/**
 * The checks of the window (count, median, p90, timeout and failure share,
 * hours), each check over all hosts first and then per host, and check
 * duration by run-host load: a bar chart of the median build duration per
 * load bucket with its timeout share, and the table of every category under it;
 * then the share of check time spent waiting for CPU (load of two per thread or more).
 */
@Component({
  selector: 'app-run-time-checks',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './run-time-checks.component.html',
  styleUrl: './run-time-checks.component.scss',
})
export class RunTimeChecksComponent {
  readonly checks = input.required<readonly RunTimeCheckRow[]>();
  readonly loadBuckets = input.required<readonly RunTimeLoadBucketRow[]>();
  /** Check time at a load of two per thread or more, per source and category. */
  readonly loadPressure = input<readonly RunTimeLoadPressureRow[]>([]);

  /** Build checks drive the chart: the category whose duration depends most on load. */
  readonly loadBars = computed<LoadBar[]>(() => {
    const rows = this.loadBuckets().filter(r => r.category === 'build');
    const max = Math.max(0, ...rows.map(r => r.p50Seconds ?? 0));
    return rows.map(r => ({
      bucket: r.bucket,
      label: r.label,
      count: r.count,
      p50Seconds: r.p50Seconds,
      timeoutShare: r.timeoutShare,
      percent: max > 0 ? ((r.p50Seconds ?? 0) / max) * 100 : 0,
    }));
  });

  readonly minutes = formatMinutes;
  readonly share = formatShare;
  readonly hours = (value: number) => formatHours(value * 3600);
  readonly category = categoryLabel;

  source(row: RunTimeCheckRow): string {
    return row.source === 'review' ? 'Review' : 'Coding';
  }

  pressureCategory(row: RunTimeLoadPressureRow): string {
    return row.category === 'all' ? 'All checks' : categoryLabel(row.category);
  }

  rowKey(row: RunTimeCheckRow): string {
    return `${row.source}|${row.name}|${row.host ?? '*'}`;
  }
}
