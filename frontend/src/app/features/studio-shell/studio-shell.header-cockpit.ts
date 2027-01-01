import { DestroyRef, computed, effect, inject, signal, untracked, type Signal } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { toObservable, toSignal } from '@angular/core/rxjs-interop';
import { catchError, of, switchMap } from 'rxjs';

import type { RegistryWorkspaceListItem } from '../../models/task.model';
import { quickInterface, type LiveBuild } from './components/live-state-control/live-state-control';
import { StudioTabStateService } from '../../core/navigation/studio-tab-state.service';
import { ShellAccessService } from '../../services/shell-access.service';
import { clearVisibleInterval, setVisibleInterval } from '../../utils/visible-interval';
import { WorkspaceQuotaBoardState } from '../quota';
import {
  UsageCockpitService,
  UsageAlarmStateService,
  type UsageDetailFocus,
  type UsageDetailRequest,
} from '../usage-cockpit';

/** Quota admission changes with metered work, not per keystroke; one read a minute keeps the board current. */
const QUOTA_POLL_MS = 60_000;

/** The parts of the studio shell the header cockpit drives. */
export interface StudioHeaderHost {
  readonly registryWorkspaces: Signal<readonly RegistryWorkspaceListItem[]>;
  readonly projectWorkspaceId: Signal<string | null>;
  readonly activeProjectName: Signal<string | null>;
  readonly knownProjectNames: Signal<readonly string[]>;
}

/**
 * Studio-shell wiring for the workspace quota board and the footer usage
 * detail. It polls the cockpit projection for the active workspace and opens
 * the usage detail surface from the footer triggers.
 */
export class StudioHeaderCockpit {
  readonly shellAccess = inject(ShellAccessService);
  private readonly http = inject(HttpClient);
  /** The running build (`GET /api/system/version`), read for operators only. */
  readonly build = toSignal(toObservable(this.shellAccess.operator).pipe(
    switchMap(operator => operator
      ? this.http.get<LiveBuild>('/api/system/version').pipe(catchError(() => of(null)))
      : of(null)),
  ));
  readonly liveDeploy = computed(() => {
    const build = this.build();
    const quick = quickInterface(build);
    return build?.commit && /^[a-f0-9]{7,40}$/i.test(build.commit)
      ? `Live${build.version ? ' ' + build.version : ''} · ${quick ? `Interface ${quick.interface}, server ${quick.server}` : build.commit.slice(0, 9)}`
      : null;
  });
  private currentWorkspaceId: string | null | undefined;
  readonly usage = inject(UsageCockpitService);
  readonly alarms = inject(UsageAlarmStateService);
  private readonly tabs = inject(StudioTabStateService);
  private readonly quotaBoard = inject(WorkspaceQuotaBoardState);
  /** Workspace whose quota the board shows: the selected one, else the default (all-projects view). */
  private readonly quotaWorkspaceId = computed<string | null>(() => {
    const workspaces = this.host.registryWorkspaces();
    return (workspaces.find(ws => ws.id === this.host.projectWorkspaceId()) ?? workspaces.find(ws => ws.isDefault)
      ?? workspaces[0])?.id ?? null;
  });
  readonly detailFocus = signal<UsageDetailFocus | null>(null);
  readonly detailNow = signal(Date.now());
  readonly openRequest = signal<UsageDetailRequest | null>(null);

  constructor(private readonly host: StudioHeaderHost) {
    const destroyRef = inject(DestroyRef);
    this.usage.connect(destroyRef);
    effect(() => {
      const workspaceId = this.quotaWorkspaceId();
      untracked(() => this.loadQuota(workspaceId));
    });
    if (this.shellAccess.operator()) {
      const quotaPoll = setVisibleInterval(() => this.loadQuota(this.quotaWorkspaceId()), QUOTA_POLL_MS);
      destroyRef.onDestroy(() => clearVisibleInterval(quotaPoll));
    }
    effect(() => {
      const workspaceId = host.registryWorkspaces().find(ws => ws.id === host.projectWorkspaceId())?.id ?? null;
      if (workspaceId === this.currentWorkspaceId) return;
      this.currentWorkspaceId = workspaceId;
      this.usage.setWorkspace(workspaceId);
      this.alarms.reset();
      this.detailFocus.set(null);
      this.openRequest.set(null);
    });
    effect(() => {
      const snapshot = this.usage.snapshot();
      if (snapshot) untracked(() => this.alarms.ingest(snapshot));
    });
  }

  openGraph(): void {
    const projects = this.host.knownProjectNames();
    const projectName = this.host.activeProjectName() ?? (projects.length === 1 ? projects[0] : null);
    this.tabs.open({ kind: 'graph', projectName, options: {} });
  }

  onUsage(request: UsageDetailRequest): void {
    this.detailNow.set(Date.now());
    this.openRequest.set(request);
    this.detailFocus.set(request.section === 'cli' && request.cliId
      ? { kind: 'cli', cliId: request.cliId }
      : { kind: 'cost' });
  }

  private loadQuota(workspaceId: string | null): void {
    if (!this.shellAccess.operator()) return;
    if (workspaceId) this.quotaBoard.load(workspaceId);
    else this.quotaBoard.reset();
  }

  closeDetail(): void {
    this.detailFocus.set(null);
    this.openRequest.set(null);
  }
}
