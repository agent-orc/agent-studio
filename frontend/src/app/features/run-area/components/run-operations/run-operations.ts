import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { map, timer } from 'rxjs';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { parkedBlockerLabel } from '../../../../models/parked-blocker-presentation';
import type { TaskInfo } from '../../../../models/task.model';
import { laneAge } from '../../../../models/work-lanes';
import { TaskService } from '../../../../services/task.service';
import { BackupStatusPanelComponent, isBackupOverview, overviewLabel, overviewTone, type BackupOverview } from '../../../backups';
import { EnvironmentHealthOverviewComponent } from '../../../environment-health';
import { ServerReadinessPanelComponent } from '../../../server-readiness';
import { taskReference } from '../../../work-area';
import { formatUtc, infrastructureEscalations, shortSha, studioInstallation } from '../../models/run-figures';
import { readValue, runRead } from '../../models/run-read';
import type { RunMatrix, RunUsageSnapshot } from '../../models/run-sources';
import { RunMissingComponent, type RunMissingSource } from '../run-missing/run-missing';

const MISSING: readonly RunMissingSource[] = [
  { part: 'Security', missing: 'No API reports certificate, port or access audits of the hosts.' },
  { part: 'Incidents', missing: 'No incident log API; environment incidents show under Monitoring.' },
  { part: 'Web and API traffic', missing: 'No request rate or error rate history API.' },
];

/**
 * Increment 3 Operations page (AGT-5023). Overview: production from the
 * deploy matrix, infrastructure escalations from the board feed, backups from
 * `GET /api/operator/backups` and coding slots from the usage snapshot.
 * Monitoring embeds the server readiness and environment health views;
 * Backups embeds the backup status panel. Topology is the Structure view.
 */
@Component({
  selector: 'app-run-operations',
  imports: [BackupStatusPanelComponent, EnvironmentHealthOverviewComponent, RunMissingComponent, ServerReadinessPanelComponent, StatusIndicatorComponent],
  templateUrl: './run-operations.html',
  styleUrl: './run-operations.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RunOperationsComponent {
  readonly view = input.required<'overview' | 'monitoring' | 'backups'>();
  /** The usage snapshot the shell reads (`GET /api/usage/cockpit`). */
  readonly usage = input<RunUsageSnapshot | null>(null);

  private readonly tasks = inject(TaskService);
  private readonly http = inject(HttpClient);
  private readonly clock = toSignal(timer(0, 60_000).pipe(map(() => Date.now())), { initialValue: Date.now() });

  protected readonly matrix = runRead(this.http.get<RunMatrix>('/api/deploy/matrix'));
  protected readonly backupRead = runRead(this.http.get<unknown>('/api/operator/backups'));
  protected readonly production = computed(() => studioInstallation(readValue(this.matrix())));
  protected readonly backups = computed<BackupOverview | null>(() => {
    const value = readValue(this.backupRead());
    return isBackupOverview(value) ? value : null;
  });
  protected readonly escalated = computed(() => this.tasks.grouped().escalated ?? []);
  protected readonly infrastructure = computed(() => infrastructureEscalations(this.tasks.grouped()));
  protected readonly coding = computed(() => this.usage()?.slots.find(pool => pool.name === 'remote') ?? null);

  protected readonly missing = MISSING;
  protected readonly backupLabel = overviewLabel;
  protected readonly backupTone = overviewTone;
  protected readonly blockerLabel = parkedBlockerLabel;
  protected readonly reference = taskReference;
  protected readonly utc = formatUtc;
  protected readonly sha = shortSha;

  protected since(task: TaskInfo): string {
    return laneAge({ enteredLaneAt: task.parkedBlocker?.parkedAt ?? task.enteredLaneAt, lastActivity: task.lastActivity }, this.clock());
  }
}
