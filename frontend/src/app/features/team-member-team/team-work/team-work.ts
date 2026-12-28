import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, effect, inject, input, output, signal, untracked } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/loading-surface/loading-surface.component';
import type { Subscription } from 'rxjs';
import { JobsHubClient } from '../../../services/jobs-hub-client.service';
import { clearVisibleInterval, setVisibleInterval } from '../../../utils/visible-interval';
import type { TeamGrantRenewal, TeamManageVerification } from '../team-manage/team-manage';
import type { TeamRightsDuration } from '../../../models/team-standstill.model';
import { ActivityListComponent } from './activity-list/activity-list';
import { GoalListComponent } from './goal-list/goal-list';
import { NextListComponent } from './next-list/next-list';
import { StatePanelComponent } from './state-panel/state-panel';
import { clockText, readTeamWork, type TeamWork } from './team-work.model';

/** Several pushes in a row are one read. */
const PUSH_DELAY_MS = 1_000;
/** The hub names no team member session, so the page also reads on its own while it is visible. */
const READ_EVERY_MS = 60_000;

/** The Work tab of the Team page (AGT-5418): does the team work, how far are the goals, what is next, what was done. */
@Component({
  selector: 'app-team-work',
  imports: [ActivityListComponent, GoalListComponent, LoadingSurfaceComponent, NextListComponent, PendingButtonDirective, StatePanelComponent],
  templateUrl: './team-work.html',
  styleUrl: './team-work.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamWorkComponent {
  private readonly http = inject(HttpClient);
  private readonly hub = inject(JobsHubClient);
  readonly workspaceId = input.required<string>();
  /** Counts the actions after which the team is another one. */
  readonly refresh = input(0);
  readonly duration = input<TeamRightsDuration>('7-days');
  /** Address of the picture by member id, from the list of members the Team page holds. */
  readonly portraits = input<ReadonlyMap<string, string>>(new Map());
  readonly busy = input(false);
  readonly renewing = input(false);
  readonly verifying = input<TeamManageVerification | null>(null);
  readonly renewal = input<TeamGrantRenewal | null>(null);
  readonly renew = output<void>();

  protected readonly work = signal<TeamWork | null>(null);
  protected readonly failed = signal(false);
  protected readonly reading = signal(false);
  /** The time of the last answer; every relative text counts from it. */
  protected readonly now = signal(new Date());
  protected readonly clockText = clockText;
  private request: Subscription | null = null;

  constructor() {
    effect(() => {
      this.workspaceId();
      untracked(() => { this.work.set(null); this.failed.set(false); });
    });
    effect(() => {
      this.workspaceId();
      this.refresh();
      untracked(() => this.read());
    });
    let known = false;
    effect(onCleanup => {
      this.hub.orchestratorContextsRevision();
      this.hub.workbenchCatalogueRevision();
      if (!known) { known = true; return; }
      const timer = setTimeout(() => this.read(), PUSH_DELAY_MS);
      onCleanup(() => clearTimeout(timer));
    });
    const timer = setVisibleInterval(() => this.read(), READ_EVERY_MS);
    const forget = this.hub.onReconnected(() => this.read());
    inject(DestroyRef).onDestroy(() => {
      clearVisibleInterval(timer);
      forget();
      this.request?.unsubscribe();
    });
  }

  /** The latest read wins; a failed one keeps the earlier answer on the screen. */
  protected read(): void {
    this.request?.unsubscribe();
    this.reading.set(true);
    this.request = this.http.get<unknown>(`/api/workspaces/${encodeURIComponent(this.workspaceId())}/team-members/brief`,
      { params: { view: 'work' } }).subscribe({
      next: answer => {
        const work = readTeamWork(answer);
        this.reading.set(false);
        this.failed.set(!work);
        if (!work) return;
        this.now.set(new Date());
        this.work.set(work);
      },
      error: () => { this.reading.set(false); this.failed.set(true); },
    });
  }
}
