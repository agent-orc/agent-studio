import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, input, output, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import type { GoalView } from '../../../models/project-goals.model';
import { ProjectGoalsService, type GoalMove } from '../../../services/project-goals.service';
import { earliestResumeDate, pauseAction } from '../goal-page.model';

/**
 * Pause or Resume of an Outcome (AGT-5288, owner decision E8). The page shows
 * it to the Owner only; the move route refuses everyone else. Pausing takes a
 * reason and an optional resume date, resuming a reason.
 */
@Component({
  selector: 'app-goal-pause',
  imports: [DisclosureMarkerComponent, PendingButtonDirective],
  templateUrl: './goal-pause.html',
  styleUrl: './goal-pause.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class GoalPauseComponent {
  readonly projectId = input.required<string>();
  readonly goal = input.required<GoalView>();
  /** The goal as the server wrote it after a successful move. */
  readonly moved = output<GoalView>();

  private readonly goals = inject(ProjectGoalsService);
  private readonly destroyRef = inject(DestroyRef);
  readonly action = computed(() => pauseAction(this.goal()));
  readonly open = signal(false);
  readonly saving = signal(false);
  readonly error = signal('');
  readonly minResumeDate = signal(earliestResumeDate(new Date()));

  toggle(): void {
    this.open.update(open => !open);
    this.error.set('');
  }

  submit(event: SubmitEvent): void {
    event.preventDefault();
    const action = this.action();
    if (this.saving() || !action || !(event.target instanceof HTMLFormElement)) return;
    const form = new FormData(event.target);
    const reason = String(form.get('reason') ?? '').trim();
    if (!reason) { this.error.set('Give a reason.'); return; }
    const resumeOn = String(form.get('pausedUntil') ?? '').trim();
    const goal = this.goal();
    const move: GoalMove = { to: action === 'pause' ? 'paused' : 'active', reason, expectedRevision: goal.revision,
      ...(action === 'pause' && resumeOn ? { pausedUntil: resumeOn } : {}) };
    this.saving.set(true);
    this.error.set('');
    this.goals.move(this.projectId(), goal.key, move).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: result => {
        this.saving.set(false);
        if (!result.goal) { this.error.set(result.error ?? 'The goal could not be changed.'); return; }
        this.open.set(false);
        this.moved.emit(result.goal);
      },
      error: response => {
        this.saving.set(false);
        this.error.set(response?.error?.error ?? (action === 'pause' ? 'The goal could not be paused.' : 'The goal could not be resumed.'));
      },
    });
  }
}
