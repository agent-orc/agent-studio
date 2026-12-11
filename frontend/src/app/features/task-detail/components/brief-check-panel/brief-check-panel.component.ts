import { ChangeDetectionStrategy, Component, computed, inject, input, output, signal } from '@angular/core';
import { isTerminalTaskState, TaskState, type BriefCheckRecord, type TaskInfo } from '../../../../models/task.model';
import { AuthService } from '../../../../services/auth.service';
import { TaskService } from '../../../../services/task.service';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';

type BriefCheckAction = 'run-anyway' | 'disagree' | 'skip';

interface BriefCheckView {
  tone: StatusTone;
  label: string;
  text: string;
}

const REASONS: Readonly<Record<string, string>> = {
  'model-error': 'the model call failed',
  'unparseable-verdict': 'the model answer could not be read',
  timeout: 'the check took longer than five minutes',
  interrupted: 'the host restarted during the check',
  'not-started': 'the check did not start in time',
};

/**
 * AGT-4727: the brief check of a card. Shows the verdict and its findings,
 * and offers "Run anyway" for open findings and "Skip check" while the check
 * holds or blocks the card. The server records the actor of both actions.
 */
@Component({
  selector: 'app-brief-check-panel',
  standalone: true,
  imports: [PendingButtonDirective, StatusIndicatorComponent],
  templateUrl: './brief-check-panel.component.html',
  styleUrl: './brief-check-panel.component.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class BriefCheckPanelComponent {
  private readonly tasks = inject(TaskService);
  private readonly auth = inject(AuthService);
  readonly task = input.required<TaskInfo>();
  readonly saved = output<void>();
  readonly failed = output<unknown>();
  readonly pending = signal<BriefCheckAction | null>(null);
  readonly reason = signal('');

  readonly record = computed<BriefCheckRecord | null>(() => this.task().briefCheck ?? null);
  readonly findings = computed(() => this.record()?.findings ?? []);
  readonly view = computed<BriefCheckView | null>(() => {
    const record = this.record();
    return record ? describe(record, this.findings().length) : null;
  });
  readonly canRunAnyway = computed(() => this.record()?.status === 'findings'
    && (this.task().state === TaskState.Preparation || this.task().state === TaskState.Ready));
  readonly canDisagree = computed(() => this.canRunAnyway() && this.auth.status()?.user?.role === 'owner'
    && this.findings().some(finding => !!finding.teamMemberInstanceId));
  readonly canSkip = computed(() => {
    const status = this.record()?.status;
    return (status === 'pending' || status === 'running' || status === 'findings')
      && !isTerminalTaskState(this.task().state);
  });
  readonly meta = computed(() => {
    const record = this.record();
    if (!record?.model || !record.checkedAt) return null;
    const cost = typeof record.costUsd === 'number' ? `$${record.costUsd.toFixed(4)}` : 'cost unknown';
    const level = record.thinkingLevel ? ` (${record.thinkingLevel})` : '';
    return `${record.model}${level} · ${cost} · guide ${record.guideVersion ?? 'unknown'}`;
  });

  act(action: BriefCheckAction): void {
    if (this.pending() !== null) return;
    const task = this.task();
    const reason = this.reason().trim();
    if (action === 'disagree' && (!this.canDisagree() || !reason)) return;
    this.pending.set(action);
    const request = action === 'run-anyway'
      ? this.tasks.runDespiteBriefCheck(task.id, reason, task.watchPath)
      : action === 'disagree'
        ? this.tasks.disagreeWithCardSteward(task.id, reason, task.watchPath)
        : this.tasks.skipBriefCheck(task.id, reason, task.watchPath);
    request.subscribe({
      next: () => {
        this.pending.set(null);
        this.reason.set('');
        this.saved.emit();
      },
      error: (error) => {
        this.pending.set(null);
        this.failed.emit(error);
      },
    });
  }

  onReason(event: Event): void {
    this.reason.set((event.target as HTMLInputElement).value);
  }
}

function describe(record: BriefCheckRecord, findings: number): BriefCheckView | null {
  const actor = record.actor ?? 'An operator';
  const because = record.actorReason ? ` Reason: ${record.actorReason}` : '';
  switch (record.status) {
    case 'pending':
    case 'running':
      return {
        tone: 'running',
        label: 'Brief check',
        text: 'The brief check reads the summary and the brief before the run. '
          + 'The card runs anyway if the check fails or takes longer than five minutes.',
      };
    case 'findings':
      return {
        tone: 'warning',
        label: `Brief check: ${findings} finding${findings === 1 ? '' : 's'}`,
        text: 'Revise the brief and move the card to Ready again, or run it anyway.',
      };
    case 'pass':
      return { tone: 'success', label: 'Brief check passed', text: '' };
    case 'unavailable':
      return {
        tone: 'neutral',
        label: 'Brief check unavailable',
        text: `The card runs without a verdict: ${REASONS[record.reason ?? ''] ?? record.reason ?? 'unknown reason'}.`,
      };
    case 'released':
      if (record.actorAction === 'disagree') {
        return { tone: 'info', label: 'Disagreement recorded', text: `The owner released the card and saved a lesson.${because}` };
      }
      return {
        tone: 'info',
        label: 'Run anyway',
        text: `${actor} released the card despite the brief check findings.${because}`,
      };
    case 'skipped':
      return { tone: 'neutral', label: 'Brief check skipped', text: `${actor} skipped the check for this card.${because}` };
    default:
      return null;
  }
}
