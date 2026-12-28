import { DatePipe, DecimalPipe, formatDate } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, LOCALE_ID, output, signal } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { FirstLoadComponent } from '../../../components/first-load/first-load';
import { OwnerStepUpComponent } from '../../../components/owner-step-up/owner-step-up';
import { teamHref } from '../../../core/navigation/studio-route';
import type { StepUpTarget } from '../../../models/step-up.model';
import type { RegistryWorkspaceListItem } from '../../../models/task.model';
import { versionHistoryUrl, type VersionHistory } from '../../../models/version-history';
import { TeamTemplateApi } from '../../../services/team-template-api';
import type { FirstLoadRead } from '../../../utils/first-load';
import { AssignmentPanelComponent } from '../assignment-panel/assignment-panel';
import { dispatchRoute } from '../dispatch-review/dispatch-review.model';
import { skillLibraryPath } from '../skill-library/skill-library.model';
import { TEAM_RIGHTS_DURATIONS, type TeamRightsDuration } from '../../../models/team-standstill.model';
import { memberNames, NO_TEAM_RIGHTS, type TeamRights } from '../team-rights.model';
import { TeamMonthlyReviewsComponent, type ReviewMember } from '../team-monthly-reviews/team-monthly-reviews';

export type TeamManageAction = 'renew' | 'stop' | 'duration';
/** The row whose request the server refused, and exactly that request to confirm. */
export interface TeamManageVerification { row: TeamManageAction; target: StepUpTarget }
export interface TeamManageTarget { page: string; issueId?: string }
/** The answer of a team renewal and the workspace it belongs to. */
export interface TeamGrantRenewal {
  workspaceId: string;
  /** With `untilEnded`, `expiresAt` is the day the grant pauses without a completed run, not its end. */
  grants: { principalId: string; expiresAt: string; untilEnded?: boolean }[];
  skipped: { instanceId: string; displayName: string; roleTitle: string; reason: string }[];
}
interface TeamManageTotals { used: number; allocated: number; pool: number }
interface IssueLine { id: string; kind: string; masthead: string; publishedAtUtc?: string | null; periodStart: string }

/** The settings of the team as one list: a row names the setting, says in one sentence what it does and carries its buttons. */
@Component({
  selector: 'app-team-manage',
  imports: [DatePipe, DecimalPipe, FirstLoadComponent, PendingButtonDirective, DisclosureMarkerComponent, OwnerStepUpComponent,
    AssignmentPanelComponent, TeamMonthlyReviewsComponent],
  templateUrl: './team-manage.html',
  styleUrl: './team-manage.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamManageComponent {
  private readonly http = inject(HttpClient);
  private readonly templates = inject(TeamTemplateApi);
  private readonly locale = inject(LOCALE_ID);
  readonly workspace = input.required<RegistryWorkspaceListItem>();
  readonly owner = input(false);
  /** False until the team list of this workspace has arrived; figures stay out until then. */
  readonly ready = input(false);
  readonly memberCount = input.required<number>();
  readonly roleCount = input.required<number>();
  readonly rights = input<TeamRights>(NO_TEAM_RIGHTS);
  /** The duration being saved, until the server confirms or refuses it. */
  readonly chosenDuration = input<TeamRightsDuration | null>(null);
  readonly totals = input.required<TeamManageTotals>();
  /** The read behind the totals; the page below this list offers its retry (AGT-5403). */
  readonly read = input.required<FirstLoadRead>();
  readonly members = input<readonly ReviewMember[]>([]);
  readonly busy = input(false);
  /** The action whose request is running. */
  readonly pending = input<TeamManageAction | null>(null);
  /** The action the server refused until the owner proves a second factor. */
  readonly verifying = input<TeamManageVerification | null>(null);
  readonly renewal = input<TeamGrantRenewal | null>(null);
  readonly refresh = input(0);
  readonly openView = output<TeamManageTarget>();
  /** Runs the action; emitted again once the second factor it asked for is verified. */
  readonly run = output<Exclude<TeamManageAction, 'duration'>>();
  /** Saves a duration; emitted again once the second factor it asked for is verified. */
  readonly durationChosen = output<TeamRightsDuration>();
  readonly changed = output<void>();

  protected readonly dispatchRoute = dispatchRoute;
  protected readonly reviewsOpen = signal(false);
  private readonly now = signal(Date.now());
  private readonly chosenProject = signal('');
  protected readonly projects = computed(() => this.workspace().projects.filter(project => !project.archived));
  protected readonly project = computed(() =>
    this.projects().find(project => project.id === this.chosenProject()) ?? this.projects()[0]);
  protected readonly permissionEnded = computed(() => {
    const end = this.rights().endsAt;
    return !!end && Date.parse(end) <= this.now();
  });
  protected readonly durations = TEAM_RIGHTS_DURATIONS;
  protected readonly shownDuration = computed(() => this.chosenDuration() ?? this.rights().duration);
  protected readonly pausedNames = computed(() => memberNames(this.rights().paused));
  protected readonly renewLabel = computed(() => this.rights().paused.length ? 'Continue'
    : TEAM_RIGHTS_DURATIONS.find(option => option.value === this.rights().duration)?.renew ?? 'Renew now');
  protected readonly renewed = computed(() => {
    const result = this.renewal();
    if (result?.workspaceId !== this.workspace().id) return null;
    return {
      members: count(new Set(result.grants.map(grant => grant.principalId)).size, 'member'),
      until: result.grants.filter(grant => !grant.untilEnded).map(grant => grant.expiresAt).sort()[0] ?? null,
      skipped: result.skipped.map(member => ({
        ...member, href: teamHref({ kind: 'team', teamMemberId: member.instanceId, workspaceId: result.workspaceId }),
      })),
    };
  });
  private readonly teamChangedAt = signal<string | null>(null);
  protected readonly membersSummary = computed(() => {
    const changed = this.teamChangedAt();
    const members = this.ready() ? count(this.memberCount(), 'member') : '';
    const last = changed ? 'last changed on ' + this.day(changed) : '';
    return [members, last].filter(part => part).join(', ') || 'Members of ' + this.workspace().displayName;
  });
  private readonly templateCount = signal<number | null>(null);
  private readonly skillCount = signal<number | null>(null);
  protected readonly catalogueSummary = computed(() => [
    count(this.ready() ? this.roleCount() : null, 'role'),
    count(this.templateCount(), 'template'),
    count(this.skillCount(), 'skill'),
  ].filter(part => part).join(', '));
  /** Undefined while loading, null when no weekly issue exists. */
  protected readonly issue = signal<IssueLine | null | undefined>(undefined);
  protected readonly issueFailed = signal(false);

  constructor() {
    effect(onCleanup => {
      const workspace = this.workspaceId();
      const owner = this.owner();
      this.templateCount.set(null);
      this.skillCount.set(null);
      this.issue.set(undefined);
      this.issueFailed.set(false);
      const requests = [
        this.http.get<unknown[]>(skillLibraryPath(workspace)).subscribe({
          next: skills => this.skillCount.set(Array.isArray(skills) ? skills.length : null),
          error: () => this.skillCount.set(null),
        }),
        this.http.get<IssueLine[]>(`/api/workspaces/${encodeURIComponent(workspace)}/team-members/issues`).subscribe({
          next: rows => this.issue.set((Array.isArray(rows) ? rows : []).find(row => row.kind === 'weekly') ?? null),
          error: () => this.issueFailed.set(true),
        }),
        ...(owner ? [this.templates.list(workspace).subscribe({
          next: catalogue => this.templateCount.set(catalogue?.templates?.length ?? null),
          error: () => this.templateCount.set(null),
        })] : []),
      ];
      onCleanup(() => requests.forEach(request => request.unsubscribe()));
    });
    effect(onCleanup => {
      this.refresh();
      this.now.set(Date.now());
      this.teamChangedAt.set(null);
      const request = this.http.get<VersionHistory<{ atUtc: string }>>(versionHistoryUrl('team', this.workspaceId())).subscribe({
        next: history => {
          const current = history?.entries?.find(entry => entry.version === history.current) ?? history?.entries?.[0];
          this.teamChangedAt.set(current?.change?.atUtc ?? current?.atUtc ?? null);
        },
        error: () => this.teamChangedAt.set(null),
      });
      onCleanup(() => request.unsubscribe());
    });
  }

  private readonly workspaceId = computed(() => this.workspace().id);

  protected chooseProject(id: string): void { this.chosenProject.set(id); }

  /** A day of another year names the year. */
  protected day(iso: string, zone?: string): string {
    const sameYear = new Date(iso).getFullYear() === new Date(this.now()).getFullYear();
    return formatDate(iso, sameYear ? 'd MMMM' : 'd MMMM y', this.locale, zone);
  }
}

function count(value: number | null, noun: string): string {
  return value === null ? '' : `${value.toLocaleString('en-US')} ${noun}${value === 1 ? '' : 's'}`;
}
