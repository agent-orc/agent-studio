import { DecimalPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import type { RegistryProjectSummary } from '../../../models/task.model';
import type { GoalCostAccount } from '../../../models/project-goals.model';
import { ProjectGoalsService } from '../../../services/project-goals.service';
import { ProjectLookupService } from '../../../services/project-lookup.service';
import { goalCostPresentation } from '../goal-page.model';

interface ProjectRef { workspaceId: string; id: string }

type CostState = 'resolving' | 'loading' | 'ready' | 'not-available' | 'forbidden' | 'unknown-project' | 'failed';

/**
 * U7 of the goal page (AGT-5290, owner decision E7): the goal cost account of
 * AGT-5014 T5. A 404 reads "Cost account not available yet" with no figures;
 * an answer shows spent, as a lower bound when entries are unpriced. Budget
 * and share need the goal budget of AGT-5014 T6 and read "No budget set".
 */
@Component({
  selector: 'app-goal-costs',
  imports: [DecimalPipe],
  templateUrl: './goal-costs.html',
  styleUrl: './goal-costs.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class GoalCostsComponent {
  /** The project as the address names it: registry id, display name or short code. */
  readonly projectId = input.required<string>();
  readonly goalKey = input.required<string>();

  private readonly goals = inject(ProjectGoalsService);
  private readonly lookup = inject(ProjectLookupService);

  readonly state = signal<CostState>('resolving');
  readonly account = signal<GoalCostAccount | null>(null);
  readonly costs = computed(() => goalCostPresentation(this.account()));
  private request = 0;

  /**
   * The registry project the address names; the quota route needs its
   * workspace and registry id. Compared by value, so a registry refresh with
   * the same project does not read the cost account again.
   */
  readonly project = computed<ProjectRef | null>(() => {
    const project = resolveProject(this.lookup.allProjects(), this.projectId());
    return project ? { workspaceId: project.workspaceId, id: project.id } : null;
  }, { equal: (a, b) => a?.workspaceId === b?.workspaceId && a?.id === b?.id });

  constructor() {
    effect(() => {
      const project = this.project();
      const loaded = this.lookup.loaded();
      const key = this.goalKey();
      untracked(() => this.load(project, loaded, key));
    });
  }

  reload(): void {
    this.load(this.project(), this.lookup.loaded(), this.goalKey());
  }

  private load(project: ProjectRef | null, loaded: boolean, key: string): void {
    const request = ++this.request;
    this.account.set(null);
    if (!project) { this.state.set(loaded ? 'unknown-project' : 'resolving'); return; }
    this.state.set('loading');
    this.goals.costAccount(project.workspaceId, project.id, key).subscribe({
      next: account => {
        if (request !== this.request) return;
        this.account.set(account);
        this.state.set(goalCostPresentation(account) ? 'ready' : 'failed');
      },
      error: response => {
        if (request !== this.request) return;
        const status = response?.status;
        this.state.set(status === 404 ? 'not-available' : status === 401 || status === 403 ? 'forbidden' : 'failed');
      },
    });
  }
}

function resolveProject(projects: readonly RegistryProjectSummary[], address: string): RegistryProjectSummary | null {
  const wanted = address.trim().toLowerCase();
  return projects.find(project => project.id.toLowerCase() === wanted)
    ?? projects.find(project => project.displayName.toLowerCase() === wanted)
    ?? projects.find(project => project.shortCode?.toLowerCase() === wanted)
    ?? null;
}
