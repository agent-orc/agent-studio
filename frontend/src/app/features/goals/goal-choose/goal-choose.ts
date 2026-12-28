import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, input, linkedSignal, output, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { forkJoin, of } from 'rxjs';
import type { GoalTeam, GoalView } from '../../../models/project-goals.model';
import { AuthService } from '../../../services/auth.service';
import { ProjectGoalsService } from '../../../services/project-goals.service';
import { memberGroups } from '../goal-page.model';

/**
 * "Choose" beside a goal without a responsible member (AGT-5559): the Owner
 * picks a member of the project team or the workspace team, and the goal field
 * route writes it as the owner with the revision this page read. After a stale
 * revision the choice stays selected until the goal is loaded again.
 */
@Component({
  selector: 'app-goal-choose',
  imports: [DisclosureMarkerComponent, PendingButtonDirective],
  templateUrl: './goal-choose.html',
  styleUrl: './goal-choose.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class GoalChooseComponent {
  readonly projectId = input.required<string>();
  readonly goalKey = input.required<string>();
  readonly goal = input<GoalView | null>(null);
  readonly chosen = output<GoalView>();

  private readonly goals = inject(ProjectGoalsService);
  private readonly auth = inject(AuthService);
  private readonly destroyRef = inject(DestroyRef);
  private readonly current = linkedSignal(() => this.goal());
  private readonly team = signal<GoalTeam | null>(null);
  readonly open = signal(false);
  readonly loading = signal(false);
  readonly saving = signal(false);
  readonly error = signal('');
  /** The members or the goal must be read again before a choice can be saved. */
  readonly retry = signal(false);
  readonly selected = signal('');

  /** The field route takes the Owner only and refuses a draft, which has its own review. */
  readonly allowed = computed(() => this.auth.status()?.user?.role === 'owner'
    && !['draft', 'rejected'].includes(this.goal()?.state ?? ''));
  readonly groups = computed(() => { const team = this.team(); return team && memberGroups(team, this.current()?.contributors ?? []); });

  toggle(): void {
    this.open.update(open => !open);
    if (this.open()) {
      this.selected.set('');
      this.load(this.goal());
    }
  }

  /** Reads the members, and the goal unless the page has it. */
  load(known: GoalView | null = null): void {
    if (this.loading()) return;
    this.loading.set(true);
    this.error.set('');
    this.retry.set(false);
    forkJoin({
      team: this.goals.team(this.projectId()),
      goal: known ? of(known) : this.goals.get(this.projectId(), this.goalKey()),
    }).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: ({ team, goal }) => {
        this.loading.set(false);
        this.team.set(team);
        this.current.set(goal);
        // Someone else may have chosen meanwhile; the page then shows that member.
        if (!known && (this.goal() || goal.responsible.filled)) this.chosen.emit(goal);
      },
      error: response => {
        this.loading.set(false);
        this.retry.set(true);
        this.error.set(response?.error?.message ?? 'The members could not be loaded.');
      },
    });
  }

  save(): void {
    const goal = this.current();
    const owner = this.selected();
    if (this.saving() || !goal || !owner) return;
    this.saving.set(true);
    this.error.set('');
    this.goals.set(this.projectId(), this.goalKey(), { owner, expectedRevision: goal.revision })
      .pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
        next: result => {
          this.saving.set(false);
          if (!result.goal) { this.error.set(result.error ?? 'The member could not be saved.'); return; }
          this.open.set(false);
          this.chosen.emit(result.goal);
        },
        error: response => {
          this.saving.set(false);
          const stale = response?.error?.errorCode === 'stale-revision';
          this.retry.set(stale);
          this.error.set(stale ? 'This goal changed since you opened it. Load it again, then save. Your choice stays selected.'
            : response?.error?.error ?? 'The member could not be saved.');
        },
      });
  }
}
