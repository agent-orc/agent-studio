import { ChangeDetectionStrategy, Component, computed, input, signal } from '@angular/core';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { RunDeployRecord } from '../../models/run-sources';
import { formatSeconds, formatUtc, recordSeconds, shortSha, stepDurations } from '../../models/run-figures';

const STEP_TONE: Record<string, StatusTone> = { succeeded: 'success', failed: 'danger', running: 'running', skipped: 'neutral' };
const STEP_LABEL: Record<string, string> = { succeeded: 'Succeeded', failed: 'Failed', running: 'Running', skipped: 'Skipped' };

/**
 * Increment 3 Delivery page, Deploy flow tab (AGT-5023): the steps of one
 * deploy record (`GET /api/operations/deploy-records`) with the duration each
 * step measured, newest deploy first. Step names are what the deploy reported.
 */
@Component({
  selector: 'app-run-deploy-flow',
  imports: [StatusIndicatorComponent],
  templateUrl: './run-deploy-flow.html',
  styleUrl: './run-deploy-flow.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RunDeployFlowComponent {
  /** Deploy records, newest first. */
  readonly records = input.required<readonly RunDeployRecord[]>();

  private readonly chosenId = signal<string | null>(null);
  protected readonly record = computed(() => {
    const records = this.records();
    return records.find(entry => entry.id === this.chosenId()) ?? records[0] ?? null;
  });
  protected readonly steps = computed(() => {
    const record = this.record();
    return record ? stepDurations(record) : [];
  });
  protected readonly total = computed(() => {
    const record = this.record();
    const seconds = record ? recordSeconds(record) : null;
    return seconds === null ? null : formatSeconds(seconds);
  });

  protected readonly duration = (seconds: number | null) => seconds === null ? 'Not measured' : formatSeconds(seconds);
  protected readonly utc = formatUtc;
  protected readonly sha = shortSha;

  protected choose(id: string): void {
    this.chosenId.set(id);
  }

  protected recordLabel(record: RunDeployRecord): string {
    return `${record.version || shortSha(record.toCommit)} · ${formatUtc(record.startedAtUtc)}`;
  }

  protected stepTone(outcome: string | null): StatusTone {
    return (outcome && STEP_TONE[outcome]) || 'neutral';
  }

  protected stepLabel(outcome: string | null): string {
    return (outcome && STEP_LABEL[outcome]) || 'Not observed';
  }
}
