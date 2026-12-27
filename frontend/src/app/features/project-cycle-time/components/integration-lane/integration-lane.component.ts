import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import type {
  IntegrationLaneCardRef,
  IntegrationLaneSection,
} from '../../models/project-cycle-time.model';
import { formatDuration } from '../project-cycle-time-panel/cycle-time-format';

/**
 * The time after coding split into review and integration lane parts, the
 * lane wait with median and p90, the shares of its reasons, and the longest
 * waits with the card that held them (AGT-5393).
 */
@Component({
  selector: 'app-integration-lane',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './integration-lane.component.html',
  styleUrl: './integration-lane.component.scss',
})
export class IntegrationLaneComponent {
  readonly lane = input.required<IntegrationLaneSection>();
  readonly openTask = output<{ jobId: string; watchPath: string }>();

  /** Each part's share of the summed after-coding time, for the composition bar. */
  readonly composition = computed(() => {
    const parts = this.lane().afterCoding;
    const total = parts.reduce((sum, p) => sum + p.duration.total, 0);
    return parts.map(p => ({ ...p, percent: total > 0 ? (p.duration.total / total) * 100 : 0 }));
  });
  readonly hasWaits = computed(() => this.lane().wait.count > 0);

  duration(value: number | null | undefined): string { return formatDuration(value) ?? '–'; }
  percent(value: number): string { return `${Math.round(value * 100)}%`; }

  open(taskId: string, watchPath: string): void {
    this.openTask.emit({ jobId: taskId, watchPath });
  }

  openRef(ref: IntegrationLaneCardRef): void {
    if (ref.taskId && ref.watchPath) this.openTask.emit({ jobId: ref.taskId, watchPath: ref.watchPath });
  }
}
