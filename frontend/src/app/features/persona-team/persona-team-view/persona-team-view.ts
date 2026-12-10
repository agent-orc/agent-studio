import { RelatedLayoutComponent } from '../../focus-graph/related-layout/related-layout';
import { DatePipe, DecimalPipe, KeyValuePipe, NgTemplateOutlet } from '@angular/common';
import { LoadingSurfaceComponent, PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { SegmentedControlComponent } from '@studio/ui/components/segmented-control/segmented-control.component';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, Directive, TemplateRef, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { firstValueFrom, forkJoin } from 'rxjs';
import { AuthService } from '../../../services/auth.service';
import { InstallationTeamComponent } from '../installation-team/installation-team';
import { AssignmentPanelComponent } from '../assignment-panel/assignment-panel';
import { OwnerStepUpComponent } from '../../../components/owner-step-up/owner-step-up';
import { stepUpErrorCode, stepUpMessage } from '../../../services/step-up-error';
import type { RegistryWorkspaceListItem } from '../../../models/task.model';
import { StudioTabStateService } from '../../studio-shell/services/studio-tab-state.service';
import { OrchestratorPanelStateService } from '../../orchestrator/state/orchestrator-panel-state.service';
import { PersonaAttributes, PersonaBudget, PersonaEntry, PersonaInstance, PersonaItem, PersonaReport, PersonaReportRating, PersonaSheet, type PersonaStatsWindow, type SteeringActivationPreview, belongsToPersona, isOpenPersonaItem, personaCards, personaWakeLabels, poolTotals } from './persona-team.model';
import { GuardianReviewComponent } from '../guardian-review/guardian-review';
import { DispatchReviewComponent } from '../dispatch-review/dispatch-review';
import { dispatchRoute } from '../dispatch-review/dispatch-review.model';
import { GoalsViewComponent } from '../goals-view/goals-view';
import { goalsProjectOf, goalsRoute } from '../goals-view/goals.model';
import { PersonaReportContentComponent } from '../persona-report-content/persona-report-content';
import { PersonaReportCardComponent } from '../persona-report-card/persona-report-card';
import { AgentRoleCatalogueComponent } from '../agent-role-catalogue/agent-role-catalogue';
import { WeeklyIssueViewComponent } from '../weekly-issue-view/weekly-issue-view';
import { PersonaMemoryComponent } from '../persona-memory/persona-memory';
import { DepartmentsViewComponent } from '../departments-view/departments-view';
import { PersonaInstructionsComponent } from '../persona-instructions/persona-instructions';

interface PersonaStatsContext {
  $implicit: PersonaStatsWindow;
}

@Directive({ selector: 'ng-template[appPersonaStats]', exportAs: 'appPersonaStats', standalone: true })
export class PersonaStatsTemplateDirective {
  readonly template = inject<TemplateRef<PersonaStatsContext>>(TemplateRef);

  static ngTemplateContextGuard(_directive: PersonaStatsTemplateDirective, _context: unknown): _context is PersonaStatsContext {
    return true;
  }
}

@Component({ selector: 'app-persona-team-view', standalone: true,
  imports: [RelatedLayoutComponent, AssignmentPanelComponent, InstallationTeamComponent, NgTemplateOutlet, PersonaStatsTemplateDirective, OwnerStepUpComponent, GuardianReviewComponent, DatePipe, DecimalPipe, KeyValuePipe, LoadingSurfaceComponent, PendingButtonDirective, StatusIndicatorComponent, SegmentedControlComponent, WeeklyIssueViewComponent, DispatchReviewComponent, PersonaReportCardComponent, PersonaReportContentComponent, AgentRoleCatalogueComponent, PersonaInstructionsComponent, GoalsViewComponent, PersonaMemoryComponent, DepartmentsViewComponent], templateUrl: './persona-team-view.html', styleUrl: './persona-team-view.scss',
  changeDetection: ChangeDetectionStrategy.OnPush })
export class PersonaTeamViewComponent {
  readonly departments = computed(() => this.personaId() === 'departments');
  readonly dispatchRoute = dispatchRoute;
  readonly goalsRoute = goalsRoute;
  readonly goalsProject = computed(() => goalsProjectOf(this.personaId()));
  readonly dispatchProject = computed(() => this.personaId()?.startsWith('dispatch:') ? this.personaId()!.slice(9) : null);
  readonly installationRole = computed(() => {
    const id = this.personaId();
    if (id === 'installation') return 'cost-controller';
    return id?.startsWith('installation:') ? id.slice('installation:'.length) : null;
  });
  readonly selectedWorkspaces = computed(() => this.workspaces().filter(w => w.id === this.workspaceId()));
  readonly personaId = input<string | null>(null);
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
  readonly isOpenPersonaItem = isOpenPersonaItem;
  readonly workspaceId = signal('');
  private readonly steeringPreview = signal<SteeringActivationPreview | null>(null);
  readonly currentSteeringPreview = computed(() => {
    const preview = this.steeringPreview();
    return this.installationOwner() && preview?.workspaceId === this.workspaceId() ? preview : null;
  });
  readonly researchPersona = signal<PersonaEntry | null>(null);
  protected readonly pendingResearchRequestIds = new Map<string, string>();
  readonly loading = signal(false);
  readonly error = signal('');
  readonly busy = signal('');
  readonly showVerification = signal(true);
  readonly entries = signal<PersonaEntry[]>([]);
  readonly agentRoles = signal<PersonaEntry[]>([]);
  readonly items = signal<PersonaItem[]>([]);
  readonly reports = signal<PersonaReport[]>([]);
  readonly reportRatings = signal<PersonaReportRating[]>([]);
  readonly budget = signal<PersonaBudget | null>(null);
  readonly sheet = signal<PersonaSheet | null>(null);
  readonly wakeLabels = personaWakeLabels;
  readonly editedAttributes = signal<PersonaAttributes | null>(null);
  readonly memoryEndpoint = computed(() => {
    const id = this.current()?.activation?.instanceId;
    return this.installationOwner() && id
      ? `/api/workspaces/${encodeURIComponent(this.workspaceId())}/personas/instances/${encodeURIComponent(id)}` : null;
  });
  readonly noteEndpoint = computed(() => this.current()?.activation?.place?.kind === 'project'
    ? this.memoryEndpoint() : null);
  readonly copyProjects = computed(() => {
    const instance = this.current()?.activation;
    return instance && instance.roleId !== 'steering' ? this.guardianProjects().filter(project => !project.archived && project.id !== instance.place?.id
      && !this.entries().some(entry => entry.activation?.roleId === instance.roleId
        && entry.activation?.place?.id === project.id && entry.activation?.state !== 'retired')) : [];
  });
  readonly tabOptions = computed(() => [
    { value: 'feed', label: 'Feed' }, { value: 'reports', label: 'Reports' },
    { value: 'proposals', label: 'Proposals' },
    ...(this.noteEndpoint() ? [{ value: 'notes', label: 'Memory' }] as const : []),
    ...(this.memoryEndpoint() ? [{ value: 'decisions', label: 'Decisions' }, { value: 'log', label: 'Log' }] as const : []),
    { value: 'budget', label: 'Budget' }, { value: 'sheet', label: 'Sheet' },
    { value: 'charter', label: 'Charter' }, { value: 'history', label: 'History' },
  ] as const);
  readonly tab = signal<ReturnType<typeof this.tabOptions>[number]['value']>('feed');
  readonly sort = signal<'importance' | 'time'>('importance');
  readonly kind = signal('all');
  readonly state = signal('open');
  readonly cards = computed(() => personaCards(this.entries(), this.budget(), this.items(), this.reports()));
  readonly totals = computed(() => poolTotals(this.cards(), this.budget()?.poolTokens ?? 0));
  readonly guardianProjects = computed(() => this.workspaces().find(w => w.id === this.workspaceId())?.projects ?? []);
  readonly current = computed(() => this.entries().find(entry => entry.id === this.personaId() || entry.activation?.instanceId === this.personaId()) ?? null);
  readonly pageTitle = computed(() => {
    if (this.departments()) return 'Departments';
    if (this.personaId() === 'line-guardian') return 'Line guardian';
    if (this.dispatchProject()) return 'Dispatch review';
    if (this.goalsProject()) return 'Goals';
    if (this.personaId() === 'magazine') return 'Magazine';
    return this.current()?.title ?? 'Team';
  });
  readonly currentCard = computed(() => this.cards().find(card => card.entry === this.current()) ?? null);
  private readonly belongsToCurrent = (record: { personaId: string; instanceId?: string }) => {
    const current = this.current();
    return current ? belongsToPersona(current, record) : false;
  };
  readonly feed = computed(() => this.items().filter(item => this.belongsToCurrent(item)
    && (this.kind() === 'all' || item.kind === this.kind())
    && (this.state() === 'all' || (this.state() === 'open' ? isOpenPersonaItem(item) : item.state === this.state())))
    .sort((a, b) => this.sort() === 'importance'
      ? b.importance - a.importance || a.createdAtUtc.localeCompare(b.createdAtUtc)
      : b.createdAtUtc.localeCompare(a.createdAtUtc)));
  readonly personaReports = computed(() => this.reports().filter(report => this.belongsToCurrent(report))
    .sort((a, b) => b.publishedAtUtc.localeCompare(a.publishedAtUtc)));
  readonly proposals = computed(() => this.items().filter(item => this.belongsToCurrent(item) && item.kind === 'proposal'));
  readonly roleGroups = computed(() => {
    const groups = new Map<string, ReturnType<typeof personaCards>>();
    for (const card of this.cards()) {
      const role = card.entry.activation?.roleId || card.entry.id;
      groups.set(role, [...(groups.get(role) ?? []), card]);
    }
    return [...groups].map(([role, cards]) => ({
      role, cards, title: this.agentRoles().find(entry => entry.id === role)?.title
        ?? cards[0].entry.activation?.descriptor?.title ?? this.roleLabel(role),
    }));
  });
  readonly relationProjects = computed(() => {
    const place = this.current()?.activation?.place;
    return this.guardianProjects().filter(project => !project.archived
      && (place?.kind !== 'project' || project.id === place.id)).map(project => project.displayName);
  });
  constructor() {
    effect(() => { if (this.reportId()) this.tab.set('reports'); });
    effect(() => {
      const workspaces = this.workspaces();
      const requested = this.requestedWorkspaceId();
      const fallback = requested ? '' : workspaces[0]?.id ?? '';
      const workspace = requested ?? untracked(this.workspaceId);
      this.workspaceId.set(workspaces.some(entry => entry.id === workspace) ? workspace : fallback);
    });
    effect(onCleanup => {
      if (this.workspaceId() && !this.installationRole() && !this.departments() && this.personaId() !== 'magazine') {
        const request = untracked(() => this.load());
        onCleanup(() => request?.unsubscribe());
      }
    });
    effect(() => { const id = this.personaId(); const workspace = this.workspaceId(); this.sheet.set(null);
      if (id && workspace && !this.installationRole() && !this.departments() && id !== 'magazine' && id !== 'line-guardian' && !id.startsWith('dispatch:') && !id.startsWith('goals:')) this.loadSheet(workspace, id); });
    effect(() => { const active = this.current()?.activation;
      this.editedAttributes.set(active ? structuredClone(active.attributes) : null); });
  }
  changeWorkspace(id: string): void {
    this.steeringPreview.set(null);
    this.tabs.open({ kind: 'team', personaId: null, workspaceId: id });
  }

  load() {
    const id = this.workspaceId(); if (!id) return;
    this.loading.set(true); this.error.set('');
    const root = `/api/workspaces/${encodeURIComponent(id)}/personas`;
    return forkJoin({ list: this.http.get<{ personas: PersonaEntry[]; instances?: PersonaInstance[] }>(root),
      budget: this.http.get<PersonaBudget>(`${root}/budget`),
      items: this.http.get<PersonaItem[]>(`${root}/items`),
      reports: this.http.get<PersonaReport[]>(`${root}/reports`) }).subscribe({
      next: data => {
        this.agentRoles.set(data.list.personas);
        this.entries.set(this.instanceEntries(data.list.personas, data.list.instances));
        this.budget.set(data.budget);
        this.items.set(data.items); this.reports.set(data.reports); this.loading.set(false);
        this.http.get<PersonaReportRating[]>(`${root}/reports/ratings`).subscribe({
          next: rows => this.reportRatings.set(rows), error: () => this.reportRatings.set([]),
        }); },
      error: () => { this.error.set('Team data could not be loaded.'); this.loading.set(false); },
    });
  }
  private instanceEntries(roles: PersonaEntry[], instances?: PersonaInstance[]): PersonaEntry[] {
    if (!instances) return roles;
    const byRole = new Map(roles.map(role => [role.id, role]));
    return [...roles.filter(role => !role.activation), ...instances.flatMap(instance => {
      const role = byRole.get(instance.roleId ?? instance.personaId);
      if (!role) return [];
      const primary = role.activation?.instanceId === instance.instanceId;
      return [{
        ...role,
        id: primary ? role.id : instance.instanceId ?? instance.personaId,
        title: instance.displayName ?? role.title,
        descriptor: instance.descriptor ?? role.descriptor,
        adoptableRevision: primary ? role.adoptableRevision
          : instance.descriptorRevision !== role.revision ? role.revision : null,
        activation: instance,
      }];
    })];
  }

  personaPlace(instance: PersonaInstance | null): string {
    if (!instance?.place) return '';
    if (instance.place.kind === 'project')
      return 'Project ' + (this.guardianProjects().find(project => project.id === instance.place?.id)?.displayName ?? instance.place.id);
    return 'Workspace ' + (this.workspaces().find(workspace => workspace.id === instance.place?.id)?.displayName ?? instance.place.id);
  }

  async createProjectPersona(selection: { roleId: string; projectId: string; copyFromInstanceId?: string }): Promise<void> {
    this.busy.set('Create Persona'); this.error.set('');
    try {
      await firstValueFrom(this.http.post<PersonaInstance>(`/api/workspaces/${encodeURIComponent(this.workspaceId())}/personas/instances`, {
        roleId: selection.roleId, place: { kind: 'project', id: selection.projectId },
        copyFromInstanceId: selection.copyFromInstanceId,
      }));
      this.load();
    } catch (failure) { this.actionFailed(failure, 'The Persona could not be created.'); }
    finally { this.busy.set(''); }
  }

  copyPersona(project: string): void {
    const instance = this.current()?.activation;
    if (instance?.instanceId && instance.roleId && this.copyProjects().some(row => row.id === project) && !this.busy()) {
      void this.createProjectPersona({ roleId: instance.roleId, projectId: project, copyFromInstanceId: instance.instanceId });
    }
  }

  async renamePersona(instance: PersonaInstance, displayName: string, handle: string): Promise<void> {
    if (!instance.instanceId) return;
    this.busy.set('Save identity'); this.error.set('');
    try {
      await firstValueFrom(this.http.put(
        `/api/workspaces/${encodeURIComponent(this.workspaceId())}/personas/instances/${encodeURIComponent(instance.instanceId)}/identity`,
        { displayName, handle }));
      this.load();
    } catch (failure) { this.actionFailed(failure, 'The Persona identity could not be saved.'); }
    finally { this.busy.set(''); }
  }

  loadSheet(workspace: string, persona: string): void {
    const apply = (sheet: PersonaSheet | null): void => {
      if (this.workspaceId() === workspace && this.personaId() === persona) this.sheet.set(sheet);
    };
    this.http.get<PersonaSheet>(`/api/workspaces/${encodeURIComponent(workspace)}/personas/${encodeURIComponent(persona)}/sheet`)
      .subscribe({ next: apply, error: () => apply(null) });
  }
  ratingFor(reportId: string): string | null {
    return this.reportRatings().find(row => row.reportId === reportId)?.rating ?? null;
  }
  async rateReport(report: PersonaReport, rating: 'useful' | 'not-useful'): Promise<void> {
    this.busy.set(report.id); this.error.set('');
    try {
      const row = await firstValueFrom(this.http.post<PersonaReportRating>(
        `/api/workspaces/${encodeURIComponent(this.workspaceId())}/personas/reports/${encodeURIComponent(report.id)}/rating`, { rating }));
      this.reportRatings.update(rows => rows.some(existing => existing.reportId === row.reportId) ? rows : [...rows, row]);
      if (this.personaId()) this.loadSheet(this.workspaceId(), this.personaId()!);
    } catch { this.error.set('Report rating could not be saved.'); }
    finally { this.busy.set(''); }
  }
  editAttribute<K extends keyof PersonaAttributes>(key: K, value: PersonaAttributes[K]): void {
    const current = this.editedAttributes(); if (current) this.editedAttributes.set({ ...current, [key]: value });
  }
  editFocus(key: string, value: number): void {
    const current = this.editedAttributes(); if (!current?.focus) return;
    this.editedAttributes.set({ ...current, focus: { ...current.focus, [key]: value } });
  }
  focusTotal(): number { return Object.values(this.editedAttributes()?.focus ?? {}).reduce((sum, value) => sum + value, 0); }
  focusValid(): boolean { return this.editedAttributes()?.focus == null || this.focusTotal() === 100; }
  canSaveAttributes(): boolean {
    const attributes = this.editedAttributes();
    return !!attributes && !this.busy() && this.focusValid() &&
      attributes.thoroughness >= 1 && attributes.thoroughness <= 5 &&
      attributes.signalThreshold >= 0 && attributes.signalThreshold <= 100;
  }
  async saveAttributes(person: PersonaEntry): Promise<void> {
    const attributes = this.editedAttributes(); if (!attributes || !this.focusValid()) return;
    this.busy.set('Save attributes'); this.error.set('');
    try {
      await firstValueFrom(this.http.put(`/api/workspaces/${encodeURIComponent(this.workspaceId())}/personas/${encodeURIComponent(person.id)}/attributes`, { attributes }));
      this.load(); this.loadSheet(this.workspaceId(), person.id);
    } catch (failure) { this.actionFailed(failure, 'Attributes could not be saved.'); }
    finally { this.busy.set(''); }
  }
  openInstallationRole(role: string): void { this.open('installation:' + role); }
  /** Opens the operator's decision brief for the night that started yesterday (UTC), in this workspace's Magazine. */
  openOperatorBrief(): void {
    const start = new Date(Date.now() - 86_400_000).toISOString().slice(0, 10);
    this.tabs.open({ kind: 'magazine', scope: `workspace:${this.workspaceId()}`, slug: `operator-night-${start}`, label: 'Operator brief' });
  }
  openDepartments(): void { this.tabs.open({ kind: 'team', personaId: 'departments' }); }

  open(id: string | null): void { this.tabs.open({ kind: 'team', personaId: id, workspaceId: this.workspaceId() }); this.tab.set('feed'); }
  async action(path: string, key: string, rollback?: () => void): Promise<void> {
    if (!this.workspaceId()) return;
    this.busy.set(key); this.error.set('');
    try {
      await firstValueFrom(this.http.post(`/api/workspaces/${encodeURIComponent(this.workspaceId())}/personas/${path}`, {}));
      this.load();
    } catch (failure) {
      rollback?.();
      this.actionFailed(failure, rollback ? `${key} failed. The previous state has been restored.` : `${key} failed. Try again.`);
    } finally { this.busy.set(''); }
  }
  private actionFailed(failure: unknown, fallback: string): void {
    if (stepUpErrorCode(failure) === 'step-up-required') this.showVerification.set(true);
    this.error.set(stepUpMessage(failure, fallback));
  }
  verificationCompleted(): void {
    this.showVerification.set(false);
    this.error.set('');
  }
  async decide(item: PersonaItem, outcome: 'accepted' | 'rejected' | 'deferred' | 'resolved' | 'changed', reason?: string): Promise<void> {
    const before = this.items();
    this.items.set(before.map(row => row.id === item.id ? { ...row, state: outcome } : row));
    this.busy.set(item.id); this.error.set('');
    try {
      await firstValueFrom(this.http.post(`/api/workspaces/${encodeURIComponent(this.workspaceId())}/personas/items/${encodeURIComponent(item.id)}/decision`, { outcome, reason: reason?.trim() || undefined }));
      this.load();
    } catch {
      this.items.set(before); this.error.set('The decision failed. The previous item state has been restored.');
    } finally { this.busy.set(''); }
  }
  stopAll(): void {
    const before = this.entries();
    this.entries.set(before.map(entry => entry.activation && entry.activation.state !== 'inactive'
      && entry.activation.state !== 'retired'
      ? { ...entry, activation: { ...entry.activation, state: 'inactive' } } : entry));
    void this.action('stop-all', 'Stop all personas', () => this.entries.set(before));
  }
  async previewSteering(): Promise<void> {
    const workspace = this.workspaceId();
    this.steeringPreview.set(null);
    this.busy.set('Preview Steering activation');
    this.error.set('');
    try {
      const preview = await firstValueFrom(this.http.get<SteeringActivationPreview>(
        `/api/workspaces/${encodeURIComponent(workspace)}/personas/steering/activation-preview`));
      if (workspace === this.workspaceId()) this.steeringPreview.set(preview);
    } catch (failure) {
      this.actionFailed(failure, 'The Steering preview could not be loaded.');
    } finally { this.busy.set(''); }
  }

  async confirmSteering(): Promise<void> {
    const preview = this.currentSteeringPreview();
    if (!preview?.confirmation || this.busy()) return;
    this.busy.set('Confirm Steering activation');
    this.error.set('');
    try {
      await firstValueFrom(this.http.post(
        `/api/workspaces/${encodeURIComponent(preview.workspaceId)}/personas/steering/activate`,
        { steeringConfirmation: preview.confirmation }));
      this.steeringPreview.set(null);
      this.showVerification.set(true);
      this.load();
    } catch (failure) {
      if (stepUpErrorCode(failure) === 'steering-preview-required') this.steeringPreview.set(null);
      this.actionFailed(failure, 'Steering could not be activated.');
    } finally { this.busy.set(''); }
  }

  change(entry: PersonaEntry, verb: string): void {
    const instance = entry.activation;
    const path = verb === 'activate' && instance?.instanceId && entry.id === instance.instanceId
      ? `instances/${encodeURIComponent(instance.instanceId)}`
      : encodeURIComponent(entry.id);
    void this.action(`${path}/${verb}`, verb);
  }
  /**
   * Opens the in-app chat on this tab. The composer's location context for a
   * persona tab carries the reference `persona:<id>` (composer-location-context.ts).
   */
  ask(): void { this.chat.setOpen(true); }
  percent(used: number, allowance: number): number { return allowance ? Math.min(100, used / allowance * 100) : 0; }
  roleLabel(role: string): string { return role.replace(/[-_]/g, ' ').replace(/\b\w/g, letter => letter.toUpperCase()); }
}
