import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, input, output, signal } from '@angular/core';
import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import type { TaskInfo } from '../../../../../models/task.model';
import { copyTextToClipboard } from '../../../../../services/clipboard.util';
import { copyFeedback, type CopyState } from '../../../../../services/copy-feedback.util';
import { IconComponent } from '../../../../../components/icon/icon.component';
import { MISSING } from '../../delivery/delivery-view.model';
import { technicalFacts, type NextAttempt, type RecordedFacts, type TechnicalFact } from './technical-details.model';

/** "Technical details": what runs the card and where its work is, each value ready to copy. */
@Component({
  selector: 'app-technical-details',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [AppTooltipDirective, IconComponent],
  templateUrl: './technical-details.html',
  styleUrl: './technical-details.scss',
})
export class TechnicalDetailsComponent {
  readonly info = input.required<TaskInfo>();
  readonly next = input.required<NextAttempt>();
  readonly recorded = input<RecordedFacts | null>(null);
  readonly openLog = output<void>();

  protected readonly facts = computed(() => technicalFacts(this.info(), this.next(), this.recorded()));
  protected readonly missing = MISSING;
  private readonly copied = signal<{ id: string; state: CopyState } | null>(null);
  private reset: ReturnType<typeof setTimeout> | undefined;

  constructor() { inject(DestroyRef).onDestroy(() => clearTimeout(this.reset)); }

  protected readonly announcement = computed(() => {
    const last = this.copied();
    return last ? copyFeedback(last.state).text : '';
  });

  protected feedback(id: string) {
    const last = this.copied();
    return copyFeedback(last?.id === id ? last.state : 'idle');
  }

  protected async copy(fact: TechnicalFact): Promise<void> {
    if (!fact.value) return;
    const done = await copyTextToClipboard(fact.value);
    this.copied.set({ id: fact.id, state: done ? 'copied' : 'failed' });
    clearTimeout(this.reset);
    this.reset = setTimeout(() => this.copied.set(null), 1500);
  }
}
