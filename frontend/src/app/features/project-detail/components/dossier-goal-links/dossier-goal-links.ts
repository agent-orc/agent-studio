import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { GraphPreviewDirective } from '../../../focus-graph/references/graph-preview/graph-preview';
import { StudioTabStateService } from '../../../../core/navigation/studio-tab-state.service';
import { goalsRoute } from '../../../team-member-team';

/** `requested` holds every key a finished load for the project covered, so a key the list lacks is asked for only once. */
interface GoalTitles { projectName: string; titles: ReadonlyMap<string, string>; requested: ReadonlySet<string> }

/** The goals a Dossier contributes to, as key chips that open the project's Goals page. */
@Component({ selector: 'app-dossier-goal-links', standalone: true, imports: [GraphPreviewDirective],
  templateUrl: './dossier-goal-links.html', styleUrl: './dossier-goal-links.scss', changeDetection: ChangeDetectionStrategy.OnPush })
export class DossierGoalLinksComponent {
  readonly projectName = input.required<string>();
  readonly goals = input<readonly string[] | null | undefined>([]);
  private readonly http = inject(HttpClient);
  private readonly tabs = inject(StudioTabStateService);
  private readonly loaded = signal<GoalTitles | null>(null);
  readonly links = computed(() => {
    const loaded = this.loaded();
    const titles = loaded?.projectName === this.projectName() ? loaded.titles : null;
    return (this.goals() ?? []).map(key => ({ key, title: titles?.get(key) ?? null }));
  });

  constructor() {
    effect(onCleanup => {
      const project = this.projectName();
      const keys = this.goals() ?? [];
      const loaded = untracked(this.loaded);
      const current = loaded?.projectName === project ? loaded : null;
      if (keys.length === 0 || (current && keys.every(key => current.titles.has(key) || current.requested.has(key)))) return;
      const requested = new Set([...(current?.requested ?? []), ...keys]);
      const request = this.http.get<{ items: { key: string; title: string }[] }>(`/api/projects/${encodeURIComponent(project)}/goals`)
        .subscribe({
          next: list => this.loaded.set({ projectName: project, titles: new Map(list.items.map(goal => [goal.key, goal.title])), requested }),
          // Keys stay readable without titles; the Goals page reports the failure itself.
          error: () => this.loaded.set({ projectName: project, titles: current?.titles ?? new Map(), requested }),
        });
      onCleanup(() => request.unsubscribe());
    });
  }

  open(): void { this.tabs.open({ kind: 'team', teamMemberId: goalsRoute(this.projectName()) }); }
}
