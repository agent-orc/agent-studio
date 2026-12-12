import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { GraphPreviewDirective } from '../../../focus-graph/references/graph-preview/graph-preview';
import { StudioTabStateService } from '../../../studio-shell/services/studio-tab-state.service';
import { goalsRoute } from '../../../team-member-team';

interface GoalTitles { projectName: string; titles: ReadonlyMap<string, string> }

/** The goals a Dossier contributes to, as key chips that open the project's Goals page. */
@Component({ selector: 'app-dossier-goal-links', standalone: true, imports: [GraphPreviewDirective],
  templateUrl: './dossier-goal-links.html', styleUrl: './dossier-goal-links.scss', changeDetection: ChangeDetectionStrategy.OnPush })
export class DossierGoalLinksComponent {
  readonly projectName = input.required<string>();
  readonly goals = input<readonly string[] | null | undefined>([]);
  private readonly http = inject(HttpClient);
  private readonly tabs = inject(StudioTabStateService);
  private readonly loaded = signal<GoalTitles | null>(null);
  private readonly hasGoals = computed(() => (this.goals()?.length ?? 0) > 0);
  readonly links = computed(() => {
    const loaded = this.loaded();
    const titles = loaded?.projectName === this.projectName() ? loaded.titles : null;
    return (this.goals() ?? []).map(key => ({ key, title: titles?.get(key) ?? null }));
  });

  constructor() {
    effect(onCleanup => {
      const project = this.projectName();
      if (!this.hasGoals() || untracked(this.loaded)?.projectName === project) return;
      const request = this.http.get<{ items: { key: string; title: string }[] }>(`/api/projects/${encodeURIComponent(project)}/goals`)
        .subscribe({
          next: list => this.loaded.set({ projectName: project, titles: new Map(list.items.map(goal => [goal.key, goal.title])) }),
          // Keys stay readable without titles; the Goals page reports the failure itself.
          error: () => this.loaded.set({ projectName: project, titles: new Map() }),
        });
      onCleanup(() => request.unsubscribe());
    });
  }

  open(): void { this.tabs.open({ kind: 'team', teamMemberId: goalsRoute(this.projectName()) }); }
}
