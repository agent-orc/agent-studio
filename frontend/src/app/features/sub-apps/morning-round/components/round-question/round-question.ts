import { ChangeDetectionStrategy, Component, ElementRef, Injector, afterNextRender, computed, effect, inject, input, signal, untracked, viewChild } from '@angular/core';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { NowTickService } from '../../../../../services/now-tick.service';
import { PublicDemoModeService } from '../../../../../services/public-demo-mode.service';
import { askedText, heldText, sentenceStart, waitingText } from '../../../../decide';
import { answerable, blockedText, titleOf, type RoundNote, type RoundRow } from '../../models/round-question';
import { RoundAnswersService } from '../../services/round-answers.service';

/** One question on the page of a member. Choosing an option keeps the answer in the open page; the minutes send it. */
@Component({
  selector: 'app-round-question',
  imports: [DisclosureMarkerComponent, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-question.html',
  styleUrl: './round-question.scss',
})
export class RoundQuestionComponent {
  private readonly now = inject(NowTickService).now;
  private readonly readOnly = inject(PublicDemoModeService).readOnly;
  private readonly heading = viewChild<ElementRef<HTMLElement>>('heading');
  protected readonly answers = inject(RoundAnswersService);

  readonly row = input.required<RoundRow>();
  /** What members say about options that do not say themselves what they lead to. */
  readonly notes = input<readonly RoundNote[]>([]);

  protected readonly detailsOpen = signal(false);
  protected readonly title = computed(() => titleOf(this.row()));
  protected readonly blocked = computed(() => {
    const question = this.row().question;
    return question && blockedText(question, this.readOnly());
  });
  protected readonly locked = computed(() => {
    const question = this.row().question;
    return !question || !answerable(question, this.readOnly()) || this.answers.sending();
  });
  protected readonly meta = computed(() => {
    const { item, question } = this.row();
    return sentenceStart([askedText(item), waitingText(item, this.now()), heldText(item), item.project ? '' : 'for the whole workspace',
      question?.changeable ? 'can be changed later' : ''].filter(Boolean).join(' · '));
  });
  protected readonly note = computed(() => {
    const { chosen, result } = this.row();
    if (result?.kind === 'waits') return 'This answer waits for your second factor in the minutes.';
    if (result?.kind === 'failed') return `Not sent. ${result.message}`;
    return chosen.length ? 'Noted in the minutes. You can change it until you send them.' : null;
  });
  /** A list that was read again reads the question again only for a new wait. */
  private readonly wait = computed(() => `${this.row().id} ${this.row().item.waitingSince}`);

  constructor() {
    effect(() => {
      this.wait();
      untracked(() => void this.answers.read(this.row().item));
    });
    const injector = inject(Injector);
    effect(() => {
      if (this.answers.wanted() !== this.row().id) return;
      untracked(() => this.answers.wanted.set(null));
      afterNextRender(() => {
        this.heading()?.nativeElement.focus({ preventScroll: true });
        this.heading()?.nativeElement.scrollIntoView({ block: 'start' });
      }, { injector });
    });
  }

  protected retry(): void {
    void this.answers.read(this.row().item);
  }

  protected noteOn(optionId: string): RoundNote | undefined {
    return this.notes().find(note => note.optionId === optionId);
  }

  protected chosen(optionId: string): boolean {
    return this.row().chosen.some(option => option.id === optionId);
  }
}
