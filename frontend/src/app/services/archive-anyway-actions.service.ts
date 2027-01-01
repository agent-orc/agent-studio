import { Injectable, inject } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { firstValueFrom } from 'rxjs';
import type { ErrorDialogRefusal } from '@studio/ui/models/error-dialog.model';
import { NotificationService } from '@studio/ui/services/notification.service';
import { TaskState, type TaskInfo } from '../models/task.model';
import { describeMoveRefusal, type LaneMoveRefusal } from '../models/lane-move-guard';
import { TaskService } from './task.service';
import { DELETE_REASON_MIN_LENGTH } from './task-delete-confirm.util';

/** AGT-5128: the plain answer to a 403 from `OverridePermissionRefusal`. */
const ARCHIVE_OVERRIDE_FORBIDDEN = 'Only the Owner or an Admin can archive a card with undelivered work.';

/**
 * AGT-5128: "Archive anyway" in the move-refused dialog. A started card whose
 * delivery is not integrated is archived through the existing archive override
 * (`TaskService.archiveWithOverride`), with a written reason of at least the
 * server minimum (`CompletionContractPolicy.IsUsableReason`). The server keeps
 * the permission check; the action is shown to everyone and a refusal reads
 * in plain words inside the dialog.
 */
@Injectable({ providedIn: 'root' })
export class ArchiveAnywayActions {
  private readonly tasks = inject(TaskService);
  private readonly notifications = inject(NotificationService);

  /** The dialog refusal, carrying the override when the lane guard offers it. */
  dialogRefusal(job: TaskInfo, refusal: LaneMoveRefusal | null): ErrorDialogRefusal | null {
    if (!refusal) return null;
    const { archiveAnyway, ...wording } = refusal;
    if (!archiveAnyway) return wording;
    return {
      ...wording,
      override: {
        actionLabel: 'Archive anyway',
        reasonPrompt: 'Why archive this card without integrating its work? The reason is recorded on the card.',
        submitLabel: 'Archive card',
        minReasonLength: DELETE_REASON_MIN_LENGTH,
        submit: (reason) => this.archive(job, reason),
      },
    };
  }

  /** Resolves null once archived, or one plain sentence explaining the refusal. */
  async archive(job: TaskInfo, reason: string): Promise<string | null> {
    const text = reason.trim();
    if (text.length < DELETE_REASON_MIN_LENGTH)
      return `Write a reason of at least ${DELETE_REASON_MIN_LENGTH} characters.`;
    try {
      await firstValueFrom(this.tasks.archiveWithOverride(job.id, text, job.watchPath ?? undefined));
    } catch (err) {
      return archiveFailure(err, job);
    }
    this.notifications.success(`${job.key || job.displayKey || job.id} was archived.`);
    this.tasks.refresh(true);
    return null;
  }
}

function archiveFailure(err: unknown, job: TaskInfo): string {
  if (!(err instanceof HttpErrorResponse)) return 'The card could not be archived. Try again.';
  if (err.status === 403) return ARCHIVE_OVERRIDE_FORBIDDEN;
  if (err.status === 400) return `Write a reason of at least ${DELETE_REASON_MIN_LENGTH} characters on one line.`;
  const refusal = describeMoveRefusal(err, job, TaskState.Archive);
  if (refusal && !refusal.archiveAnyway) return `${refusal.sentence} ${refusal.nextAction}`;
  return err.status === 0
    ? 'Studio could not reach the server. Try again when it is back.'
    : 'The card could not be archived. Refresh the board and try again.';
}
