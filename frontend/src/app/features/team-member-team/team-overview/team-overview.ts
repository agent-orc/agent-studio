import { DatePipe, NgTemplateOutlet } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, output, signal, TemplateRef } from '@angular/core';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { SegmentedControlComponent } from '@studio/ui/components/segmented-control/segmented-control.component';
import { catchError, from, mergeMap, of, toArray } from 'rxjs';
import type { RegistryWorkspaceListItem } from '../../../models/task.model';
import { versionHistoryUrl, type VersionHistory } from '../../../models/version-history';
import { DepartmentsViewComponent, type WorkspaceRows } from '../departments-view/departments-view';
import { TeamEditorAddComponent } from '../team-editor-add/team-editor-add';
import { editorPath, type TeamEditorState } from '../team-editor.model';
import type { TeamMemberCard } from '../team-member-team-view/team-member-team.model';
import { TeamRosterComponent } from '../team-roster/team-roster';

type OverviewTab = 'chart' | 'members' | 'departments' | 'roles' | 'catalog' | 'skills';
interface TeamChange { decisionId: string; question: string; atUtc: string; actor: string; reason: string }

@Component({
  selector: 'app-team-overview',
  imports: [DatePipe, NgTemplateOutlet, DisclosureMarkerComponent, SegmentedControlComponent,
    DepartmentsViewComponent, TeamEditorAddComponent, TeamRosterComponent],
  templateUrl: './team-overview.html',
  styleUrl: './team-overview.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamOverviewComponent {
  private readonly http = inject(HttpClient);
  readonly workspaces = input.required<readonly RegistryWorkspaceListItem[]>();
  readonly workspaceId = input.required<string>();
  readonly ready = input(false);
  readonly owner = input(false);
  readonly cards = input.required<readonly TeamMemberCard[]>();
  readonly roleCount = input.required<number>();
  readonly roles = input.required<TemplateRef<unknown>>();
  readonly modelCategories = input<readonly string[]>([]);
  readonly verification = input<TemplateRef<unknown>>();
  readonly busy = input(false);
  readonly refresh = input(0);
  readonly workspaceChanged = output<string>();
  readonly openView = output<string>();
  readonly saved = output<void>();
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
  protected readonly tabs = computed(() => [
    { value: 'chart', label: 'Team chart' },
    { value: 'members', label: 'Members' + this.countLabel(this.ready() ? this.cards().length + Number(!!this.definition()) : 0) },
    { value: 'departments', label: 'Departments' + this.countLabel(this.departmentIds().size) },
    { value: 'roles', label: 'Agent roles' + this.countLabel(this.ready() ? this.roleCount() : 0), testid: 'team-activate' },
    { value: 'catalog', label: 'Team catalog', disabled: !this.workspaceId() },
    { value: 'skills', label: 'Skill library', disabled: !this.workspaceId() },
  ] as const);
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
    return baseline ? `Changes since v${baseline.number} (${this.changes().length})` : 'Team changes';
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
      if (!workspace) return;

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
      if (!workspace || !this.ready() || !this.owner()) return;
      const request = from(this.projectIds()).pipe(
        mergeMap(projectId => this.http.post<TeamEditorState>(
          editorPath({ workspaceId: workspace, projectId }) + '/load', null).pipe(catchError(() => of(null))), 3),
        toArray(),
      ).subscribe(teams => this.projectTeams.set(teams.filter((team): team is TeamEditorState => !!team?.definition)));
      onCleanup(() => request.unsubscribe());
    });
  }

  private countLabel(count: number): string { return count ? ' ' + count : ''; }

  selectTab(tab: OverviewTab): void {
    if (tab === 'catalog' || tab === 'skills') {
      this.openView.emit(tab);
      return;
    }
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
