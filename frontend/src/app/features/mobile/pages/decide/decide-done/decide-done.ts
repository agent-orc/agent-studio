import {
  ChangeDetectionStrategy, Component, ElementRef, afterNextRender, computed, effect, inject, input, output, signal, untracked, viewChild,
} from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { WorkbenchDecisionResult } from '../../../../../models/project-docs.model';
import { DecideQuestionService, type DecideEffect, type DecideQuestion, type DecideReply } from '../../../../decide';
import { MobileConnectionService } from '../../../services/mobile-connection.service';
import { answerText } from '../models/decide-answer';

/** An answer the server has taken. */
export interface SentAnswer {
  readonly question: DecideQuestion;
  readonly reply: DecideReply;
  readonly result?: WorkbenchDecisionResult;
}

/** The page after an answer: what the person decided, what happens now, and which cards go on (AGT-5592). */
@Component({
  selector: 'app-mobile-decide-done',
  imports: [StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './decide-done.html',
  styleUrl: './decide-done.scss',
})
export class DecideDoneComponent {
  readonly answer = input.required<SentAnswer>();
  /** The question to answer again; null when it waits in the list again. */
  readonly changed = output<DecideQuestion | null>();

  private readonly questions = inject(DecideQuestionService);
  private readonly heading = viewChild.required<ElementRef<HTMLElement>>('heading');
  protected readonly offline = inject(MobileConnectionService).offline;
  protected readonly text = computed(() => answerText(this.answer().question, this.answer().reply));
  protected readonly changeable = computed(() => {
    const { question, result } = this.answer();
    return !!question.changeable && (question.kind === 'card' || !!result);
  });
  protected readonly effect = signal<DecideEffect | null>(null);
  protected readonly busy = signal(false);
  protected readonly failed = signal(false);

  constructor() {
    effect(() => {
      const { question, reply, result } = this.answer();
      untracked(() => {
        this.effect.set(null);
        void this.questions.effect(question, reply, result).then(effect => { if (this.answer().question === question) this.effect.set(effect); });
      });
    });
    afterNextRender(() => {
      const heading = this.heading().nativeElement;
      heading.focus({ preventScroll: true });
      const scroller = heading.closest('.m-scroll');
      if (scroller) scroller.scrollTop = 0;
    });
  }

  protected async change(): Promise<void> {
    const { question, result } = this.answer();
    this.busy.set(true);
    this.failed.set(false);
    try {
      this.changed.emit(await this.questions.change(question, result));
    } catch {
      this.failed.set(true);
    } finally {
      this.busy.set(false);
    }
  }
}
