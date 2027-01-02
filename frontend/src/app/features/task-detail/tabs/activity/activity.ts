import { NgTemplateOutlet } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, inject, input, linkedSignal } from '@angular/core';
import type { TaskDetailComponent } from '../../task-detail';
import type { CardPhaseTimes } from '../../../../domain/tasks/card-phase-times.model';
import type { CliOutputLine } from '../../../../models/task.model';
import { TaskService } from '../../../../services/task.service';
import type { RunRecord } from '../../../run-timeline';
import { CardAttemptsPanelComponent } from '../../components/card-insights/card-attempts-panel/card-attempts-panel';
import { CardEventsPanelComponent } from '../../components/card-insights/card-events-panel/card-events-panel';
import { CardTimePanelComponent } from '../../components/card-insights/card-time-panel/card-time-panel';
import { LogOverlayComponent } from '../../components/log-overlay/log-overlay.component';
import { ProtocolPaneComponent } from '../../components/protocol-pane/protocol-pane/protocol-pane.component';
import { cardRead } from '../../services/card-read';
import { TaskPromptSectionComponent } from '../prompt/prompt';

/** Where the time of the card went, its attempts and its history; the live log leads while a run is active. */
@Component({
  selector: 'app-task-activity-tab',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    NgTemplateOutlet, CardAttemptsPanelComponent, CardEventsPanelComponent, CardTimePanelComponent, LogOverlayComponent,
    ProtocolPaneComponent, TaskPromptSectionComponent,
  ],
  templateUrl: './activity.html',
  styleUrl: './activity.scss',
})
export class TaskActivityTabComponent {
  private readonly tasks = inject(TaskService);
  readonly card = input.required<TaskDetailComponent>();

  readonly phaseTimes = cardRead<{ phases?: CardPhaseTimes | null }, CardPhaseTimes>(
    () => this.card().detail().info, (project, card) => `/api/projects/${project}/cycle-time/tasks/${card}`, answer => answer.phases ?? null);

  /** The attempt whose log is open; another card closes it. */
  readonly openedRun = linkedSignal<string, RunRecord | null>({
    source: () => this.card().detail().info.id, computation: () => null,
  });
  /** The whole log, read only for an attempt that began before the lines this page keeps. */
  private readonly wholeLog = linkedSignal<RunRecord | null, CliOutputLine[] | null>({ source: this.openedRun, computation: () => null });
  readonly runLines = computed(() => {
    const run = this.openedRun();
    if (run?.lineStart == null) return [];
    const whole = this.wholeLog();
    const before = whole ? 0 : this.card().trimmedOutputLines();
    if (run.lineStart <= before) return [];
    return (whole ?? this.card().cliOutput()).slice(run.lineStart - 1 - before, run.lineEnd == null ? undefined : run.lineEnd - before);
  });

  openLog(run: RunRecord): void {
    this.openedRun.set(run);
    if (run.lineStart == null || run.lineStart > this.card().trimmedOutputLines()) return;
    const { id, watchPath } = this.card().detail().info;
    this.tasks.getJobOutput(id, watchPath).subscribe({
      next: lines => { if (this.openedRun() === run) this.wholeLog.set(lines); },
      // The overlay then says that no lines are there.
      error: () => undefined,
    });
  }
}
