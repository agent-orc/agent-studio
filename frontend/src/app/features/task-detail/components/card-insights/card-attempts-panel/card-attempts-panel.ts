import { ChangeDetectionStrategy, Component, computed, inject, input, output } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { HostAliasService } from '../../../../../components/identity-chip/host-alias.service';
import { formatDayTime } from '../../../../../services/format.util';
import type { RunRecord } from '../../../../run-timeline';
import { runCardStatusLabel, runCardStatusTone } from '../../protocol-pane/run-timeline/run-timeline-status';
import { spanText } from '../card-time.util';

/** The attempts of the agent, newest first. A row opens the log of its run. */
@Component({
  selector: 'app-card-attempts-panel',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [StatusIndicatorComponent],
  templateUrl: './card-attempts-panel.html',
  styleUrl: './card-attempts-panel.scss',
})
export class CardAttemptsPanelComponent {
  private readonly hosts = inject(HostAliasService);

  readonly runs = input<readonly RunRecord[]>([]);
  readonly openLog = output<RunRecord>();

  readonly rows = computed(() => {
    const latest = this.runs().at(-1)?.index;
    return [...this.runs()].reverse().map(run => {
      const label = runCardStatusLabel(run.status);
      return {
        run,
        result: label.charAt(0).toUpperCase() + label.slice(1),
        tone: runCardStatusTone(run.status, run.index === latest),
        machine: this.machine(run),
        from: formatDayTime(run.startedAt),
        duration: run.durationSeconds == null ? '–' : spanText(run.durationSeconds),
      };
    });
  });

  private machine(run: RunRecord): string {
    const location = run.executionLocation;
    if (!location || location.executionKind === 'none') return '–';
    const host = location.hostDisplayName?.trim();
    if (host) return host;
    return location.runnerId ? this.hosts.display(location.runnerId).label : location.executionKind === 'local' ? 'This Studio' : '–';
  }
}
