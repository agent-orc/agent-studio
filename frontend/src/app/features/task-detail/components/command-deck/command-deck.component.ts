import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { TooltipDirective } from 'coding-agent-chat/shared';
import { TaskState, type TaskInfo, type WatchPathEntry } from '../../../../models/task.model';
import { CardPinModeComponent } from '../prompt-pane/overview-pane/card-pin-mode/card-pin-mode.component';

/** Project, pin and worktree settings on Related; the model and thinking level are on Cost. The card owns the drafts and writes. */
@Component({
  selector: 'app-command-deck',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [FormsModule, TooltipDirective, CardPinModeComponent],
  templateUrl: './command-deck.component.html',
  styleUrls: ['./command-deck.component.scss'],
})
export class CommandDeckComponent {
  readonly job = input.required<TaskInfo>();
  readonly watchPaths = input<WatchPathEntry[]>([]);
  readonly modelDraft = input.required<string>();
  readonly isRunning = input(false);

  readonly projectChange = output<string>();
  readonly pinSaved = output<void>();
  readonly openLog = output<void>();
  readonly openInVsCode = output<void>();

  /** A delivered card keeps the agent that delivered it. */
  readonly readOnly = computed(() =>
    this.job().state === TaskState.Completed || this.job().state === TaskState.Archive);

  readonly worktree = computed(() => this.job().executionLocation?.worktreePath ?? null);
  readonly branch = computed(() => this.job().executionLocation?.branch || this.job().gitContext?.branch || null);
}
