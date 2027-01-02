import { NgTemplateOutlet } from '@angular/common';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, effect, inject, input, linkedSignal, untracked } from '@angular/core';
import type { Subscription } from 'rxjs';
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
  /** The opened attempt as the last poll knows it; its end is set when the run stops. */
  readonly shownRun = computed(() => {
    const opened = this.openedRun();
    return this.card().runTimelinePoll.runs().find(run => run.index === opened?.index) ?? opened;
  });
  /** The whole log, read only while the lines this page keeps begin after the opened attempt. */
  private readonly wholeLog = linkedSignal<RunRecord | null, CliOutputLine[] | null>({ source: this.openedRun, computation: () => null });
  /** The kept lines continue the whole log; a gap or a log that started over breaks that. */
  private readonly continues = computed(() => {
    const kept = this.card().cliOutput();
    return kept.length === 0 || this.wholeLog()?.[this.card().trimmedOutputLines()]?.text === kept[0].text;
  });
  private readonly needsWholeLog = computed(() => {
    const start = this.shownRun()?.lineStart;
    if (start == null) return false;
    return this.wholeLog() ? !this.continues() : start <= this.card().trimmedOutputLines();
  });
  readonly runLines = computed(() => {
    const run = this.shownRun();
    if (run?.lineStart == null) return [];
    const kept = this.card().cliOutput();
    const trimmed = this.card().trimmedOutputLines();
    const whole = this.wholeLog();
    const before = whole ? 0 : trimmed;
    const lines = !whole ? kept : this.continues() ? [...whole, ...kept.slice(Math.max(0, whole.length - trimmed))] : whole;
    return lines.slice(Math.max(0, run.lineStart - 1 - before), run.lineEnd == null ? undefined : Math.max(0, run.lineEnd - before));
  });

  constructor() {
    let read: Subscription | null = null;
    let readFor: RunRecord | null = null;
    effect(() => {
      const run = this.openedRun();
      const needed = this.needsWholeLog();
      // A growing log asks again after a failed read.
      this.card().cliOutput();
      untracked(() => {
        if (run !== readFor) read?.unsubscribe();
        readFor = run;
        if (!needed || (read && !read.closed)) return;
        const { id, watchPath } = this.card().detail().info;
        read = this.tasks.getJobOutput(id, watchPath).subscribe({
          next: lines => this.wholeLog.set(lines),
          // The overlay keeps the lines it has.
          error: () => undefined,
        });
      });
    });
    inject(DestroyRef).onDestroy(() => read?.unsubscribe());
  }
}
