import { FocusGraphComponent, FocusGraphService } from '../../focus-graph';
import { GoalEscalationsComponent, GoalResponsibleComponent } from '../../goals';
import { OfflineBannerComponent } from '../../../components/offline-banner/offline-banner.component';
import { type GraphOptions } from '../../../core/navigation/graph-route-options';
import { goalHref } from '../../../core/navigation/studio-route';
import { PaneTabsComponent } from '@studio/ui/components/pane-tabs/pane-tabs.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { catchError, from, map, mergeMap, of } from 'rxjs';
import { goalRelations, type GoalRelations } from './goal-relations';
import { DatePipe, NgTemplateOutlet } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, afterRenderEffect, computed, effect, ElementRef, inject, input, signal, untracked } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import type { GoalDecision } from '../../../models/project-goals.model';
import type { RegistryWorkspaceListItem } from '../../../models/task.model';
import { AuthService } from '../../../services/auth.service';
import { StudioTabStateService } from '../../studio-shell/services/studio-tab-state.service';
import { ProjectGoalsService } from '../../../services/project-goals.service';
import { GoalCardComponent } from '../goal-card/goal-card';
import { VersionHistoryComponent } from '../../decision-records/version-history/version-history.component';
import { GoalDocument, GoalList, GoalView, archivedGoals, archivedResponsible, goalStateLabel, goalStateTone, groupGoalStates, healthLabel, healthTone, openGoals } from './goals.model';
import { ChangePreviewComponent } from '../../change-impact/change-preview/change-preview.component';
import { changePreviewHeaders, type ChangePreviewRequest } from '../../change-impact/change-impact.model';

/**
 * Goals, their linked work, and lifecycle states for one project.
 * `projectId` may be a registry id, display name or short code; a project
 * missing from the workspace list still loads, the server resolves it.
 */
@Component({ selector: 'app-goals-view', standalone: true, imports: [DatePipe, FocusGraphComponent, GoalCardComponent, GoalEscalationsComponent, GoalResponsibleComponent, LoadingSurfaceComponent, NgTemplateOutlet,
    OfflineBannerComponent, PaneTabsComponent, StatusIndicatorComponent, VersionHistoryComponent, ChangePreviewComponent],
  templateUrl: './goals-view.html', styleUrl: './goals-view.scss', changeDetection: ChangeDetectionStrategy.OnPush })
export class GoalsViewComponent {
  readonly projectId = input.required<string>();
  readonly goalKey = input<string | null>(null);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  readonly workspaces = input<readonly RegistryWorkspaceListItem[]>([]);
  private readonly http = inject(HttpClient);
  private readonly projectGoals = inject(ProjectGoalsService);
  private readonly auth = inject(AuthService);
  readonly isOwner = computed(() => this.auth.status()?.user?.role === 'owner');
  readonly reviewing = signal<string | null>(null);
  readonly outcome = signal('adopted');
  readonly saving = signal(false);
  readonly decisionError = signal('');
  /** AGT-4977: a goal edit shows who reads the goal before the decision is saved. */
  readonly pendingDecision = signal<{ key: string; body: Record<string, unknown>; request: ChangePreviewRequest } | null>(null);
  private readonly tabs = inject(StudioTabStateService);
  readonly list = signal<GoalList | null>(null);
  readonly loading = signal(false);
  readonly error = signal('');
  readonly project = computed(() => {
    const id = this.projectId();
    return this.workspaces().flatMap(workspace => workspace.projects)
      .find(project => project.id === id || project.displayName === id || project.shortCode === id) ?? null;
  });
  readonly projectName = computed(() => {
    const name = this.list()?.projectName;
    return this.project()?.displayName ?? (name && !/^PROJ-\d+$/i.test(name) ? name : null);
  });
  readonly activeTab = signal('open');
  readonly viewTabs = computed(() => [
    { id: 'open', label: 'Open', badge: this.list() ? this.goals().length : undefined },
    { id: 'archive', label: 'Archive', badge: this.list() ? this.archive().length : undefined },
    { id: 'canvas', label: 'System Canvas' },
    { id: 'board', label: 'Goal board' },
  ]);
  readonly canvasOptions = signal<GraphOptions>({});
  readonly graph = inject(FocusGraphService);
  readonly links = signal<ReadonlyMap<string, GoalRelations | null>>(new Map());
  readonly goalStateLabel = goalStateLabel;
  readonly goalStateTone = goalStateTone;
  readonly healthLabel = healthLabel;
  readonly healthTone = healthTone;
  readonly archivedResponsible = archivedResponsible;
  /** The goals of the tab "Open" and of the board. */
  readonly goals = computed(() => openGoals(this.list()?.items ?? []));
  /** AGT-5558: the ended Outcomes, newest first. */
  readonly archive = computed(() => archivedGoals(this.list()?.items ?? []));
  private readonly guardrails = computed(() => this.goals().filter(goal => goal.type === 'guardrail'));
  private readonly outcomes = computed(() => this.goals().filter(goal => goal.type === 'outcome'));
  /** The address names a goal in the archive. */
  private readonly archiveNamed = computed(() => this.archive().some(goal => goal.key === this.goalKey()));
  readonly lanes = computed(() => [
    { id: 'guardrails', label: 'Guardrails', order: 'Goals without a responsible member first, then by rank.', goals: this.guardrails() },
    { id: 'outcomes', label: 'Outcomes', order: 'Goals without a responsible member first, then by key.', goals: this.outcomes() },
  ].map(lane => ({ ...lane, states: groupGoalStates(lane.goals) })));
  readonly selectedKey = signal<string | null>(null);
  readonly selectedGoal = computed<GoalView | undefined>(() => {
    const goals = this.activeTab() === 'archive' ? this.archive() : this.goals();
    return goals.find(goal => goal.key === this.selectedKey()) ?? goals[0];
  });
  private readonly shownKey = computed(() => this.selectedGoal()?.key ?? null);
  /** AGT-5289: the selected goal's decisions, read for its open hard-limit escalations; null while loading or failed. */
  readonly selectedDecisions = signal<GoalDecision[] | null>(null);
  readonly selectedDecisionsFailed = signal(false);
  private readonly linkRetry = signal(0);
  readonly invalid = computed(() => this.list()?.invalid ?? []);
  private request = 0;

  constructor() {
    effect(() => {
      const project = this.projectId();
      untracked(() => {
        this.list.set(null);
        this.review(null);
        this.load(project);
      });
    });
    effect(() => {
      this.projectId();
      const key = this.goalKey();
      this.selectedKey.set(key);
      this.activeTab.set(this.archiveNamed() ? 'archive' : 'open');
      this.canvasOptions.set({});
    });
    effect(onCleanup => {
      const project = this.projectId();
      const list = this.list();
      this.linkRetry();
      this.links.set(new Map());
      if (!list?.items.length) return;
      const sub = from(list.items).pipe(
        mergeMap(goal => this.graph.read(project, {
          focus: `goal:${goal.key}`, depth: '2', types: 'document,decision,card,report',
          relations: 'serves,uses as criterion,contains,shapes,measures',
        }, true).pipe(map(graph => ({ key: goal.key, links: goalRelations(graph) })),
          catchError(() => of({ key: goal.key, links: null }))), 4),
      ).subscribe(({ key, links }) => this.links.update(current => new Map(current).set(key, links)));
      onCleanup(() => sub.unsubscribe());
    });
    effect(onCleanup => {
      const project = this.projectId();
      const key = this.shownKey();
      this.selectedDecisions.set(null);
      this.selectedDecisionsFailed.set(false);
      if (!key) return;
      const sub = this.projectGoals.decisions(project, key).subscribe({
        next: decisions => this.selectedDecisions.set(decisions),
        error: () => this.selectedDecisionsFailed.set(true),
      });
      onCleanup(() => sub.unsubscribe());
    });
    afterRenderEffect(() => {
      const key = this.goalKey();
      if (key && this.list()) {
        this.host.nativeElement.querySelector<HTMLElement>(`#goal-title-${CSS.escape(key)}`)?.focus();
      }
    });
  }

  load(project = this.projectId()): void {
    const request = ++this.request;
    this.loading.set(true); this.error.set('');
    this.projectGoals.list(project).subscribe({
      next: list => { if (request !== this.request) return; this.list.set(list); this.loading.set(false); },
      error: () => {
        if (request !== this.request) return;
        this.list.set(null); this.error.set('Goals could not be loaded.'); this.loading.set(false);
      },
    });
  }

  /** A goal as the server wrote or read it; the list keeps the fields only its own read carries. */
  replaceGoal(goal: GoalView): void {
    // A chosen member moves the goal in the list; the details stay on the goal they show.
    this.selectedKey.set(this.shownKey());
    this.list.update(list => list && { ...list, items: list.items.map(item => item.key === goal.key ? { ...item, ...goal } : item) });
  }

  changeTab(tab: string): void {
    const goal = this.selectedGoal();
    if (tab === 'canvas' && goal && !this.canvasOptions().focus) {
      this.traceGoal(goal.key);
    } else {
      this.activeTab.set(tab);
    }
  }

  retryLinks(): void { this.linkRetry.update(value => value + 1); }

  selectGoal(key: string): void {
    this.review(null);
    this.selectedKey.set(key);
  }

  traceGoal(key: string): void {
    this.canvasOptions.set({ focus: `goal:${key}` });
    this.activeTab.set('canvas');
  }

  /** AGT-5288: each goal opens its own page, `#/goals/<project>/<goalKey>`. */
  openGoal(key: string): void {
    this.tabs.open({ kind: 'goal', projectName: this.projectId(), goalKey: key });
  }

  goalPageHref(key: string): string {
    return goalHref({ projectName: this.projectId(), goalKey: key });
  }

  /** A plain click opens the page in place; a modified click keeps the browser's own handling. */
  openGoalPage(event: MouseEvent, key: string): void {
    if (event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
    event.preventDefault();
    this.openGoal(key);
  }

  showInGraph(key: string): void {
    this.tabs.open({ kind: 'graph', projectName: this.projectName() ?? this.projectId(),
      options: { focus: `goal:${key}` } });
  }

  review(key: string | null): void {
    this.pendingDecision.set(null);
    this.reviewing.set(key);
    this.outcome.set('adopted');
    this.decisionError.set('');
  }

  decide(event: SubmitEvent, goal: GoalView): void {
    event.preventDefault();
    if (this.saving() || !this.isOwner() || !(event.target instanceof HTMLFormElement)) return;
    const project = this.projectId();
    const fields = Object.fromEntries(new FormData(event.target));
    const body = { ...fields, expectedRevision: goal.revision,
      ...(fields['rank'] ? { rank: Number(fields['rank']) } : {}) };
    this.decisionError.set('');
    this.pendingDecision.set({ key: goal.key, body, request: { kind: 'goal', id: `${project}:${goal.key}`, change: { action: 'edit' } } });
  }

  saveDecision(goal: GoalView, previewId: string): void {
    const pending = this.pendingDecision();
    if (this.saving() || !pending || pending.key !== goal.key) return;
    const project = this.projectId();
    this.saving.set(true);
    this.decisionError.set('');
    this.http.post<{ goal: GoalView }>(
      `/api/projects/${encodeURIComponent(project)}/goals/${goal.key}/draft-decision`, pending.body,
      { headers: changePreviewHeaders(previewId) },
    ).subscribe({
      next: result => {
        this.saving.set(false);
        if (this.projectId() !== project) return;
        this.list.update(list => list && { ...list, items: list.items.map(item => item.key === goal.key ? result.goal : item) });
        this.review(null);
      },
      error: response => {
        this.saving.set(false);
        if (this.projectId() !== project) return;
        this.decisionError.set(response.error?.error ?? 'The draft decision could not be saved.');
      },
    });
  }

  openDocument(doc: GoalDocument): void {
    this.tabs.open({ kind: 'workbench', projectName: this.projectName() ?? this.projectId(), projectId: this.project()?.id,
      workbenchId: doc.id, title: doc.title, key: doc.key ?? undefined });
  }
}
