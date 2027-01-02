import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal } from '@angular/core';
import { TooltipDirective } from 'coding-agent-chat/shared';
import type { TaskGoalLink } from '../../../../models/task.model';
import { ProjectGoalsService } from '../../../../services/project-goals.service';
import { goalsRoute, teamHref } from '../../../../core/navigation/studio-route';

/** The loaded goal title for one project and goal key; null title when the list lacks the key or failed. */
interface LoadedTitle { project: string; key: string; title: string | null }

/**
 * The card's direct goal link (AGT-5275): goal key, goal title and milestone
 * id in the task header. The key opens the project's Goals page focused on
 * the goal. A card without a goal renders nothing.
 */
@Component({
  selector: 'app-task-goal-link',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [TooltipDirective],
  templateUrl: './task-goal-link.component.html',
  styleUrl: './task-goal-link.component.scss',
})
export class TaskGoalLinkComponent {
  readonly projectName = input.required<string>();
  readonly goal = input<TaskGoalLink | null | undefined>(null);
  /** False where a row label already says "Goal". */
  readonly labelled = input(true);

  private readonly goals = inject(ProjectGoalsService);
  private readonly loaded = signal<LoadedTitle | null>(null);

  readonly key = computed(() => this.goal()?.key?.trim() || null);
  readonly milestone = computed(() => this.goal()?.milestone?.trim() || null);
  readonly title = computed(() => {
    const loaded = this.loaded();
    return loaded && loaded.project === this.projectName() && loaded.key === this.key() ? loaded.title : null;
  });
  readonly href = computed(() => {
    const key = this.key();
    if (!key) return null;
    const hash = typeof window === 'undefined' ? '' : window.location.hash;
    return teamHref({ kind: 'team', teamMemberId: goalsRoute(this.projectName()), goalKey: key }, hash);
  });

  constructor() {
    effect(onCleanup => {
      const project = this.projectName();
      const key = this.key();
      if (!key) return;
      const request = this.goals.list(project).subscribe({
        next: list => this.loaded.set({ project, key, title: list.items.find(goal => goal.key === key)?.title ?? null }),
        // The key stays readable and linked without a title; the Goals page reports the failure itself.
        error: () => this.loaded.set({ project, key, title: null }),
      });
      onCleanup(() => request.unsubscribe());
    });
  }
}
