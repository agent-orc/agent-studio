import { RelatedLayoutComponent } from '../../focus-graph/related-layout/related-layout';
import { NgTemplateOutlet } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, afterRenderEffect, computed, effect, ElementRef, inject, input, signal, untracked } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import type { RegistryWorkspaceListItem } from '../../../models/task.model';
import { AuthService } from '../../../services/auth.service';
import { StudioTabStateService } from '../../studio-shell/services/studio-tab-state.service';
import { GoalCardComponent } from '../goal-card/goal-card';
import { VersionHistoryComponent } from '../../decision-records/version-history/version-history.component';
import { GoalDocument, GoalList, GoalView, sortGuardrails, sortOutcomes } from './goals.model';
import { ChangePreviewComponent } from '../../change-impact/change-preview/change-preview.component';
import { changePreviewHeaders, type ChangePreviewRequest } from '../../change-impact/change-impact.model';

/**
 * Goals page of one project: Guardrails by rank beside Outcomes.
 * `projectId` may be a registry id, display name or short code; a project
 * missing from the workspace list still loads, the server resolves it.
 */
@Component({ selector: 'app-goals-view', standalone: true, imports: [RelatedLayoutComponent, GoalCardComponent, LoadingSurfaceComponent, NgTemplateOutlet, VersionHistoryComponent, ChangePreviewComponent],
  templateUrl: './goals-view.html', styleUrl: './goals-view.scss', changeDetection: ChangeDetectionStrategy.OnPush })
export class GoalsViewComponent {
  readonly projectId = input.required<string>();
  readonly goalKey = input<string | null>(null);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  readonly workspaces = input<readonly RegistryWorkspaceListItem[]>([]);
  private readonly http = inject(HttpClient);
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
  readonly projectName = computed(() => this.list()?.projectName ?? this.project()?.displayName ?? this.projectId());
  readonly guardrails = computed(() => sortGuardrails(this.list()?.items ?? []));
  readonly outcomes = computed(() => sortOutcomes(this.list()?.items ?? []));
  readonly focusedGoal = computed(() => this.list()?.items.find(goal => goal.key === this.goalKey()) ?? null);
  readonly invalid = computed(() => this.list()?.invalid ?? []);
  private request = 0;

  constructor() {
    afterRenderEffect(() => {
      const key = this.goalKey();
      if (key && this.list()) {
        this.host.nativeElement.querySelector<HTMLElement>(`#goal-title-${CSS.escape(key)}`)?.focus();
      }
    });
    effect(() => {
      const project = this.projectId();
      untracked(() => { this.reviewing.set(null); this.load(project); });
    });
  }

  load(project = this.projectId()): void {
    const request = ++this.request;
    this.loading.set(true); this.error.set('');
    this.http.get<GoalList>(`/api/projects/${encodeURIComponent(project)}/goals`).subscribe({
      next: list => { if (request !== this.request) return; this.list.set(list); this.loading.set(false); },
      error: () => {
        if (request !== this.request) return;
        this.list.set(null); this.error.set('Goals could not be loaded.'); this.loading.set(false);
      },
    });
  }

  openGoal(key: string): void {
    this.tabs.open({ kind: 'team', teamMemberId: `goals:${this.projectId()}`, goalKey: key,
      workspaceId: this.project()?.workspaceId });
  }

  showInGraph(key: string): void {
    this.tabs.open({ kind: 'graph', projectName: this.project()?.displayName ?? this.projectName(),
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
    this.tabs.open({ kind: 'workbench', projectName: this.projectName(), projectId: this.project()?.id,
      workbenchId: doc.id, title: doc.title, key: doc.key ?? undefined });
  }
}
