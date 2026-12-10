import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, afterRenderEffect, computed, effect, ElementRef, inject, input, signal, untracked } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import type { RegistryWorkspaceListItem } from '../../../models/task.model';
import { StudioTabStateService } from '../../studio-shell/services/studio-tab-state.service';
import { GoalCardComponent } from '../goal-card/goal-card';
import { GoalDocument, GoalList, sortGuardrails, sortOutcomes } from './goals.model';

/**
 * Read-only Goals page of one project: Guardrails by rank beside Outcomes.
 * `projectId` may be a registry id, display name or short code; a project
 * missing from the workspace list still loads, the server resolves it.
 */
@Component({ selector: 'app-goals-view', standalone: true, imports: [GoalCardComponent, LoadingSurfaceComponent],
  templateUrl: './goals-view.html', styleUrl: './goals-view.scss', changeDetection: ChangeDetectionStrategy.OnPush })
export class GoalsViewComponent {
  readonly projectId = input.required<string>();
  readonly goalKey = input<string | null>(null);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  readonly workspaces = input<readonly RegistryWorkspaceListItem[]>([]);
  private readonly http = inject(HttpClient);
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
  readonly invalid = computed(() => this.list()?.invalid ?? []);
  private request = 0;

  constructor() {
    afterRenderEffect(() => {
      const key = this.goalKey();
      if (key && this.list()) {
        this.host.nativeElement.querySelector<HTMLElement>(`#goal-title-${CSS.escape(key)}`)?.focus();
      }
    });
    effect(() => { const project = this.projectId(); untracked(() => this.load(project)); });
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

  showInGraph(key: string): void {
    this.tabs.open({ kind: 'graph', projectName: this.project()?.displayName ?? this.projectName(),
      options: { focus: `goal:${key}` } });
  }

  openDocument(doc: GoalDocument): void {
    this.tabs.open({ kind: 'workbench', projectName: this.projectName(), projectId: this.project()?.id,
      workbenchId: doc.id, title: doc.title, key: doc.key ?? undefined });
  }
}
