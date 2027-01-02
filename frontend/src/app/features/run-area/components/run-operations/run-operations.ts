import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { map, timer } from 'rxjs';
import { FirstLoadComponent } from '../../../../components/first-load/first-load';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { TechnicalDetailsComponent } from '../../../../components/technical-details/technical-details';
import type { TaskInfo } from '../../../../models/task.model';
import { laneAge } from '../../../../models/work-lanes';
import { WorkspaceScopeService } from '../../../../services/workspace-scope.service';
import { BackupStatusPanelComponent, isBackupOverview, overviewLabel, overviewTone, type BackupOverview } from '../../../backups';
import { EnvironmentHealthOverviewComponent } from '../../../environment-health';
import { HostRecoveryPanelComponent } from '../../../host-recovery';
import { ServerReadinessPanelComponent } from '../../../server-readiness';
import { taskReference } from '../../../work-area';
import { deployNumber, formatUtc, infrastructureEscalations, infrastructureKind, liveDeploy, shortSha, studioInstallation } from '../../models/run-figures';
import { firstLoad, settledBy, type FirstLoadRead } from '../../../../utils/first-load';
import type { RunMatrix, RunUsageSnapshot } from '../../models/run-sources';
import { recentDeployRecords } from '../../models/run-deploy-records';

/**
 * Increment 3 Operations page (AGT-5023). Overview: production from the
 * deploy matrix, infrastructure escalations from the board feed, backups from
 * `GET /api/operator/backups` and coding slots from the usage snapshot.
 * Monitoring embeds the server readiness and environment health views;
 * Backups embeds the backup status panel. Topology is the Structure view.
 */
@Component({
  selector: 'app-run-operations',
  imports: [BackupStatusPanelComponent, EnvironmentHealthOverviewComponent, FirstLoadComponent, HostRecoveryPanelComponent, ServerReadinessPanelComponent, StatusIndicatorComponent,
    TechnicalDetailsComponent],
  templateUrl: './run-operations.html',
  styleUrl: './run-operations.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RunOperationsComponent {
  readonly view = input.required<'overview' | 'monitoring' | 'incidents' | 'recovery'>();
  /** The usage snapshot the shell reads (`GET /api/usage/cockpit`). */
  readonly usage = input<RunUsageSnapshot | null>(null);
  readonly usageRead = input.required<FirstLoadRead>();

  /** AGT-5115: escalations of the header's workspace; production, backups and slots are shared. */
  private readonly scope = inject(WorkspaceScopeService);
  private readonly http = inject(HttpClient);
  private readonly clock = toSignal(timer(0, 60_000).pipe(map(() => Date.now())), { initialValue: Date.now() });

  protected readonly matrix = firstLoad(this.http.get<RunMatrix>('/api/deploy/matrix'));
  protected readonly backupRead = firstLoad(this.http.get<unknown>('/api/operator/backups').pipe(map((value): BackupOverview => {
    if (!isBackupOverview(value)) throw new Error('GET /api/operator/backups gave no backup overview.');
    return value;
  })));
  protected readonly production = computed(() => studioInstallation(this.matrix.value()));
  private readonly deployRecords = firstLoad(recentDeployRecords(this.http), 60_000);
  /** The deploy number comes from the records; without them the tile names the version. */
  protected readonly productionRead = settledBy(this.matrix, this.deployRecords);
  protected readonly missingRecordVersion = computed(() => this.deployRecords.value()?.missingRecordVersion);
  protected readonly productionNumber = computed(() =>
    deployNumber(liveDeploy(this.production()?.installation, this.deployRecords.value()?.items ?? [])));
  /** AGT-5403: without a board answer the page shows skeletons, not zeros. */
  protected readonly board = this.scope.boardRead;
  protected readonly escalated = computed(() => this.scope.grouped().escalated ?? []);
  protected readonly infrastructure = computed(() => infrastructureEscalations(this.scope.grouped()));
  protected readonly coding = computed(() => this.usage()?.slots.find(pool => pool.name === 'remote') ?? null);

  protected readonly backupInactive = computed(() => {
    const overview = this.backupRead.value();
    return overview && !overview.running && (overview.state === 'not-configured' || overview.state === 'disabled');
  });
  protected readonly backupLabel = overviewLabel;
  protected readonly backupTone = overviewTone;
  protected readonly infrastructureKind = infrastructureKind;
  protected readonly reference = taskReference;
  protected readonly utc = formatUtc;
  protected readonly sha = shortSha;

  /** A failed tile holds its "Try again" button, so it is not a link then. */
  protected linkUnlessFailed(read: FirstLoadRead, href: string): string | null {
    return read.state() === 'failed' ? null : href;
  }

  protected since(task: TaskInfo): string {
    return laneAge({ enteredLaneAt: task.parkedBlocker?.parkedAt ?? task.enteredLaneAt, lastActivity: task.lastActivity }, this.clock());
  }
}
