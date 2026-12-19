import { DOCUMENT } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { forkJoin, from, map, of } from 'rxjs';
import { WorkspaceOverlaysService } from '../../../../core/workspace/workspace-overlays.service';
import { AuthSessionState } from '../../../../services/auth.service';
import { TaskService } from '../../../../services/task.service';
import { BUILD_SHA_HEADER } from '../../../../services/build-update-notice.service';
import { gateWorkerReporting } from '../../../../models/gate-worker.model';
import { isBackupOverview, overviewLabel, overviewTone, type BackupOverview } from '../../../backups';
import { healthLabel, healthTone, indicatorTone, TaskServerService } from '../../../task-server';
import { LoadingSurfaceComponent, PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { readExecutionEvidence } from '../../services/execution-evidence-poll';

interface InstallationEnvironment {
  controlHost: string;
  gateHost: string | null;
  gateWorkers?: readonly { id: string; name: string; slots: number; busy: number; lastHeartbeat: string }[];
}

interface InstallationHostRelease {
  runnerId: string;
  name: string;
  hostId: string;
  role: string;
  release: { version: string } | null;
  heartbeatStale: boolean;
  alarmDue: boolean;
}

@Component({
  selector: 'app-installation-overview',
  imports: [LoadingSurfaceComponent, PendingButtonDirective, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './installation-overview.component.html',
  styleUrl: './installation-overview.component.scss',
})
export class InstallationOverviewComponent {
  protected readonly overlays = inject(WorkspaceOverlaysService);
  private readonly auth = inject(AuthSessionState);
  private readonly tasks = inject(TaskService);
  private readonly taskServer = inject(TaskServerService);
  private readonly http = inject(HttpClient);
  private readonly destroy = inject(DestroyRef);
  protected readonly origin = inject(DOCUMENT).location.origin;

  protected readonly loading = signal(false);
  protected readonly studio = signal<{ version: string | null; commit: string | null } | null>(null);
  protected readonly environment = signal<InstallationEnvironment | null>(null);
  protected readonly gateWorkerReporting = gateWorkerReporting;
  protected readonly releases = signal<readonly InstallationHostRelease[] | null>(null);
  protected readonly backup = signal<BackupOverview | null>(null);
  protected readonly roster = signal<number | null>(null);
  protected readonly connection = computed(() => this.taskServer.status()?.connection);
  protected readonly backupLabel = overviewLabel;
  protected readonly backupTone = overviewTone;
  protected readonly serverLabel = healthLabel;
  protected readonly serverTone = (state: Parameters<typeof healthTone>[0]) => indicatorTone(healthTone(state));
  protected readonly loadingBoard = this.tasks.loading;
  protected readonly boardError = this.tasks.error;
  protected readonly openCards = computed(() => {
    const { completed: _completed, archive: _archive, review: _review, ...open } = this.tasks.grouped();
    const cards = Object.values(open).flat();
    return { total: cards.length, projects: new Set(cards.map(card => card.projectName || card.watchPath)).size };
  });

  constructor() {
    this.reload();
  }

  protected reload(): void {
    if (this.loading()) return;
    this.loading.set(true);
    const owner = this.auth.status()?.user?.role === 'owner';
    const requests = forkJoin({
      studio: readExecutionEvidence(this.http.get<'ok' | { status: string; role: string }>('/healthz', { observe: 'response' }).pipe(
        map(response => response.body === 'ok' || (response.body?.status === 'live' && response.body.role === 'studio-bff') ? {
          version: response.headers.get('X-Agent-Studio-Tag'),
          commit: response.headers.get(BUILD_SHA_HEADER)?.slice(0, 7) ?? null,
        } : null),
      )),
      environment: readExecutionEvidence(this.http.get<InstallationEnvironment>('/api/v1/management/environment')),
      releases: readExecutionEvidence(this.http.get<{ hosts: readonly InstallationHostRelease[] }>('/api/v1/management/host-releases')),
      backup: readExecutionEvidence(this.http.get<unknown>('/api/v1/management/backups')),
      roster: owner
        ? readExecutionEvidence(this.http.get<unknown[]>('/api/team-members/installation/team'))
        : of({ value: null }),
      taskServer: readExecutionEvidence(from(this.taskServer.reload())),
    });
    requests.pipe(takeUntilDestroyed(this.destroy)).subscribe(({ studio, environment, releases, backup, roster }) => {
      this.studio.set(studio.value);
      this.environment.set(environment.value?.controlHost ? environment.value : null);
      this.releases.set(Array.isArray(releases.value?.hosts) ? releases.value.hosts : null);
      this.backup.set(isBackupOverview(backup.value) ? backup.value : null);
      this.roster.set(Array.isArray(roster.value) ? roster.value.length : null);
      this.loading.set(false);
    });
  }

  protected hostState(host: InstallationHostRelease): { label: string; tone: StatusTone } {
    if (host.heartbeatStale) return { label: 'Heartbeat stale', tone: 'warning' };
    if (host.alarmDue) return { label: 'Behind Stable', tone: 'warning' };
    return { label: 'Reporting', tone: 'success' };
  }
}
