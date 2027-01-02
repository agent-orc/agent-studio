import { TeamTemplateCatalogComponent } from '../team-template-catalog/team-template-catalog';
import { SkillLibraryComponent } from '../skill-library/skill-library';
import { TeamEditorComponent } from '../team-editor/team-editor';
import { TeamEvaluationComponent } from '../team-evaluation/team-evaluation';
import { teamEvaluationProject } from '../team-evaluation.model';
import { teamEditorProject } from '../team-editor.model';
import { TeamOverviewComponent, type TeamPageTab } from '../team-overview/team-overview';
import { TeamWorkComponent } from '../team-work/team-work';
import { TeamManageComponent, type TeamManageTarget } from '../team-manage/team-manage';
import { NO_TEAM_RIGHTS, teamRights, type TeamRights, type TeamRightsList } from '../team-rights.model';
import type { TeamStandstill } from '../../../models/team-standstill.model';
import { TeamMemberRoleUpdateComponent } from '../team-member-role-update/team-member-role-update';
import { TeamMemberNameFormComponent } from '../team-member-name-form/team-member-name-form';
import { RelatedLayoutComponent } from '../../focus-graph/related-layout/related-layout';
import { DatePipe, DecimalPipe, NgTemplateOutlet, TitleCasePipe } from '@angular/common';
import { LoadingSurfaceComponent, SegmentedControlComponent, StatusIndicatorComponent } from '@studio/ui';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { firstValueFrom, forkJoin } from 'rxjs';
import { AuthService } from '../../../services/auth.service';
import { InstallationTeamComponent } from '../installation-team/installation-team';
import { OwnerStepUpComponent } from '../../../components/owner-step-up/owner-step-up';
import { STEP_UP_ACTIONS, type StepUpAction, type StepUpTarget } from '../../../models/step-up.model';
import { refusedStepUp, stepUpErrorCode, stepUpMessage } from '../../../services/step-up-error';
import { TeamPoolComponent } from '../team-pool/team-pool';
import { FirstLoadComponent } from '../../../components/first-load/first-load';
import { ReadStatus, type FirstLoadRead } from '../../../utils/first-load';
import { ProjectLookupService } from '../../../services/project-lookup.service';
import type { RegistryWorkspaceListItem } from '../../../models/task.model';
import { StudioTabStateService } from '../../studio-shell/services/studio-tab-state.service';
import { OrchestratorPanelStateService } from '../../orchestrator/state/orchestrator-panel-state.service';
import { TeamMemberBudget, TeamMemberEntry, TeamMemberInstance, TeamMemberItem, TeamMemberReport, TeamMemberReportRating, TeamMemberSheet, belongsToTeamMember, isOpenTeamMemberItem, memberStop, teamMemberItemStateTone, teamMemberCards, teamMemberWakeLabels, instanceEntries, poolTotals, longMemberName, shortMemberName } from './team-member-team.model';
import { GuardianReviewComponent } from '../guardian-review/guardian-review';
import { DispatchReviewComponent } from '../dispatch-review/dispatch-review';
import { GoalsViewComponent } from '../goals-view/goals-view';
import { WORKSPACE_GOALS_ROUTE, goalsProjectOf } from '../goals-view/goals.model';
import { WorkspaceGoalsComponent } from '../workspace-goals/workspace-goals';
import { TeamMemberReportContentComponent } from '../team-member-report-content/team-member-report-content';
import { TeamMemberReportCardComponent } from '../team-member-report-card/team-member-report-card';
import { AgentRoleCatalogueComponent } from '../agent-role-catalogue/agent-role-catalogue';
import { WeeklyIssueViewComponent } from '../weekly-issue-view/weekly-issue-view';
import { TeamMemberProfileComponent } from '../team-member-profile/team-member-profile';
import { TeamMemberMemoryComponent } from '../team-member-memory/team-member-memory';
import { DepartmentsViewComponent } from '../departments-view/departments-view';
import { TeamMemberInstructionsComponent } from '../team-member-instructions/team-member-instructions';
import { TeamMemberCharterSummaryComponent } from '../team-member-charter-summary/team-member-charter-summary';
import { EnvironmentProposalPathsComponent } from '../environment-proposal-paths/environment-proposal-paths';
import { ReleaseManagerKnowledgeComponent } from '../release-manager-knowledge/release-manager-knowledge';
import { TeamMemberSessionsComponent } from '../team-member-sessions/team-member-sessions';
import { manageActions, type TeamActionOptions } from './manage-actions';
import { steeringActivation } from './steering-activation';
import { teamMemberSections } from './team-member-sections';
import { TeamMemberStatsTemplateDirective } from './team-member-stats-template.directive';
import { ChangePreviewComponent } from '../../change-impact/change-preview/change-preview.component';
import { changePreviewHeaders, type ChangePreviewRequest } from '../../change-impact/change-impact.model';
import { TeamMemberSettingsComponent } from '../team-member-settings/team-member-settings';
import { TeamMemberControlsComponent } from '../team-member-controls/team-member-controls';
import { TeamMemberHandoverComponent, type Handover } from '../team-member-handover/team-member-handover';
import type { ReviewMember } from '../team-monthly-reviews/team-monthly-reviews';

/** The actions of the header controls, as their failure names them. */
const CONTROL_LABELS: Readonly<Record<string, string>> = { pause: 'Pause', resume: 'Resume', activate: 'Reactivate', deactivate: 'Deactivate', retire: 'Retire' };

/** A role adoption waiting for its consequences to be confirmed (AGT-4977). */
interface PendingChange { request: ChangePreviewRequest; label: string; save: (previewId: string) => void }

@Component({ selector: 'app-team-member-team-view', standalone: true,
  imports: [TeamPoolComponent, FirstLoadComponent, TeamOverviewComponent, TeamWorkComponent, TeamManageComponent, TeamTemplateCatalogComponent, SkillLibraryComponent, TeamEditorComponent, TeamEvaluationComponent, TeamMemberNameFormComponent, RelatedLayoutComponent, InstallationTeamComponent, NgTemplateOutlet, TeamMemberStatsTemplateDirective, OwnerStepUpComponent, GuardianReviewComponent, DatePipe, DecimalPipe, LoadingSurfaceComponent, SegmentedControlComponent, WeeklyIssueViewComponent, DispatchReviewComponent, TeamMemberReportCardComponent, TeamMemberReportContentComponent, AgentRoleCatalogueComponent, TeamMemberInstructionsComponent, ReleaseManagerKnowledgeComponent, TeamMemberCharterSummaryComponent, EnvironmentProposalPathsComponent, StatusIndicatorComponent, TitleCasePipe, GoalsViewComponent, WorkspaceGoalsComponent, TeamMemberMemoryComponent, TeamMemberProfileComponent, DepartmentsViewComponent, ChangePreviewComponent, TeamMemberSettingsComponent, TeamMemberHandoverComponent, TeamMemberSessionsComponent, TeamMemberControlsComponent, TeamMemberRoleUpdateComponent], templateUrl: './team-member-team-view.html', styleUrl: './team-member-team-view.scss',
  changeDetection: ChangeDetectionStrategy.OnPush })
export class TeamMemberTeamViewComponent {
  readonly editorProject = computed(() => teamEditorProject(this.teamMemberId()));
  readonly editorScope = computed(() => ({
    workspaceId: this.workspaceId(),
    projectId: this.editorProject(),
  }));
  readonly evaluationProject = computed(() => teamEvaluationProject(this.teamMemberId()));
  readonly evaluationScope = computed(() => ({
    workspaceId: this.workspaceId(),
    projectId: this.evaluationProject() ?? null,
  }));
  /** The team pages of one scope: the editor and the evaluation (AGT-4965). */
  readonly scopePage = computed(() => this.evaluationProject() !== undefined ? 'evaluation'
    : this.editorProject() !== undefined ? 'editor' : null);
  readonly scopeLabel = computed(() => {
    const project = this.scopePage() === 'evaluation' ? this.evaluationProject() : this.editorProject();
    return project ? this.guardianProjects().find(row => row.id === project)?.displayName : this.selectedWorkspaces()[0]?.displayName;
  });
  readonly departments = computed(() => this.teamMemberId() === 'departments');
  readonly goalsProject = computed(() => goalsProjectOf(this.teamMemberId()));
  /** AGT-5116: Goals with All projects chosen lists the goals of every project in the header workspace. */
  readonly workspaceGoals = computed(() => this.teamMemberId() === WORKSPACE_GOALS_ROUTE);
  readonly dispatchProject = computed(() => this.teamMemberId()?.startsWith('dispatch:') ? this.teamMemberId()!.slice(9) : null);
  readonly installationRole = computed(() => {
    const id = this.teamMemberId();
    if (id === 'installation') return 'cost-controller';
    return id?.startsWith('installation:') ? id.slice('installation:'.length) : null;
  });
  readonly selectedWorkspaces = computed(() => this.workspaces().filter(w => w.id === this.workspaceId()));
  private readonly workspaceName = computed(() => this.selectedWorkspaces()[0]?.displayName ?? 'this workspace');
  readonly teamMemberId = input<string | null>(null);
  /** The tab of the Team page; the address carries it (`?tab=manage`). */
  readonly pageTab = input<TeamPageTab>('work');
  readonly memberSection = input<'notes' | null>(null);
  readonly reportId = input<string>();
  readonly goalKey = input<string | null>(null);
  readonly requestedWorkspaceId = input<string>();
  readonly issueId = input<string>();
  readonly workspaces = input<readonly RegistryWorkspaceListItem[]>([]);
  readonly installationOwner = computed(() => this.auth.status()?.user?.role === 'owner');
  private readonly auth = inject(AuthService);
  private readonly http = inject(HttpClient);
  private readonly tabs = inject(StudioTabStateService);
  private readonly chat = inject(OrchestratorPanelStateService);
  readonly isOpenTeamMemberItem = isOpenTeamMemberItem;
  readonly teamMemberItemStateTone = teamMemberItemStateTone;
  readonly workspaceId = signal('');
  readonly researchTeamMember = signal<TeamMemberEntry | null>(null);
  protected readonly pendingResearchRequestIds = new Map<string, string>();
  readonly loading = signal(false);
  readonly error = signal('');
  /** The failure of a header control; it shows below the buttons of the member it belongs to. */
  readonly controlError = signal('');
  readonly busy = signal('');
  readonly verification = signal<StepUpTarget | null>(null);
  readonly rights = signal<TeamRights>(NO_TEAM_RIGHTS);
  readonly standstill = signal<TeamStandstill | null>(null);
  readonly entries = signal<TeamMemberEntry[]>([]);
  readonly agentRoles = signal<TeamMemberEntry[]>([]);
  readonly items = signal<TeamMemberItem[]>([]);
  readonly reports = signal<TeamMemberReport[]>([]);
  readonly steering = steeringActivation({ http: this.http, workspaceId: this.workspaceId, workspaceName: this.workspaceName,
    owner: this.installationOwner, busy: this.busy, error: this.error,
    failed: (failure, fallback, what) => this.actionFailed(failure, fallback, what), activated: () => this.load() });
  readonly manage = manageActions({ workspaceId: this.workspaceId, workspaceName: this.workspaceName, entries: this.entries,
    action: (path, key, options) => this.action(path, key, options) });
  readonly reportRatings = signal<TeamMemberReportRating[]>([]);
  readonly budget = signal<TeamMemberBudget | null>(null);
  private readonly lookup = inject(ProjectLookupService);
  private readonly loadStatus = new ReadStatus(() => this.load());
  /** Whether the team and its budget come from an answer (AGT-5403); before a workspace is known, the registry's. */
  readonly teamRead = computed<FirstLoadRead>(() => this.workspaceId() ? this.loadStatus : this.lookup.registryRead);
  readonly sheet = signal<TeamMemberSheet | null>(null);
  readonly wakeLabels = teamMemberWakeLabels;
  readonly modelCategories = signal<string[]>([]);
  readonly pendingChange = signal<PendingChange | null>(null);
  /** AGT-4984: a retirement waiting for its successor and relation choices. */
  readonly pendingRetire = signal<TeamMemberEntry | null>(null);
  /** Members by instance id, as the monthly reviews and the handover name them. */
  readonly reviewMembers = computed<ReviewMember[]>(() => this.entries().flatMap(entry => entry.activation?.instanceId
    ? [{ id: entry.activation.instanceId, label: this.shortName(entry),
      serving: ['active', 'shadow', 'paused'].includes(entry.activation.state) }] : []));
  readonly memoryEndpoint = computed(() => {
    const id = this.current()?.activation?.instanceId;
    return this.installationOwner() && id
      ? `/api/workspaces/${encodeURIComponent(this.workspaceId())}/team-members/instances/${encodeURIComponent(id)}` : null;
  });
  readonly noteEndpoint = computed(() => this.current()?.activation?.place?.kind === 'project'
    ? this.memoryEndpoint() : null);
  readonly copyProjects = computed(() => {
    const instance = this.current()?.activation;
    return instance && instance.roleId !== 'steering' ? this.guardianProjects().filter(project => !project.archived && project.id !== instance.place?.id
      && !this.entries().some(entry => entry.activation?.roleId === instance.roleId
        && entry.activation?.place?.id === project.id && entry.activation?.state !== 'retired')) : [];
  });
  readonly sections = teamMemberSections(() => ({
    memberId: this.teamMemberId(), workspaceId: this.requestedWorkspaceId(),
    notes: this.memberSection(), reportId: this.reportId(),
  }), this.noteEndpoint, this.memoryEndpoint);
  readonly sort = signal<'importance' | 'time'>('importance');
  readonly kind = signal('all');
  readonly state = signal('open');
  readonly loadedWorkspace = signal('');
  readonly overviewRefresh = signal(0);
  readonly cards = computed(() => teamMemberCards(this.entries(), this.budget(), this.items(), this.reports()));
  protected readonly portraits = computed(() => new Map(this.entries().flatMap(({ activation }) =>
    activation?.instanceId && activation.presentation?.portraitUrl ? [[activation.instanceId, activation.presentation.portraitUrl] as const] : [])));
  readonly servingCount = computed(() => this.cards().filter(card => card.entry.activation?.state !== 'retired').length);
  readonly totals = computed(() => poolTotals(this.cards(), this.budget()?.poolTokens ?? 0));
  readonly memberFigures = computed(() => [
    { label: 'Used this week', value: this.currentCard()?.used ?? 0 }, { label: 'Allowance', value: this.currentCard()?.allowance ?? 0 },
    { label: 'Team pool', value: this.totals().pool },
  ]);
  readonly guardianProjects = computed(() => this.workspaces().find(w => w.id === this.workspaceId())?.projects ?? []);
  readonly current = computed(() => this.entries().find(entry => entry.id === this.teamMemberId() || entry.activation?.instanceId === this.teamMemberId()) ?? null);
  /** Paused or deactivated, and since when; null for a serving member. */
  readonly stop = computed(() => memberStop(this.current()?.activation ?? null));
  readonly pageTitle = computed(() => {
    if (this.departments()) return 'Departments';
    if (this.teamMemberId() === 'roles') return 'Agent roles';
    if (this.teamMemberId() === 'line-guardian') return 'Line guardian';
    if (this.dispatchProject()) return 'Dispatch review';
    if (this.goalsProject() || this.workspaceGoals()) return 'Goals';
    if (this.teamMemberId() === 'magazine') return 'Magazine';
    const entry = this.current();
    const member = entry?.activation;
    return entry && member?.name
      ? longMemberName(member.name, member.descriptor?.title ?? entry.descriptor.title ?? this.roleLabel(member.roleId ?? entry.id),
        this.placeName(member))
      : entry?.title ?? 'Team';
  });
  readonly currentCard = computed(() => this.cards().find(card => card.entry === this.current()) ?? null);
  private readonly belongsToCurrent = (record: { teamMemberId: string; instanceId?: string }) => {
    const current = this.current();
    return current ? belongsToTeamMember(current, record) : false;
  };
  readonly feed = computed(() => this.items().filter(item => this.belongsToCurrent(item)
    && (this.kind() === 'all' || item.kind === this.kind())
    && (this.state() === 'all' || (this.state() === 'open' ? isOpenTeamMemberItem(item) : item.state === this.state())))
    .sort((a, b) => this.sort() === 'importance'
      ? b.importance - a.importance || a.createdAtUtc.localeCompare(b.createdAtUtc)
      : b.createdAtUtc.localeCompare(a.createdAtUtc)));
  readonly teamMemberReports = computed(() => this.reports().filter(report => this.belongsToCurrent(report))
    .sort((a, b) => b.publishedAtUtc.localeCompare(a.publishedAtUtc)));
  readonly proposals = computed(() => this.items().filter(item => this.belongsToCurrent(item) && item.kind === 'proposal'));
  readonly relationProjects = computed(() => {
    const place = this.current()?.activation?.place;
    return this.guardianProjects().filter(project => !project.archived
      && (place?.kind !== 'project' || project.id === place.id)).map(project => project.displayName);
  });
  constructor() {
    effect(() => {
      const workspaces = this.workspaces();
      const requested = this.requestedWorkspaceId();
      const fallback = requested ? '' : workspaces[0]?.id ?? '';
      const workspace = requested ?? untracked(this.workspaceId);
      this.workspaceId.set(workspaces.some(entry => entry.id === workspace) ? workspace : fallback);
    });
    effect(onCleanup => {
      if (this.workspaceId() && this.editorProject() === undefined && this.evaluationProject() === undefined && !this.installationRole() && !this.departments() && this.teamMemberId() !== 'magazine' && this.teamMemberId() !== 'catalog' && this.teamMemberId() !== 'skills') {
        const request = untracked(() => this.load());
        onCleanup(() => request?.unsubscribe());
      }
    });
    effect(() => { const id = this.teamMemberId(); const workspace = this.workspaceId(); this.sheet.set(null);
      if (id && workspace && this.editorProject() === undefined && this.evaluationProject() === undefined && !this.installationRole() && !this.departments() && id !== 'magazine' && id !== 'catalog' && id !== 'skills' && id !== 'roles' && id !== 'line-guardian' && !id.startsWith('dispatch:') && !id.startsWith('goals:') && id !== WORKSPACE_GOALS_ROUTE) this.loadSheet(workspace, id); });
    effect(() => { this.teamMemberId(); this.workspaceId(); this.controlError.set(''); });
    effect(() => { this.current(); this.pendingChange.set(null); this.pendingRetire.set(null); });
  }

  changeWorkspace(id: string): void {
    this.steering.clear();
    this.manage.clear();
    this.showPage(this.pageTab(), id);
  }

  showPage(page: TeamPageTab, workspaceId = this.workspaceId()): void {
    this.tabs.open({ kind: 'team', teamMemberId: null, ...(page === 'work' ? {} : { tab: page }), workspaceId });
  }

  openManaged({ page, issueId }: TeamManageTarget): void {
    this.tabs.open({ kind: 'team', teamMemberId: page, workspaceId: this.workspaceId(), ...(issueId ? { issueId } : {}) });
  }

  load() {
    const id = this.workspaceId(); if (!id) return;
    if (id !== this.loadedWorkspace()) this.loadStatus.reset();
    this.loading.set(true); this.error.set('');
    const root = `/api/workspaces/${encodeURIComponent(id)}/team-members`;
    return forkJoin({ list: this.http.get<{ teamMembers: TeamMemberEntry[]; instances?: TeamMemberInstance[]; modelCategories?: string[]; standstill?: TeamStandstill | null } & TeamRightsList>(root),
      budget: this.http.get<TeamMemberBudget>(`${root}/budget`),
      items: this.http.get<TeamMemberItem[]>(`${root}/items`),
      reports: this.http.get<TeamMemberReport[]>(`${root}/reports`) }).subscribe({
      next: data => {
        if (id !== this.workspaceId()) return;
        this.loadedWorkspace.set(id);
        this.agentRoles.set(data.list.teamMembers);
        this.modelCategories.set(data.list.modelCategories ?? []);
        this.entries.set(instanceEntries(data.list.teamMembers, data.list.instances));
        this.rights.set(teamRights(data.list, this.reviewMembers()));
        this.standstill.set(data.list.standstill ?? null);
        this.budget.set(data.budget);
        this.loadStatus.succeed();
        this.items.set(data.items); this.reports.set(data.reports); this.loading.set(false);
        this.http.get<TeamMemberReportRating[]>(`${root}/reports/ratings`).subscribe({
          next: rows => this.reportRatings.set(rows), error: () => this.reportRatings.set([]),
        }); },
      error: () => { if (id === this.workspaceId()) { this.loadStatus.fail(); this.error.set('Team data could not be loaded.'); this.loading.set(false); } },
    });
  }
  shortName(entry: TeamMemberEntry): string {
    const member = entry.activation;
    const role = member?.roleId ?? entry.id;
    return member?.name ? shortMemberName(member.name, role,
      member.descriptor?.title ?? entry.descriptor.title ?? this.roleLabel(role)) : entry.title;
  }

  private placeName(instance: TeamMemberInstance): string {
    const place = instance.place;
    if (!place) return '';
    if (place.kind === 'installation') return 'Installation';
    if (place.kind === 'project') {
      const project = this.guardianProjects().find(project => project.id === place.id);
      return project?.shortCode || project?.displayName || place.id;
    }
    return this.workspaces().find(workspace => workspace.id === place.id)?.displayName ?? place.id;
  }

  private projectName(id: string): string { return this.guardianProjects().find(project => project.id === id)?.displayName ?? id; }
  teamMemberPlace(instance: TeamMemberInstance | null): string {
    if (!instance?.place) return '';
    if (instance.place.kind === 'project') return 'Project ' + this.projectName(instance.place.id);
    return 'Workspace ' + (this.workspaces().find(workspace => workspace.id === instance.place?.id)?.displayName ?? instance.place.id);
  }

  async createProjectTeamMember(selection: { roleId: string; projectId: string; copyFromInstanceId?: string }): Promise<void> {
    this.busy.set('Create Team member'); this.error.set('');
    try {
      await firstValueFrom(this.http.post<TeamMemberInstance>(`/api/workspaces/${encodeURIComponent(this.workspaceId())}/team-members/instances`, {
        roleId: selection.roleId, place: { kind: 'project', id: selection.projectId }, copyFromInstanceId: selection.copyFromInstanceId,
      }));
      this.load();
    } catch (failure) { this.actionFailed(failure, 'The Team member could not be created.', `add a ${this.roleLabel(selection.roleId)} to ${this.projectName(selection.projectId)}`); }
    finally { this.busy.set(''); }
  }

  copyTeamMember(project: string): void {
    const instance = this.current()?.activation;
    if (instance?.instanceId && instance.roleId && this.copyProjects().some(row => row.id === project) && !this.busy()) {
      void this.createProjectTeamMember({ roleId: instance.roleId, projectId: project, copyFromInstanceId: instance.instanceId });
    }
  }

  async renameTeamMember(instance: TeamMemberInstance, displayName: string): Promise<void> {
    if (!instance.instanceId) return;
    this.busy.set('Rename'); this.error.set('');
    try {
      await firstValueFrom(this.http.put(
        `/api/workspaces/${encodeURIComponent(this.workspaceId())}/team-members/instances/${encodeURIComponent(instance.instanceId)}/identity`,
        { displayName }));
      this.load();
    } catch (failure) { this.actionFailed(failure, stepUpErrorCode(failure) === 'team-member-name-taken'
      ? 'This name has already been used in this team.' : 'The team member could not be renamed.', `rename the team member to ${displayName}`); }
    finally { this.busy.set(''); }
  }

  loadSheet(workspace: string, teamMember: string): void {
    const apply = (sheet: TeamMemberSheet | null): void => {
      if (this.workspaceId() === workspace && this.teamMemberId() === teamMember) this.sheet.set(sheet);
    };
    this.http.get<TeamMemberSheet>(`/api/workspaces/${encodeURIComponent(workspace)}/team-members/${encodeURIComponent(teamMember)}/sheet`)
      .subscribe({ next: apply, error: () => apply(null) });
  }
  ratingFor(reportId: string): string | null {
    return this.reportRatings().find(row => row.reportId === reportId)?.rating ?? null;
  }
  async rateReport(report: TeamMemberReport, rating: 'useful' | 'not-useful'): Promise<void> {
    this.busy.set(report.id); this.error.set('');
    try {
      const row = await firstValueFrom(this.http.post<TeamMemberReportRating>(
        `/api/workspaces/${encodeURIComponent(this.workspaceId())}/team-members/reports/${encodeURIComponent(report.id)}/rating`, { rating }));
      this.reportRatings.update(rows => rows.some(existing => existing.reportId === row.reportId) ? rows : [...rows, row]);
      if (this.teamMemberId()) this.loadSheet(this.workspaceId(), this.teamMemberId()!);
    } catch { this.error.set('Report rating could not be saved.'); }
    finally { this.busy.set(''); }
  }
  private memberRequest(person: TeamMemberEntry, change: ChangePreviewRequest['change']): ChangePreviewRequest {
    return { kind: 'team-member', id: person.activation?.instanceId ?? person.id, workspaceId: this.workspaceId(), change };
  }
  openInstallationRole(role: string): void { this.open('installation:' + role); }
  /** Opens the operator's decision brief for the night that started yesterday (UTC), in this workspace's Magazine. */
  openOperatorBrief(): void {
    const start = new Date(Date.now() - 86_400_000).toISOString().slice(0, 10);
    this.tabs.open({ kind: 'magazine', scope: `workspace:${this.workspaceId()}`, slug: `operator-night-${start}`, label: 'Operator brief' });
  }
  selectSection(section: ReturnType<typeof this.sections.selection>): void {
    this.sections.selection.set(section);
    const active = this.tabs.activeTab();
    if (section !== 'notes' && active?.kind === 'team' && active.memberSection === 'notes') {
      this.tabs.open({ ...active, memberSection: undefined });
    }
  }
  /** The pages below Team lead back to People; Work links to them and Back in the browser returns to it. */
  open(id: string | null): void { this.tabs.open({ kind: 'team', teamMemberId: id, ...(id ? {} : { tab: 'people' }), workspaceId: this.workspaceId() }); this.sections.selection.set('feed'); }
  /** Returns the answer of the server, or null when the action failed or the workspace changed meanwhile. */
  async action<T = unknown>(path: string, key: string, options: TeamActionOptions = {}): Promise<T | null> {
    const { rollback, previewId, body = {}, method = 'POST', what = key, stepUpAction = STEP_UP_ACTIONS.teamMemberChange, stepUp } = options;
    const workspace = this.workspaceId();
    if (!workspace) return null;
    const member = this.current() && key in CONTROL_LABELS ? this.teamMemberId() : null;
    this.busy.set(key); this.error.set(''); this.controlError.set(''); this.verification.set(null);
    try {
      const answer = await firstValueFrom(this.http.request<T>(method, `/api/workspaces/${encodeURIComponent(workspace)}/team-members/${path}`,
        { body, headers: changePreviewHeaders(previewId) }));
      if (workspace !== this.workspaceId()) return null;
      this.pendingChange.set(null); this.pendingRetire.set(null);
      this.load();
      this.overviewRefresh.update(value => value + 1);
      return answer;
    } catch (failure) {
      if (workspace !== this.workspaceId()) return null;
      rollback?.();
      const target = refusedStepUp(failure, stepUpAction, `You confirm: ${what}.`);
      if (stepUp && target) { stepUp(target); return null; }
      const label = member ? CONTROL_LABELS[key] : key;
      this.actionFailed(failure, rollback ? `${label} failed. The previous state has been restored.` : `${label} failed. Try again.`, what,
        member && member === this.teamMemberId() ? this.controlError : this.error, stepUpAction);
      return null;
    } finally { this.busy.set(''); }
  }
  /** `what` completes "You confirm: …" when the change needs a second factor; `shown` is where the message appears. */
  actionFailed(failure: unknown, fallback: string, what: string, shown = this.error, stepUp: StepUpAction = STEP_UP_ACTIONS.teamMemberChange): void {
    this.verification.set(refusedStepUp(failure, stepUp, `You confirm: ${what}.`));
    shown.set(stepUpMessage(failure, fallback));
  }
  verificationCompleted(): void { this.verification.set(null); this.error.set(''); this.controlError.set(''); }
  async decide(item: TeamMemberItem, outcome: 'accepted' | 'rejected' | 'deferred' | 'resolved' | 'changed', reason?: string): Promise<void> {
    const workspace = this.workspaceId(); const before = this.items();
    this.items.set(before.map(row => row.id === item.id ? { ...row, state: outcome } : row));
    this.busy.set(item.id); this.error.set('');
    try {
      await firstValueFrom(this.http.post(`/api/workspaces/${encodeURIComponent(workspace)}/team-members/items/${encodeURIComponent(item.id)}/decision`, { outcome, reason: reason?.trim() || undefined }));
      if (workspace === this.workspaceId()) this.load();
    } catch {
      if (workspace === this.workspaceId()) { this.items.set(before); this.error.set('The decision failed. The previous item state has been restored.'); }
    } finally { this.busy.set(''); }
  }
  /** The header's way to the renewal row of Manage, which continues paused rights. */
  continueRights(): Promise<void> {
    this.showPage('manage');
    return this.manage.run('renew');
  }
  change(entry: TeamMemberEntry, verb: string, previewId?: string): void {
    const instance = entry.activation;
    const path = verb === 'activate' && instance?.instanceId && entry.id === instance.instanceId
      ? `instances/${encodeURIComponent(instance.instanceId)}`
      : encodeURIComponent(entry.id);
    const revision = verb === 'adopt' ? `revision ${entry.adoptableRevision} of ` : '';
    void this.action(`${path}/${verb}`, verb, { previewId, what: `${verb} ${revision}${entry.title}` });
  }
  /** AGT-4984: a retirement hands over notes, goals and relations as chosen, after its consequences are shown. */
  retire(entry: TeamMemberEntry, handover: Handover): void {
    void this.action(`${encodeURIComponent(entry.id)}/retire`, 'retire', { previewId: handover.previewId,
      body: { successor: handover.successor, relations: handover.relations }, what: `retire ${entry.title}` });
  }
  /** AGT-4977: adopting a new Agent role revision shows its consequences first. */
  reviewChange(entry: TeamMemberEntry, verb: 'adopt'): void {
    this.pendingChange.set({
      label: `Adopt revision ${entry.adoptableRevision}`,
      request: this.memberRequest(entry, { action: verb }),
      save: previewId => this.change(entry, verb, previewId),
    });
  }
  /**
   * Opens the in-app chat on this tab. The composer's location context for a
   * team member tab carries the reference `team member:<id>` (composer-location-context.ts).
   */
  ask(): void { this.chat.setOpen(true); }
  roleLabel(role: string): string { return role.replace(/[-_]/g, ' ').replace(/\b\w/g, letter => letter.toUpperCase()); }
}
