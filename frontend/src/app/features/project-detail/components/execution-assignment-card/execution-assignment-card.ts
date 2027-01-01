import { ProjectSettingsReads } from '../../../../services/project-settings-reads.service';
import { hostStatusIndicatorTone } from '../../../remote-hosts/models/remote-host.model';
import { SettingGroupComponent } from '@studio/ui/components/setting-group/setting-group.component';
import { SettingRowComponent } from '@studio/ui/components/setting-row/setting-row.component';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { SegmentedControlComponent } from '@studio/ui/components/segmented-control/segmented-control.component';
import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  OnInit,
  computed,
  inject,
  input,
  signal,
  output,
} from '@angular/core';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { catchError, firstValueFrom, of, switchMap, throwError } from 'rxjs';
import {
  HOST_CLASS_LOCATIONS,
  RemoteHostsService,
  codingLocationUnavailableReason,
  isHostClassLocation,
  qualifiesForHostClass,
  type RemoteHost,
} from '../../../remote-hosts';
import { AuthSessionState } from '../../../../services/auth.service';
import { normalizeProjectRegistryEntries, type ProjectRegistryRead } from '../../../../models/project-registry';
import type { ProjectPlacement } from '../../../remote-hosts/models/deployment-checkpoints';
import { TaskService } from '../../../../services/task.service';

interface SavedPlacement extends ProjectPlacement { version: number }

const UNPINNED = '';

type ProbeState = 'pending' | 'running' | 'passed' | 'failed';
type ProbeKey = 'code' | 'branch' | 'toolchain' | 'noop';

interface ProbeCheck {
  key: ProbeKey;
  label: string;
  detail: string;
  state: ProbeState;
}

interface ProbeResult {
  key: ProbeKey;
  label: string;
  detail: string;
  passed: boolean;
}

interface ProjectExecutionSettings {
  localCodingAdmitted?: boolean;
  pickupMode?: 'auto' | 'manual' | 'paused';
  executionLocation?: string;
  executionRunner?: string | null;
  remoteExecutionEnabled?: boolean;
  integrationBranch?: string;
  maxParallelism?: number;
}

const PROBE_TONES: Record<ProbeState, StatusTone> = { passed: 'success', failed: 'danger', running: 'running', pending: 'neutral' };

export function probeCheckTone(state: ProbeState): StatusTone {
  return PROBE_TONES[state] ?? 'neutral';
}

@Component({
  selector: 'app-execution-assignment-card',
  standalone: true,
  imports: [SettingGroupComponent, SettingRowComponent, StatusIndicatorComponent, SegmentedControlComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './execution-assignment-card.html',
  styleUrl: './execution-assignment-card.scss',
})
export class ExecutionAssignmentCardComponent implements OnInit {
  readonly projectName = input.required<string>();
  /** The first setup step the settings page still misses. */
  readonly nextStep = input<string | null>(null);
  readonly saved = output<void>();
  private readonly destroyRef = inject(DestroyRef);
  readonly hostTone = hostStatusIndicatorTone;
  readonly probeTone = probeCheckTone;

  private readonly http = inject(HttpClient);
  private readonly settings = inject(ProjectSettingsReads);
  private readonly tasks = inject(TaskService);
  private readonly auth = inject(AuthSessionState);
  private readonly placement = signal<SavedPlacement | null>(null);
  private placementUrl: string | null = null;
  readonly managedPlacement = signal(false);
  readonly hostRegistry = inject(RemoteHostsService);

  readonly selectedHostId = signal('local');
  readonly pickupMode = signal<'auto' | 'manual' | 'paused'>('manual');
  readonly localCodingAdmitted = signal(false);
  readonly integrationBranch = signal('');
  readonly maxParallelism = signal(1);
  /** Host the delivery preflight and probe read while a class location is selected. */
  readonly classProbeHostId = signal<string | null>(null);
  readonly saving = signal(false);
  readonly saveError = signal<string | null>(null);
  readonly saveConfirmation = signal<string | null>(null);
  readonly probing = signal(false);
  private readonly probeRun = signal<{ hostId: string | null; checks: ProbeCheck[] }>({ hostId: null, checks: initialChecks() });
  private probeGeneration = 0;

  readonly assignableHosts = computed(() => this.hostRegistry.hosts().filter(host =>
    host.status !== 'retired' && (!this.managedPlacement() || (host.role === 'remote' && host.serviceRole === 'coding'))));
  readonly hostId = (host: RemoteHost) => this.managedPlacement() ? host.clientId || host.id : host.id;
  readonly unavailableReason = (host: RemoteHost) =>
    codingLocationUnavailableReason(host, this.localCodingAdmitted());
  readonly unavailableHosts = computed(() => this.assignableHosts().flatMap(host => {
    const reason = this.unavailableReason(host);
    return reason ? [{ id: host.id, name: host.role === 'local' ? 'Local' : host.name, reason }] : [];
  }));
  readonly hostClasses = HOST_CLASS_LOCATIONS;
  readonly selectedClass = computed(() =>
    isHostClassLocation(this.selectedHostId())
      ? HOST_CLASS_LOCATIONS.find(item => item.id === this.selectedHostId().toLowerCase())
        ?? { id: this.selectedHostId(), label: this.selectedHostId(), capability: '' }
      : null,
  );
  readonly qualifyingHosts = computed(() => {
    const location = this.selectedClass()?.id;
    return location ? this.assignableHosts().filter(host => qualifiesForHostClass(host, location)) : [];
  });
  readonly selectedHost = computed(() =>
    this.selectedClass() ? null
      : this.assignableHosts().find((host) => this.hostId(host) === this.selectedHostId()) ?? null,
  );
  /** The concrete host the preflight and probe describe: the pinned host or the chosen qualifying host. */
  readonly probeHost = computed(() => {
    if (!this.selectedClass()) return this.selectedHost();
    const hosts = this.qualifyingHosts();
    return hosts.find(host => host.id === this.classProbeHostId()) ?? hosts[0] ?? null;
  });
  /** Probe results stay bound to the host that was probed; another host shows a fresh probe. */
  readonly checks = computed(() => {
    const run = this.probeRun();
    return run.hostId === null || run.hostId === this.probeHost()?.id ? run.checks : initialChecks();
  });
  readonly preflightFor = (host: RemoteHost | null) =>
    (host?.projectPreflights ?? []).find(preflight =>
      preflight.projectName.localeCompare(this.projectName(), undefined, { sensitivity: 'accent' }) === 0
      && (!this.integrationBranch() || preflight.targetBranch === this.integrationBranch()),
    ) ?? null;
  readonly deliveryPreflight = computed(() => this.preflightFor(this.probeHost()));
  readonly latestProviderRefusal = computed(() =>
    this.hostRegistry.providerRefusals()[0] ?? null,
  );
  readonly probePassed = computed(() =>
    this.checks().length === 4 && this.checks().every((check) => check.state === 'passed'),
  );
  readonly pickupModes = [
    { id: 'auto' as const, label: 'Auto', hint: 'Offer ready tasks automatically at the selected location.' },
    { id: 'manual' as const, label: 'Manual', hint: 'Only explicit task starts are admitted.' },
    { id: 'paused' as const, label: 'Paused', hint: 'Hold automatic pickup while keeping the selected location.' },
  ];
  readonly segmentedPickupModes = this.pickupModes.map(mode => ({ value: mode.id, label: mode.label, tooltip: mode.hint, testid: 'project-pickup-mode-' + mode.id }));

  ngOnInit(): void {
    this.hostRegistry.ensureLoaded();
    if (this.auth.status()?.profile !== 'networked') {
      this.loadLocalSettings();
      return;
    }
    this.managedPlacement.set(true);
    this.selectedHostId.set(UNPINNED);
    this.loadPlacement();
  }

  private loadPlacement(): void {
    this.saving.set(true);
    this.placement.set(null);
    this.placementUrl = null;
    const notFound = (error: unknown) => error instanceof HttpErrorResponse && error.status === 404;
    this.http.get<ProjectRegistryRead[]>('/api/v1/projects').pipe(
      catchError(error => notFound(error) && !this.auth.status()?.standaloneTaskServer
        ? of(null) : throwError(() => error)),
      switchMap(projects => {
        if (!projects) return of(null);
        const entries = normalizeProjectRegistryEntries(projects).filter(project => !project.archived);
        const project = entries.find(entry => entry.id === this.projectName())
          ?? entries.find(entry => entry.displayName === this.projectName());
        if (!project) return of(null);
        this.placementUrl = `/api/v1/projects/${encodeURIComponent(project.id)}/placement`;
        return this.http.get<SavedPlacement>(this.placementUrl).pipe(
          catchError(error => notFound(error) ? of({ requiredCapabilities: [], pinnedRunnerId: null,
            maxParallelism: 1, version: 0 }) : throwError(() => error)));
      }),
    ).subscribe({
      next: placement => {
        this.saving.set(false);
        if (!placement) {
          this.managedPlacement.set(false);
          this.loadLocalSettings();
          return;
        }
        this.placement.set(placement);
        this.selectedHostId.set(placement.pinnedRunnerId ?? UNPINNED);
      },
      error: () => {
        this.saving.set(false);
        this.saveError.set('Project placement could not be read. Reopen Project Settings to retry.');
      },
    });
  }

  private loadLocalSettings(): void {
    this.settings.read<ProjectExecutionSettings>(this.projectName())
      .subscribe({
        next: (project) => {
          this.pickupMode.set(project?.pickupMode || 'manual');
          if (project?.pickupMode) this.tasks.recordProjectPickupMode(this.projectName(), project.pickupMode);
          this.localCodingAdmitted.set(project?.localCodingAdmitted ?? false);
          this.integrationBranch.set(project?.integrationBranch ?? '');
          this.maxParallelism.set(Math.max(1, project?.maxParallelism ?? 1));
          this.selectedHostId.set(
            project?.executionLocation
            || (project?.remoteExecutionEnabled === false ? 'local' : project?.executionRunner)
            || 'local',
          );
        },
      });
  }

  setPickupMode(mode: 'auto' | 'manual' | 'paused'): void {
    if (mode === this.pickupMode() || this.saving()) return;
    const previous = this.pickupMode();
    this.pickupMode.set(mode);
    this.saving.set(true);
    this.saveError.set(null);
    this.saveConfirmation.set(null);
    this.http
      .put<ProjectExecutionSettings>(
        `/api/projects/${encodeURIComponent(this.projectName())}/execution-runner`,
        { pickupMode: mode },
      )
      .subscribe({
        next: (response) => {
          this.pickupMode.set(response.pickupMode || mode);
          this.tasks.recordProjectPickupMode(this.projectName(), this.pickupMode());
          this.saving.set(false);
          this.log('pickup-mode-saved', { pickupMode: this.pickupMode() });
        },
        error: () => {
          this.pickupMode.set(previous);
          this.saving.set(false);
          this.saveError.set('Pickup mode could not be saved. The previous mode is still active.');
          this.log('pickup-mode-failed', { requestedPickupMode: mode, restoredPickupMode: previous });
        },
      });
  }

  assign(hostId: string): void {
    if (this.saving()) return;
    if (this.managedPlacement()) {
      this.assignPlacement(hostId);
      return;
    }
    if (isHostClassLocation(hostId)) {
      if (!HOST_CLASS_LOCATIONS.some(item => item.id === hostId)) return;
    } else {
      const host = this.assignableHosts().find(candidate => candidate.id === hostId);
      if (!host || this.unavailableReason(host)) return;
    }
    const previous = this.selectedHostId();
    this.selectedHostId.set(hostId);
    this.resetProbe();
    this.saving.set(true);
    this.saveError.set(null);
    this.saveConfirmation.set(null);
    this.http
      .put<ProjectExecutionSettings>(
        `/api/projects/${encodeURIComponent(this.projectName())}/execution-runner`,
        {
          executionLocation: hostId,
        },
      )
      .subscribe({
        next: (response) => {
          this.selectedHostId.set(response.executionLocation || response.executionRunner || 'local');
          this.saving.set(false);
          this.saveConfirmation.set('Execution location saved.');
          this.emitSaved();
          this.log('assignment-saved', { hostId: this.selectedHostId() });
        },
        error: () => {
          this.selectedHostId.set(previous);
          this.saving.set(false);
          this.saveError.set('Assignment could not be saved. The previous location is still active.');
          this.log('assignment-failed', { requestedHostId: hostId, restoredHostId: previous });
        },
      });
  }

  private assignPlacement(hostId: string): void {
    const current = this.placement();
    if (!current || !this.placementUrl) return;
    const host = this.assignableHosts().find(candidate => this.hostId(candidate) === hostId);
    if (hostId !== UNPINNED && (!host || this.unavailableReason(host))) return;
    this.selectedHostId.set(hostId);
    this.resetProbe();
    this.saving.set(true);
    this.saveError.set(null);
    this.saveConfirmation.set(null);
    this.http.put<SavedPlacement>(this.placementUrl, {
      pinnedRunnerId: hostId || null,
      requiredCapabilities: current.requiredCapabilities,
      maxParallelism: current.maxParallelism,
      expectedVersion: current.version,
    }).subscribe({
      next: placement => {
        this.placement.set(placement);
        this.selectedHostId.set(placement.pinnedRunnerId ?? UNPINNED);
        this.saving.set(false);
        this.saveConfirmation.set('Execution location saved.');
        this.emitSaved();
      },
      error: () => {
        this.selectedHostId.set(current.pinnedRunnerId ?? UNPINNED);
        this.saveError.set('Execution location could not be saved. Read the current project placement and try again.');
        this.loadPlacement();
      },
    });
  }

  /** The write can end after the person left the topic. */
  private emitSaved(): void {
    if (!this.destroyRef.destroyed) this.saved.emit();
  }

  placementUnavailable(): boolean {
    return this.managedPlacement() && !this.placement();
  }

  selectProbeHost(hostId: string): void {
    if (hostId === this.probeHost()?.id) return;
    this.classProbeHostId.set(hostId);
    this.resetProbe();
  }

  async runProbe(): Promise<void> {
    const host = this.probeHost();
    if (!host || this.probing()) return;

    const generation = ++this.probeGeneration;
    this.probing.set(true);
    this.saveError.set(null);
    this.probeRun.set({ hostId: host.id, checks: initialChecks() });
    this.log('probe-started', { hostId: host.id });

    this.updateChecks(checks => checks.map(check => ({ ...check, state: 'running' as ProbeState, detail: 'Checking…' })));
    try {
      const results = await firstValueFrom(this.http.post<ProbeResult[]>(
        `/api/projects/${encodeURIComponent(this.projectName())}/execution-readiness-probe`,
        { hostId: host.id },
      ));
      if (generation !== this.probeGeneration) return;
      this.probeRun.set({ hostId: host.id, checks: results.map(result => ({
        key: result.key, label: result.label, detail: result.detail,
        state: (result.passed ? 'passed' : 'failed') as ProbeState,
      })) });
    } catch {
      if (generation !== this.probeGeneration) return;
      this.updateChecks(checks => checks.map(check => ({
        ...check, state: 'failed' as ProbeState, detail: 'Readiness probe could not reach the server.',
      })));
    }

    this.probing.set(false);
    this.log('probe-finished', { hostId: host.id, passed: this.probePassed() });
  }

  private resetProbe(): void {
    this.probeGeneration += 1;
    this.probing.set(false);
    this.probeRun.set({ hostId: null, checks: initialChecks() });
  }

  private updateChecks(update: (checks: ProbeCheck[]) => ProbeCheck[]): void {
    this.probeRun.update(run => ({ ...run, checks: update(run.checks) }));
  }

  private log(event: string, detail: Record<string, unknown>): void {
    console.info(`[project-execution] ${event}`, {
      event: `project-execution.${event}`,
      project: this.projectName(),
      ...detail,
    });
  }
}

function initialChecks(): ProbeCheck[] {
  return [
    { key: 'code', label: 'Code channel', detail: 'Git origin access for this project.', state: 'pending' },
    { key: 'branch', label: 'Integration branch', detail: 'The configured integration branch is available.', state: 'pending' },
    { key: 'toolchain', label: 'Toolchain', detail: 'The detected stack and a coding CLI are available.', state: 'pending' },
    { key: 'noop', label: 'Host readiness', detail: 'The coding host is ready to accept work.', state: 'pending' },
  ];
}
