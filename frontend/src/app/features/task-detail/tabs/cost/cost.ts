import { ChangeDetectionStrategy, Component, computed, input, signal, viewChild } from '@angular/core';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import type { TaskDetailComponent } from '../../task-detail';
import type { CardCost } from '../../../../domain/tokens/card-cost.model';
import { TaskState } from '../../../../models/task.model';
import { AgentSettingsComponent } from '../../components/agent-settings/agent-settings.component';
import { CardCostCompareComponent } from '../../components/card-insights/card-cost-compare/card-cost-compare';
import { CardCostPanelComponent } from '../../components/card-insights/card-cost-panel/card-cost-panel';
import { CardCostRecordsComponent } from '../../components/card-insights/card-cost-records/card-cost-records';
import { CardModelPanelComponent } from '../../components/card-insights/card-model-panel/card-model-panel';
import { OverviewPaneComponent } from '../../components/prompt-pane/overview-pane/overview-pane.component';
import { cardRead } from '../../services/card-read';

/** What the card cost, how that compares, the records behind it and the model of the next attempt. */
@Component({
  selector: 'app-task-cost-tab',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    AgentSettingsComponent, CardCostCompareComponent, CardCostPanelComponent, CardCostRecordsComponent, CardModelPanelComponent,
    DisclosureMarkerComponent, OverviewPaneComponent,
  ],
  templateUrl: './cost.html',
  styleUrl: './cost.scss',
})
export class TaskCostTabComponent {
  readonly card = input.required<TaskDetailComponent>();

  readonly costs = cardRead<CardCost, CardCost>(
    () => this.card().detail().info, (project, card) => `/api/projects/${project}/token-usage/analysis/cards/${card}/cost`, answer => answer);
  readonly modelName = computed(() => {
    const id = this.card().modelDraft();
    return this.card().availableModels().find(model => model.id === id)?.label ?? id;
  });
  readonly moreOpen = signal(false);
  /** The same rule as the model entry of the page menu. */
  readonly modelFixed = computed(() => {
    const state = this.card().detail().info.state;
    return this.card().mutationsBlocked() || state === TaskState.Completed || state === TaskState.Archive;
  });
  /** The selector that Change model opens, here and in the page menu. */
  readonly agent = viewChild.required(AgentSettingsComponent);
}
