import { ChangeDetectionStrategy, Component, effect, inject, input, signal } from '@angular/core';
import type { HttpErrorResponse } from '@angular/common/http';
import { TaskService } from '../../../../../services/task.service';
import { PictureComparisonComponent, type PicturePair } from '../../../../screenshots';

/**
 * Loads the before and after pairs of a card and shows them at the top of its
 * Result. A card without a pair renders nothing, so its Result looks as before.
 */
@Component({
  selector: 'app-task-picture-pairs',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [PictureComparisonComponent],
  templateUrl: './task-picture-pairs.component.html',
  styleUrl: './task-picture-pairs.component.scss',
})
export class TaskPicturePairsComponent {
  private readonly tasks = inject(TaskService);

  readonly jobId = input.required<string>();
  readonly watchPath = input<string | null>(null);
  /** The current report. A new delivery replaces it, and its pictures are read again. */
  readonly revision = input<string | null>(null);

  /** Acceptance conditions a picture proves, by its path. */
  readonly proves = input<ReadonlyMap<string, readonly string[]>>(new Map());

  readonly pairs = signal<readonly PicturePair[]>([]);
  readonly failed = signal(false);

  private loadedFor: string | null = null;

  constructor() {
    effect(onCleanup => {
      const jobId = this.jobId();
      const watchPath = this.watchPath();
      this.revision();
      const card = `${watchPath ?? ''}::${jobId}`;
      if (card !== this.loadedFor) this.pairs.set([]);
      this.loadedFor = card;
      const request = this.tasks.getPicturePairs(jobId, watchPath).subscribe({
        next: response => {
          this.pairs.set(response?.pairs ?? []);
          this.failed.set(false);
        },
        // A server without this route answers 404: there is nothing to compare.
        error: (error: HttpErrorResponse) => this.failed.set(error.status !== 404),
      });
      onCleanup(() => request.unsubscribe());
    });
  }
}
