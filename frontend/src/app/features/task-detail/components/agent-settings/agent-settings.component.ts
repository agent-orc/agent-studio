import { ChangeDetectionStrategy, Component, computed, input, output, viewChild } from '@angular/core';
import { CliModelSelectorComponent } from '../../../../components/cli-model-selector';
import { TaskState, type CliType, type TaskInfo } from '../../../../models/task.model';
import { cliTypeLabel } from '../../../../services/format.util';

/** Model and thinking level of the card, on Cost. The card owns the drafts and the write. */
@Component({
  selector: 'app-agent-settings',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [CliModelSelectorComponent],
  templateUrl: './agent-settings.component.html',
  styleUrl: './agent-settings.component.scss',
})
export class AgentSettingsComponent {
  readonly selector = viewChild.required(CliModelSelectorComponent);
  readonly job = input.required<TaskInfo>();
  readonly cliTypeDraft = input.required<CliType>();
  readonly modelDraft = input.required<string>();
  readonly thinkingLevelDraft = input<string | null>(null);
  readonly availableModels = input<ReturnType<CliModelSelectorComponent['availableModels']>>([]);
  readonly isRunning = input(false);

  readonly agentConfigCommit = output<{ cliType: CliType; model: string; thinkingLevel: string | null }>();

  /** A delivered card keeps the agent that delivered it. */
  readonly readOnly = computed(() =>
    this.job().state === TaskState.Completed || this.job().state === TaskState.Archive);
  readonly cliLabel = computed(() => cliTypeLabel(this.cliTypeDraft()));
}
