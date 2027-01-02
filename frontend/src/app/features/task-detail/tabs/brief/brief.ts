import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { Subscription, timer } from 'rxjs';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { SegmentedControlComponent, type SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { subTabsOfPane } from '../../../../core/navigation/task-detail-pane';
import type { ShortBriefResponse } from '../../../../models/short-brief';
import { TaskService } from '../../../../services/task.service';
import type { TaskDetailComponent } from '../../task-detail';
import { BriefCheckPanelComponent, briefCheckMeta, describeBriefCheck } from '../../components/brief-check-panel/brief-check-panel.component';
import { BriefSectionsComponent } from '../../components/brief-sections/brief-sections.component';
import { authoredBrief, countWords } from '../../components/brief-sections/brief-text';
import { OlderBriefOfferComponent } from '../../components/older-brief-offer/older-brief-offer.component';
import { ShortBriefComponent } from '../../components/short-brief/short-brief.component';
import { LayoutPanesService } from '../../services/layout-panes.service';
import { TaskPromptSectionComponent } from '../prompt/prompt';

type BriefForm = 'short' | 'full';

const NONE: ShortBriefResponse = { brief: null, changed: false, waiting: false, canRequest: false, gaveUp: false };
/** A requested short brief takes one model call; a changed brief waits for the next round of the worker. */
const WAITING_MS = 5_000;
const CHANGED_MS = 15_000;

/** The Brief tab. It always opens in Short; without a short brief it shows the full text. */
@Component({
  selector: 'app-task-brief-tab',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [OlderBriefOfferComponent, BriefCheckPanelComponent, TaskPromptSectionComponent, ShortBriefComponent,
    BriefSectionsComponent, SegmentedControlComponent, StatusIndicatorComponent, LoadingSurfaceComponent],
  templateUrl: './brief.html',
  styleUrl: './brief.scss',
})
export class TaskBriefTabComponent {
  private readonly tasks = inject(TaskService);
  private readonly layout = inject(LayoutPanesService);
  readonly card = input.required<TaskDetailComponent>();

  protected readonly task = computed(() => this.card().detail().info);
  protected readonly markdown = computed(() => authoredBrief(this.card().detail().promptMarkdown ?? ''));
  /** Orders of people after the start. Steering by the platform stays in the record under Prompt. */
  protected readonly orders = computed(() => this.card().refinements().filter(entry => entry.source !== 'orchestrator-history'));
  private readonly answer = signal<ShortBriefResponse | null>(null);
  protected readonly chosen = signal<BriefForm>('short');
  protected readonly brief = computed(() => this.answer()?.brief ?? null);
  protected readonly shown = computed<BriefForm | 'loading'>(() => {
    if (this.chosen() === 'full') return 'full';
    if (this.answer() === null) return 'loading';
    return this.brief() ? 'short' : 'full';
  });
  protected readonly forms = computed<SegmentedOption<BriefForm>[]>(() => [
    ...(this.brief() ? [{ value: 'short' as const, label: 'Short', testid: 'brief-form-short' }] : []),
    { value: 'full', label: `Full ${countWords(this.markdown()).toLocaleString('en-US')} words`, testid: 'brief-form-full' },
  ]);
  protected readonly note = computed(() => {
    const answer = this.answer();
    if (!answer || answer.brief) return null;
    if (answer.changed) return answer.gaveUp
      ? 'The brief changed. A short version could not be written.' : 'The brief changed. The short version follows.';
    return answer.waiting ? 'The short version is being written.' : null;
  });
  /** The answers of the last review; null until the team read has them. */
  protected readonly conditions = computed(() => this.card().team.value()?.conditions.items ?? null);
  protected readonly check = computed(() => {
    const record = this.task().briefCheck;
    const state = record ? describeBriefCheck(record) : null;
    return state && { ...state, detail: briefCheckMeta(record) };
  });

  private readonly source = computed(() => ({ task: this.task(), markdown: this.markdown() }), {
    equal: (a, b) => a.task.id === b.task.id && a.task.watchPath === b.task.watchPath
      && a.task.state === b.task.state && a.markdown === b.markdown,
  });

  constructor() {
    let opened: string | null = null;
    effect(onCleanup => {
      const { task } = this.source();
      if (opened !== task.taskKey) {
        opened = task.taskKey;
        this.answer.set(null);
        this.chosen.set('short');
      }
      const reads = new Subscription();
      onCleanup(() => reads.unsubscribe());
      untracked(() => this.read(reads, false));
    });
    // A link to a document or to the prompt record leads below the full text.
    effect(() => {
      const tabs = subTabsOfPane('brief');
      const requested = this.layout.requestedPromptTab();
      const routed = this.card().routeDetailTab();
      if (requested && tabs.includes(requested) || routed && routed !== tabs[0] && tabs.includes(routed)) this.chosen.set('full');
    });
  }

  private read(reads: Subscription, request: boolean): void {
    const { task } = this.source();
    reads.add((request ? this.tasks.requestShortBrief(task) : this.tasks.getShortBrief(task)).subscribe({
      next: answer => {
        const first = this.answer() === null;
        this.answer.set(answer);
        // Who already reads the full text keeps it when the short brief arrives.
        if (first && !answer.brief) this.chosen.set('full');
        if (answer.canRequest && !request) this.read(reads, true);
        else this.readAgain(reads, answer);
      },
      // The full text does not depend on this answer. One failed read does not end the wait.
      error: () => {
        const answer = this.answer() ?? NONE;
        this.answer.set(answer);
        this.readAgain(reads, answer);
      },
    }));
  }

  private readAgain(reads: Subscription, answer: ShortBriefResponse): void {
    if (answer.brief || !answer.waiting && (!answer.changed || answer.gaveUp)) return;
    reads.add(timer(answer.waiting ? WAITING_MS : CHANGED_MS).subscribe(() => this.read(reads, false)));
  }
}
