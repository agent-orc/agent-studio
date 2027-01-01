import { Injectable, inject } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { TaskState, type TaskInfo } from '../../../models/task.model';
import { TaskService } from '../../../services/task.service';
import { ErrorDialogService } from '../../../services/error-dialog.service';
import { NotificationService } from '@studio/ui/services/notification.service';
import { ConfirmDialogService } from '@studio/ui/services/confirm-dialog.service';
import type { MenuItem, MenuRow } from '@studio/ui/components/menu/index';
import type { TriageButton } from './triage-actions.model';

/** Studio's reason bar for the mark; the server accepts one line of up to 500 characters. */
const EXCLUSIVE_REASON_MIN_LENGTH = 8;

/** Menu ids of the two task detail actions. */
export const EXCLUSIVE_ON_ACTION = 'exclusive-on';
export const EXCLUSIVE_OFF_ACTION = 'exclusive-off';

/**
 * Which exclusive action the task detail offers: clear a mark the card
 * carries, or set one on an open card that writes files. Planning and
 * research cards never hold their project, so they offer none.
 */
export function exclusiveAction(info: TaskInfo): 'on' | 'off' | null {
  if (info.exclusive) return 'off';
  if (info.state === TaskState.Completed || info.state === TaskState.Archive) return null;
  return info.mode === 'planning' || info.mode === 'research' ? null : 'on';
}

/**
 * The overflow menu entries for the card's exclusive action: a separator when
 * other rows come first, then the row. Empty when the card offers none.
 */
export function exclusiveMenuItems(info: TaskInfo, disabled: boolean, afterOtherRows: boolean): MenuItem[] {
  const row = exclusiveMenuRow(info, disabled);
  return !row ? [] : afterOtherRows ? [{ kind: 'separator' }, row] : [row];
}

/** The overflow menu row for the card's exclusive action, or null when it offers none. */
export function exclusiveMenuRow(info: TaskInfo, disabled: boolean): MenuRow | null {
  switch (exclusiveAction(info)) {
    case 'on':
      return { kind: 'row', id: EXCLUSIVE_ON_ACTION, label: 'Run alone in project', disabled,
        tooltip: 'No other card of the project starts while this card runs. Asks for a reason.' };
    case 'off':
      return { kind: 'row', id: EXCLUSIVE_OFF_ACTION, label: 'Allow parallel runs', hint: 'Runs alone', disabled,
        tooltip: `Runs alone: ${info.exclusive?.reason ?? ''}` };
    default:
      return null;
  }
}

/** The triage button behind a clicked exclusive menu row, or null for any other row. */
export function exclusiveTriageButton(id: string): TriageButton | null {
  if (id !== EXCLUSIVE_ON_ACTION && id !== EXCLUSIVE_OFF_ACTION) return null;
  const on = id === EXCLUSIVE_ON_ACTION;
  return { id, label: on ? 'Run alone in project' : 'Allow parallel runs', variant: 'secondary', intent: { kind: 'exclusive', on } };
}

/**
 * AGT-5029: the task detail actions "Run alone in project" (asks for a
 * reason) and "Allow parallel runs". Both write `PUT /api/tasks/{id}/exclusive`;
 * the server records the actor, the time and a timeline row.
 */
@Injectable({ providedIn: 'root' })
export class ExclusiveMarkActions {
  private readonly tasks = inject(TaskService);
  private readonly confirmDialog = inject(ConfirmDialogService);
  private readonly errorDialog = inject(ErrorDialogService);
  private readonly notifications = inject(NotificationService);

  /** Sets (`on`) or clears the mark. Resolves true when the card changed. */
  async apply(info: TaskInfo, on: boolean): Promise<boolean> {
    const label = info.key ?? info.id;
    let reason: string | null = null;
    if (on) {
      reason = await this.confirmDialog.confirmWithReason({
        title: 'Run alone in project?',
        message: `While ${label} runs, no other card of ${info.projectName} starts, and ${label} starts only when no other card of the project runs.`,
        detail: info.title || label,
        confirmLabel: 'Run alone',
        cancelLabel: 'Cancel',
        kind: 'primary',
        requireReason: {
          prompt: 'Why must this card run alone? The reason is shown on the card and recorded in its timeline.',
          minLength: EXCLUSIVE_REASON_MIN_LENGTH,
        },
      });
      if (reason === null) return false;
      // The server stores one line.
      reason = reason.replace(/\s*[\r\n]+\s*/g, ' ');
    }
    try {
      const answer = await firstValueFrom(this.tasks.setExclusive(info.id, on, reason, info.watchPath));
      this.notifications.info(on
        ? `${label} runs alone in ${info.projectName}.`
        : answer.changed ? `${label} may run beside other cards again.` : `${label} was not marked to run alone.`);
      return answer.changed;
    } catch (err) {
      this.errorDialog.show(err, {
        title: on ? 'Could not mark the card to run alone' : 'Could not allow parallel runs',
        fallbackMessage: 'The exclusive mark was not changed.',
        source: `Task ${info.id}`,
      });
      return false;
    }
  }
}
