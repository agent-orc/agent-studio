import { HttpClient, HttpParams } from '@angular/common/http';
import { rxResource } from '@angular/core/rxjs-interop';
import { ChangeDetectionStrategy, Component, computed, inject, input, output, signal } from '@angular/core';
import { DialogComponent } from '@studio/ui/components/dialog/dialog.component';
import { NotificationService } from '@studio/ui/services/notification.service';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { catchError, map, of, type Observable } from 'rxjs';
import { TaskState } from '../../../../models/task.model';
import { BatchGateService } from '../../../../services/batch-gate.service';
import { TaskService } from '../../../../services/task.service';
import { serverErrorMessage } from '../../../../utils/server-error-message';
import type { RoundAction, WaitingRow } from '../decision-waiting';

type RoundResult = { message: string } | { error: string };

const EFFECTS: Record<RoundAction, string> = {
  continue: 'Send instructions for the next round on this card.',
  requeue: 'Move this card to Ready so the runner can pick it up again.',
  integration: 'Retry integration of the existing delivery.',
  rebase: 'Queue an integration recovery round for the existing delivery.',
  gate: 'Request another gate attempt for the existing delivery.',
  review: 'Queue another review of the existing delivery.',
};

@Component({
  selector: 'app-decision-round',
  imports: [DialogComponent, PendingButtonDirective],
  templateUrl: './decision-round.html',
  styleUrl: './decision-round.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DecisionRoundComponent {
  readonly row = input.required<WaitingRow>();
  readonly current = input.required<boolean>();
  readonly dismissed = output<void>();
  readonly settled = output<void>();
  protected readonly note = signal('');
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly continuing = computed(() => this.row().action === 'continue');
  protected readonly effect = computed(() => EFFECTS[this.row().action!]);

  private readonly tasks = inject(TaskService);
  private readonly batchGate = inject(BatchGateService);
  private readonly http = inject(HttpClient);
  private readonly notifications = inject(NotificationService);

  protected readonly base = rxResource({
    params: () => this.continuing() ? this.row().task : undefined,
    stream: ({ params }) => this.tasks.getContinueRoundBase(params.id, params.watchPath),
  });

  cancel(): void {
    if (!this.busy()) this.dismissed.emit();
  }

  submit(): void {
    const { task, action } = this.row();
    const note = this.note().trim();
    if (!task || !action || !this.current() || this.busy() || (this.continuing() && !note)) return;
    this.busy.set(true);
    this.error.set(null);
    this.run(task, action, note).pipe(
      catchError((error: unknown) => of({ error: serverErrorMessage(error, 'The request could not be completed.') })),
    ).subscribe(result => {
      this.busy.set(false);
      if ('error' in result) {
        this.error.set(result.error);
        return;
      }
      this.notifications.success(result.message);
      this.settled.emit();
      this.dismissed.emit();
    });
  }

  private run(task: NonNullable<WaitingRow['task']>, action: RoundAction, note: string): Observable<RoundResult> {
    const { id, watchPath } = task;
    switch (action) {
      case 'continue':
        return this.tasks.continueJob(id, note, watchPath, undefined, undefined, undefined, 'steer').pipe(
          map(result => ({ message: result.status === 'saved' ? 'Instructions saved. Move the card to Ready to run them.'
            : result.status === 'started' ? 'Round started.' : 'Round queued.' })),
        );
      case 'integration':
        return this.tasks.retryIntegration(id, watchPath).pipe(map(result => result.status === 'failed'
          ? { error: result.reason || 'Integration still needs attention.' }
          : { message: result.status === 'integrated' ? 'Delivery integrated.' : 'Integration retry queued.' }));
      case 'rebase':
        return this.tasks.queueIntegrationRecovery(id, watchPath).pipe(map(() => ({ message: 'Integration recovery queued.' })));
      case 'gate':
        return this.batchGate.retryInfrastructureGate(task.projectName, task.key ?? id).pipe(
          map(() => ({ message: 'Gate retry requested.' })),
        );
      case 'review':
        return this.http.post(`/api/tasks/${encodeURIComponent(id)}/review/retry`, null,
          { params: new HttpParams().set('watchPath', watchPath) }).pipe(
          map(() => ({ message: 'A new review of the same delivery is queued.' })),
        );
      case 'requeue':
        return this.tasks.moveJob(id, TaskState.Ready, watchPath, undefined, 'Retry from Decisions',
          false, 'revoke', false, undefined, TaskState.Escalated).pipe(
          map(() => ({ message: 'Card moved to Ready.' })),
        );
    }
  }
}
