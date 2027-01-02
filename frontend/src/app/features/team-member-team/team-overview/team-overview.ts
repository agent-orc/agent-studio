import { DatePipe, formatDate } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, LOCALE_ID, output, signal, TemplateRef } from '@angular/core';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { SegmentedControlComponent } from '@studio/ui/components/segmented-control/segmented-control.component';
import { catchError, from, mergeMap, of, toArray } from 'rxjs';
import { TeamStandstillComponent } from '../../../components/team-standstill/team-standstill';
import { lookHref, lookSummary } from '../../../domain/team/team-presentation';
import type { TeamStandstill } from '../../../models/team-standstill.model';
import type { RegistryWorkspaceListItem } from '../../../models/task.model';
import { versionHistoryUrl, type VersionHistory } from '../../../models/version-history';
import { DepartmentsViewComponent, type WorkspaceRows } from '../departments-view/departments-view';
import { TeamEditorAddComponent } from '../team-editor-add/team-editor-add';
import { editorPath, type TeamEditorState } from '../team-editor.model';
import type { TeamMemberCard } from '../team-member-team-view/team-member-team.model';
import { memberNames, NO_TEAM_RIGHTS, type TeamRights } from '../team-rights.model';
import { TeamRosterComponent } from '../team-roster/team-roster';

type OverviewTab = 'chart' | 'members' | 'departments';
export type TeamPageTab = 'work' | 'people' | 'manage';
interface TeamChange { decisionId: string; question: string; atUtc: string; actor: string; reason: string }

@Component({
  selector: 'app-team-overview',
  imports: [DatePipe, DisclosureMarkerComponent, SegmentedControlComponent,
    DepartmentsViewComponent, TeamEditorAddComponent, TeamRosterComponent, TeamStandstillComponent],
  templateUrl: './team-overview.html',
  styleUrl: './team-overview.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamOverviewComponent {
  private readonly http = inject(HttpClient);
  private readonly locale = inject(LOCALE_ID);
  readonly workspaces = input.required<readonly RegistryWorkspaceListItem[]>();
  readonly workspaceId = input.required<string>();
  /** Work and Manage render the projected content; People renders the views of this component. */
  readonly page = input<TeamPageTab>('people');
  readonly ready = input(false);
  readonly owner = input(false);
  readonly rights = input<TeamRights>(NO_TEAM_RIGHTS);
  /** Why the team stands still (AGT-5391). */
  readonly standstill = input<TeamStandstill | null>(null);
  readonly cards = input.required<readonly TeamMemberCard[]>();
  readonly modelCategories = input<readonly string[]>([]);
  readonly verification = input<TemplateRef<unknown>>();
  readonly busy = input(false);
  readonly refresh = input(0);
  readonly workspaceChanged = output<string>();
  readonly pageChanged = output<TeamPageTab>();
  readonly openView = output<string>();
  readonly saved = output<void>();
  readonly continueRights = output<void>();
  readonly failed = output<{ failure: unknown; member: string }>();

  readonly tab = signal<OverviewTab>('chart');
  protected readonly hiring = signal(false);
  protected readonly hiringNotice = signal('');
  protected readonly showingHistory = signal(false);
  protected readonly workspace = computed(() => this.workspaces().find(workspace => workspace.id === this.workspaceId()));
  protected readonly scope = computed(() => ({ workspaceId: this.workspaceId() }));
  private readonly overviewRefresh = signal(0);
  private readonly definition = signal<TeamEditorState | null>(null);
  private readonly projectTeams = signal<TeamEditorState[]>([]);
  protected readonly history = signal<VersionHistory<TeamChange> | null>(null);
  protected readonly historyError = signal(false);
  private readonly departmentRows = signal<WorkspaceRows | undefined>(undefined);
  protected readonly departmentMap = computed(() => ({ [this.workspaceId()]: this.departmentRows() }));
  protected readonly departmentIds = computed(() => {
    const rows = this.departmentRows();
    return new Set(Array.isArray(rows) ? rows.map(row => row.instanceId) : []);
  });
  protected readonly rosterTeam = computed(() => {
    const team = this.definition();
    if (!team) return null;
    const definitions = [team, ...this.projectTeams()].map(row => row.definition);
    return { ...team, definition: { ...team.definition,
      relations: definitions.flatMap(definition => definition.relations),
      rights: definitions.flatMap(definition => definition.rights),
    } };
  });
  /** Per member the way to the page "Look and voice", in the team that lists the member: its project before the workspace. */
  protected readonly looks = computed(() => {
    const workspace = this.definition();
    return new Map([...workspace ? [workspace] : [], ...this.projectTeams()].flatMap(({ scope, definition }) => definition.members
      .map(id => [id, { href: lookHref(scope?.projectId ?? this.workspaceId(), id), summary: lookSummary(definition, id) }] as const)));
  });
  /** Until when the rights of the team last. Ended rights are named in Manage; the Work tab has its own notice. */
  protected readonly rightsLine = computed(() => {
    if (!this.ready() || this.page() === 'work') return '';
    const { endsAt, untilEnded, paused } = this.rights();
    if (paused.length) return `Rights paused for ${memberNames(paused)}: no completed run for 30 days`;
    if (endsAt) return Date.parse(endsAt) > Date.now() ? `Rights last until ${formatDate(endsAt, 'd MMMM y, HH:mm', this.locale)}` : '';
    return untilEnded ? 'Rights last until you end them' : '';
  });
  /** The standstill offers the renewal itself, so the header does not offer it a second time. */
  protected readonly renewsBelow = computed(() => !!this.standstill()?.cases.some(entry => entry.kind !== 'sessions-failed'));
  protected readonly pages = [
    { value: 'work', label: 'Work' },
    { value: 'people', label: 'People' },
    { value: 'manage', label: 'Manage' },
  ] as const;
  protected readonly tabs = [
    { value: 'chart', label: 'Chart' },
    { value: 'members', label: 'List' },
    { value: 'departments', label: 'Departments' },
  ] as const;
  protected readonly publishedVersion = computed(() => {
    const history = this.history();
    const version = this.definition()?.version ?? history?.current;
    if (!version) return null;
    const entry = history?.entries.find(row => row.version === version);
    const numbered = history?.entries.find(row => row.version === version && row.number !== null);
    const commit = /^[a-f0-9]{40,64}$/.test(version) ? version.slice(0, 12) : null;
    return {
      label: numbered ? 'v' + numbered.number : commit ?? version,
      at: entry?.change?.atUtc ?? entry?.atUtc,
      actor: entry?.change?.actor,
      commit: numbered ? commit : null,
    };
  });
  private readonly baseline = computed(() => {
    const history = this.history();
    const current = this.definition()?.version ?? history?.current;
    const entries = history?.entries ?? [];
    return current ? entries.findIndex(row => row.number !== null && row.version !== current) : -1;
  });
  protected readonly changes = computed(() => {
    const entries = this.history()?.entries ?? [];
    const baseline = this.baseline();
    const since = baseline < 0 ? entries : entries.slice(0, baseline);
    return since.flatMap(row => row.change ? [row.change] : []);
  });
  protected readonly changesLabel = computed(() => {
    const baseline = this.history()?.entries[this.baseline()];
    return baseline ? `Changes since v${baseline.number}` : 'All recorded changes';
  });
  private readonly projectIds = computed(() => [...new Set(this.cards().flatMap(({ entry }) => entry.activation?.place?.kind === 'project'
    ? [entry.activation.place.id] : []))].sort(), { equal: (a, b) => a.length === b.length && a.every((id, i) => id === b[i]) });

  constructor() {
    effect(() => {
      this.workspaceId();
      this.selectTab('chart');
      this.hiringNotice.set('');
    });
    effect(onCleanup => {
      const workspace = this.workspaceId();
      const owner = this.owner();
      this.refresh();
      this.overviewRefresh();
      this.departmentRows.set(undefined);
      this.definition.set(null);
      this.history.set(null);
      this.historyError.set(false);
      if (!workspace || this.page() !== 'people') return;

      const root = '/api/workspaces/' + encodeURIComponent(workspace);
      const departments = this.http.get<WorkspaceRows>(root + '/team-members/departments').subscribe({
        next: rows => this.departmentRows.set(Array.isArray(rows) ? rows : 'error'),
        error: () => this.departmentRows.set('error'),
      });
      const history = this.http.get<VersionHistory<TeamChange>>(versionHistoryUrl('team', workspace)).subscribe({
        next: value => this.history.set(Array.isArray(value?.entries) ? value : null),
        error: () => this.historyError.set(true),
      });
      const team = owner ? this.http.post<TeamEditorState>(editorPath({ workspaceId: workspace }) + '/load', null).subscribe({
        next: value => this.definition.set(value?.definition ? value : null),
        error: () => this.definition.set(null),
      }) : null;
      onCleanup(() => { departments.unsubscribe(); history.unsubscribe(); team?.unsubscribe(); });
    });
    effect(onCleanup => {
      const workspace = this.workspaceId();
      this.refresh();
      this.overviewRefresh();
      this.projectTeams.set([]);
      if (!workspace || this.page() !== 'people' || !this.ready() || !this.owner()) return;
      const request = from(this.projectIds()).pipe(
        mergeMap(projectId => this.http.post<TeamEditorState>(
          editorPath({ workspaceId: workspace, projectId }) + '/load', null).pipe(catchError(() => of(null))), 3),
        toArray(),
      ).subscribe(teams => this.projectTeams.set(teams.filter((team): team is TeamEditorState => !!team?.definition)));
      onCleanup(() => request.unsubscribe());
    });
  }

  selectTab(tab: OverviewTab): void {
    this.hiring.set(false);
    this.showingHistory.set(false);
    this.tab.set(tab);
  }

  protected hiringFinished(name: string, goal: string | null): void {
    this.hiring.set(false);
    this.hiringNotice.set(`${name} started in Shadow.${goal ? ' Draft goal ' + goal + ' is ready for review.' : ''}`);
    this.reload();
    this.saved.emit();
  }

  protected reload(): void { this.overviewRefresh.update(value => value + 1); }
}
