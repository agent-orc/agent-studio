import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import type { RunTimeWorkerResources } from '../../models/project-run-time.model';
import { formatCpuTime } from '../cycle-time-run-time/run-time-format';

function peakMemory(bytes: number | null): string {
  if (bytes === null || !Number.isFinite(bytes)) return '–';
  if (bytes > 0 && bytes < 1024 ** 2) return '<1 MiB';
  return bytes >= 1024 ** 3 ? `${(bytes / 1024 ** 3).toFixed(1)} GiB` : `${Math.round(bytes / 1024 ** 2)} MiB`;
}

@Component({
  selector: 'app-run-time-resources',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './run-time-resources.component.html',
  styleUrl: './run-time-resources.component.scss',
})
export class RunTimeResourcesComponent {
  readonly resources = input.required<readonly RunTimeWorkerResources[]>();

  readonly hosts = computed(() => this.resources().map(row => ({
    key: `${row.kind}:${row.host.toLowerCase()}`,
    host: row.host,
    kind: row.kind === 'coding' ? 'Coding' : 'Review',
    total: row.totalRuns,
    quota: row.cpu.p50QuotaPercent,
    measures: [
      {
        key: 'cpu', label: 'CPU time',
        runs: row.cpu.runs,
        median: formatCpuTime(row.cpu.p50Seconds),
        p90: formatCpuTime(row.cpu.p90Seconds),
        mean: formatCpuTime(row.cpu.meanSeconds),
      },
      {
        key: 'memory', label: 'Peak memory',
        runs: row.memoryRuns,
        median: peakMemory(row.p50MemoryPeakBytes),
        p90: peakMemory(row.p90MemoryPeakBytes),
        mean: peakMemory(row.meanMemoryPeakBytes),
      },
    ],
  })));
}
