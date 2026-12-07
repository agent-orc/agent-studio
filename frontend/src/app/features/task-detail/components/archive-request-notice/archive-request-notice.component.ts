import { ChangeDetectionStrategy, Component, computed, inject, input, signal } from '@angular/core';
import { TaskState, type TaskInfo } from '../../../../models/task.model';
import { TaskService } from '../../../../services/task.service';
import { NotificationService } from '@studio/ui/services/notification.service';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';

/**
 * AGT-4743: archiving is routine for the operator role, except when it would
 * discard a delivery that is not in the integration branch. Studio then
 * records the operator's request on the card, and the Owner confirms it here
 * with one click: an archive override carrying the operator's reason.
 */
@Component({
  selector: 'app-archive-request-notice',
  standalone: true,
  imports: [StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './archive-request-notice.component.html',
  styleUrl: './archive-request-notice.component.scss',
})
export class ArchiveRequestNoticeComponent {
  readonly job = input.required<TaskInfo>();

  readonly request = computed(() => {
    const job = this.job();
    return job.state === TaskState.Completed ? job.archiveRequest ?? null : null;
  });
  readonly busy = signal(false);
  readonly error = signal<string | null>(null);

  private readonly tasks = inject(TaskService);
  private readonly notifications = inject(NotificationService);

  confirm(): void {
    const request = this.request();
    if (!request || this.busy()) return;
    const job = this.job();
    this.busy.set(true);
    this.error.set(null);
    const reason = `Owner confirmed the archive request of ${request.requestedBy}: ${request.reason}`;
    this.tasks.archiveWithOverride(job.id, reason, job.watchPath ?? undefined).subscribe({
      next: () => {
        this.busy.set(false);
        this.notifications.success(`${job.key ?? job.id} was archived.`);
      },
      error: (err: { error?: { error?: unknown; message?: unknown } }) => {
        this.busy.set(false);
        const message = err?.error?.message ?? err?.error?.error;
        this.error.set(typeof message === 'string' && message.trim() ? message : 'The archive could not be confirmed.');
      },
    });
  }
}
