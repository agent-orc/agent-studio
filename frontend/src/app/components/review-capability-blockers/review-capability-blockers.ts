import { DatePipe } from '@angular/common';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, effect, inject, input, output, signal, untracked } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { catchError, EMPTY, merge, Subject, switchMap, timer } from 'rxjs';

interface ReviewCapabilityBlocker {
  attemptId: string;
  taskKey: string;
  blockedSince: string;
  missingCapabilities: readonly string[];
  reason: string;
}

@Component({
  selector: 'app-review-capability-blockers',
  imports: [DatePipe, PendingButtonDirective, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './review-capability-blockers.html',
  styleUrl: './review-capability-blockers.scss',
})
export class ReviewCapabilityBlockersComponent {
  private readonly http = inject(HttpClient);
  private readonly destroyRef = inject(DestroyRef);
  private readonly refresh = new Subject<void>();
  readonly projectName = input.required<string>();
  readonly taskKey = input<string>();
  readonly mutationsBlocked = input(false);
  readonly replanned = output<void>();
  readonly rows = signal<readonly ReviewCapabilityBlocker[]>([]);
  readonly pending = signal<string | null>(null);
  readonly error = signal<string | null>(null);
  readonly readFailed = signal(false);

  constructor() {
    effect(onCleanup => {
      const project = this.projectName();
      const task = this.taskKey();
      untracked(() => {
        this.rows.set([]);
        this.readFailed.set(false);
        this.error.set(null);
      });
      if (!project) return;
      const poll = merge(timer(0, 60_000), this.refresh).pipe(
        switchMap(() => this.http.get<ReviewCapabilityBlocker[]>(this.path(project)).pipe(
          catchError(() => {
            this.readFailed.set(true);
            return EMPTY;
          }),
        )),
      ).subscribe(rows => {
        this.rows.set(task === undefined ? rows : rows.filter(row => row.taskKey === task));
        this.readFailed.set(false);
      });
      onCleanup(() => poll.unsubscribe());
    });
  }

  replan(row: ReviewCapabilityBlocker): void {
    if (this.pending() || this.readFailed() || this.mutationsBlocked()) return;
    const project = this.projectName();
    const task = this.taskKey();
    this.pending.set(row.attemptId);
    this.error.set(null);
    this.http.post(`${this.path(project)}/${encodeURIComponent(row.attemptId)}/replan`, {})
      .pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: () => {
        this.pending.set(null);
        if (this.projectName() !== project || this.taskKey() !== task) return;
        this.rows.update(rows => rows.filter(item => item.attemptId !== row.attemptId));
        this.refresh.next();
        this.replanned.emit();
      },
      error: (failure: HttpErrorResponse) => {
        this.pending.set(null);
        if (this.projectName() !== project || this.taskKey() !== task) return;
        this.error.set(failure.error?.message ?? 'Review could not be replanned. Try again.');
        if (failure.status === 409) this.refresh.next();
      },
    });
  }

  private path(project: string): string {
    return `/api/projects/${encodeURIComponent(project)}/review-capability-blockers`;
  }
}
