import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { TooltipDirective } from 'coding-agent-chat/shared';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { TaskState, type CliType, type TaskInfo, type WatchPathEntry } from '../../../../models/task.model';
import type { CliModelInfo } from '../../../../features/cli';
import { CliModelSelectorComponent } from '../../../../components/cli-model-selector';
import { cliTypeLabel } from '../../../../services/format.util';
import { CardPinModeComponent } from '../prompt-pane/overview-pane/card-pin-mode/card-pin-mode.component';

/**
 * The collapsible deck of the Increment 3 task detail (AGT-5021): the card's
 * project, its agent (CLI, model and thinking level, committed together), the
 * pin mode, and where it runs (worktree and branch). The bar keeps the full
 * CLI log and Open in VS Code one click away while the deck is closed.
 *
 * Presentational: the task detail owns the drafts and the writes; the deck
 * renders them and reports intent.
 */
@Component({
  selector: 'app-command-deck',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [FormsModule, TooltipDirective, DisclosureMarkerComponent, CliModelSelectorComponent, CardPinModeComponent],
  templateUrl: './command-deck.component.html',
  styleUrls: ['./command-deck.component.scss'],
})
export class CommandDeckComponent {
  readonly job = input.required<TaskInfo>();
  readonly watchPaths = input<WatchPathEntry[]>([]);
  readonly cliTypeDraft = input.required<CliType>();
  readonly modelDraft = input.required<string>();
  readonly thinkingLevelDraft = input<string | null>(null);
  readonly availableModels = input<readonly CliModelInfo[]>([]);
  readonly isRunning = input(false);
  readonly open = input(false);

  readonly toggleOpen = output<void>();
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

  /** The closed deck names the agent in one line. */
  readonly summary = computed(() => {
    const model = this.modelDraft() || 'CLI default model';
    const level = this.thinkingLevelDraft();
    return `${cliTypeLabel(this.cliTypeDraft())} · ${model}${level ? ' · ' + level : ''}`;
  });

  cliTypeLabel(type: CliType): string {
    return cliTypeLabel(type);
  }
}
