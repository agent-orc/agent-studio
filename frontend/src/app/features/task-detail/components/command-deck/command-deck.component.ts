import { ChangeDetectionStrategy, Component, computed, input, output, viewChild } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { TooltipDirective } from 'coding-agent-chat/shared';
import { TaskState, type CliType, type TaskInfo, type WatchPathEntry } from '../../../../models/task.model';
import type { CliModelInfo } from '../../../../features/cli';
import { CliModelSelectorComponent } from '../../../../components/cli-model-selector';
import { cliTypeLabel } from '../../../../services/format.util';
import { CardPinModeComponent } from '../prompt-pane/overview-pane/card-pin-mode/card-pin-mode.component';

/** Agent, project and worktree settings on Related. The card owns the drafts and writes. */
@Component({
  selector: 'app-command-deck',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [FormsModule, TooltipDirective, CliModelSelectorComponent, CardPinModeComponent],
  templateUrl: './command-deck.component.html',
  styleUrls: ['./command-deck.component.scss'],
})
export class CommandDeckComponent {
  readonly selector = viewChild.required(CliModelSelectorComponent);
  readonly job = input.required<TaskInfo>();
  readonly watchPaths = input<WatchPathEntry[]>([]);
  readonly cliTypeDraft = input.required<CliType>();
  readonly modelDraft = input.required<string>();
  readonly thinkingLevelDraft = input<string | null>(null);
  readonly availableModels = input<readonly CliModelInfo[]>([]);
  readonly isRunning = input(false);

  readonly projectChange = output<string>();
  readonly agentConfigCommit = output<{ cliType: CliType; model: string; thinkingLevel: string | null }>();
  readonly pinSaved = output<void>();
  readonly openLog = output<void>();
  readonly openInVsCode = output<void>();

  /** A delivered card keeps the agent that delivered it. */
  readonly readOnly = computed(() =>
    this.job().state === TaskState.Completed || this.job().state === TaskState.Archive);

  readonly worktree = computed(() => this.job().executionLocation?.worktreePath ?? null);
  readonly branch = computed(() => this.job().executionLocation?.branch || this.job().gitContext?.branch || null);


  cliTypeLabel(type: CliType): string {
    return cliTypeLabel(type);
  }
}
