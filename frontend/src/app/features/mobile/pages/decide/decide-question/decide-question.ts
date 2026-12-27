import { HttpErrorResponse } from '@angular/common/http';
import {
  ChangeDetectionStrategy, Component, DestroyRef, ElementRef, Injector, afterNextRender, computed, effect, inject, input, signal,
  untracked, viewChild,
} from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { RovingFocusDirective } from '@studio/ui/directives/roving-focus.directive';
import { OwnerStepUpComponent } from '../../../../../components/owner-step-up/owner-step-up';
import type { StepUpTarget } from '../../../../../models/step-up.model';
import { PublicDemoModeService } from '../../../../../services/public-demo-mode.service';
import { MOBILE_MENU } from '../../../kit/mobile-menu';
import { MobileSheetComponent } from '../../../kit/mobile-sheet/mobile-sheet';
import { MobileStateComponent } from '../../../kit/mobile-state/mobile-state';
import { MobileUndoComponent } from '../../../kit/mobile-undo/mobile-undo';
import { heldText, sentenceStart, waitingText } from '../../../models/decide-item';
import { proofText, type DecideOption, type DecideQuestion, type DecideReply } from '../../../models/decide-question';
import { DecideListService } from '../../../services/decide-list.service';
import { DecideQuestionService } from '../../../services/decide-question.service';
import { MobileRouteService } from '../../../services/mobile-route.service';
import { DecideDeliveryComponent } from '../decide-delivery/decide-delivery';

/** More steps than this do not fit beside each other; the text "14 of 61" stays. */
const MAX_STEPS = 12;
const CHANGED = 'This question has changed. Please look again.';
const FACTOR_MISSING = 'Nothing was sent. This answer needs your second factor.';

interface Answer {
  readonly question: DecideQuestion;
  readonly reply: DecideReply;
}

/** Resolves when the history entry of a closing sheet is gone, so the next navigation starts from the page. */
function historySettled(): Promise<void> {
  return new Promise(resolve => {
    const done = () => {
      clearTimeout(limit);
      window.removeEventListener('popstate', done);
      resolve();
    };
    const limit = setTimeout(done, 500);
    window.addEventListener('popstate', done);
  });
}

/**
 * One question of the walk. The chosen answer waits five seconds behind
 * "Undo", is then sent, and the next question follows. When the person leaves
 * earlier the answer is sent at once, and a refusal shows on the list.
 */
@Component({
  selector: 'app-mobile-decide-question',
  imports: [
    DecideDeliveryComponent, MobileSheetComponent, MobileStateComponent, MobileUndoComponent, OwnerStepUpComponent, PendingButtonDirective,
    RovingFocusDirective,
  ],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './decide-question.html',
  styleUrl: './decide-question.scss',
})
export class DecideQuestionComponent {
  readonly occurrenceId = input.required<string>();

  private readonly list = inject(DecideListService);
  private readonly questions = inject(DecideQuestionService);
  private readonly route = inject(MobileRouteService);
  private readonly injector = inject(Injector);
  private readonly destroyRef = inject(DestroyRef);
  private readonly readOnly = inject(PublicDemoModeService).readOnly;
  private readonly heading = viewChild<ElementRef<HTMLElement>>('heading');
  private readonly factorSheet = viewChild<MobileSheetComponent>('factorSheet');
  protected readonly menu = inject(MOBILE_MENU, { optional: true });

  protected readonly state = signal<'loading' | 'ready' | 'gone' | 'error' | 'offline'>('loading');
  protected readonly question = signal<DecideQuestion | null>(null);
  protected readonly selected = signal<readonly string[]>([]);
  protected readonly instruction = signal('');
  protected readonly notice = signal<string | null>(null);
  protected readonly undo = signal<{ message: string; send: () => void } | null>(null);
  protected readonly busy = signal(false);
  protected readonly detailsOpen = signal(false);
  protected readonly proofOpen = signal(false);
  protected readonly factor = signal<{ answer: Answer; target: StepUpTarget } | null>(null);
  protected readonly proofText = proofText;
  protected readonly detailsLabel = computed(() => this.question()?.kind === 'approval' ? 'Show the request' : 'More details');
  /** Counts the reads, so a late answer for an earlier question is dropped. */
  private reads = 0;

  protected readonly position = computed(() => this.list.walk().indexOf(this.occurrenceId()));
  protected readonly place = computed(() => this.position() < 0 ? '' : `${this.position() + 1} of ${this.list.walk().length}`);
  protected readonly steps = computed(() => {
    const walk = this.list.walk();
    return walk.length > 1 && walk.length <= MAX_STEPS ? walk.map((id, index) => ({ id, done: index <= this.position() })) : [];
  });
  protected readonly meta = computed(() => {
    const question = this.question();
    if (!question) return '';
    return sentenceStart([waitingText(question.item, Date.now()), heldText(question.item), question.changeable ? 'can be changed later' : '']
      .filter(Boolean).join(' · '));
  });
  protected readonly blocked = computed(() => this.readOnly() ? 'This is the public demo. You cannot answer here.' : this.question()?.blocked ?? null);
  private readonly choices = computed(() => (this.question()?.options ?? []).filter(option => this.selected().includes(option.id)));
  protected readonly asksInstruction = computed(() => {
    const question = this.question();
    return !!question && (question.kind === 'stuck' && question.options.length === 0 || this.choices().some(option => option.asksInstruction));
  });
  protected readonly action = computed(() => {
    const question = this.question();
    const [choice, ...others] = this.choices();
    if (!question) return '';
    if (question.kind === 'stuck' && (choice?.asksInstruction || question.options.length === 0)) return 'Send instruction';
    if (!choice) return question.kind === 'delivery' ? 'Accept' : 'Choose an answer';
    if (others.length > 0) return `Choose ${others.length + 1} answers`;
    return ['delivery', 'approval', 'hire'].includes(question.kind) ? choice.label : `Choose “${choice.label}”`;
  });
  protected readonly canAnswer = computed(() => !this.busy() && !this.readOnly()
    && (this.asksInstruction() ? this.instruction().trim().length > 0 : this.choices().length > 0)
    && this.choices().every(option => !option.disabled));

  constructor() {
    effect(() => {
      this.occurrenceId();
      untracked(() => void this.open());
    });
  }

  protected back(): void {
    this.route.up();
  }

  protected later(): void {
    const next = this.list.after(this.occurrenceId());
    if (next) this.route.replace('decide', [next]);
    else this.route.up();
  }

  protected choose(option: DecideOption): void {
    if (option.disabled || this.undo()) return;
    const selected = this.selected();
    this.selected.set(!this.question()?.multiple ? [option.id]
      : selected.includes(option.id) ? selected.filter(id => id !== option.id) : [...selected, option.id]);
  }

  /** Shows the undo bar; the bar sends the answer after its time or when the person leaves. */
  protected answer(): void {
    const question = this.question();
    if (!question || !this.canAnswer()) return;
    const answer: Answer = {
      question, reply: { optionIds: [...this.selected()], instruction: this.asksInstruction() ? this.instruction().trim() : '' },
    };
    const label = this.choices().length > 1 ? `${this.choices().length} answers` : this.choices()[0]?.label ?? 'Your instruction';
    this.notice.set(null);
    this.undo.set({ message: `You chose “${label}”`, send: () => void this.deliver(answer) });
  }

  protected reload(): void {
    void this.open();
  }

  protected async verified(): Promise<void> {
    const answer = this.factor()?.answer;
    if (!answer) return;
    this.factor.set(null);
    this.busy.set(true);
    const settled = historySettled();
    this.factorSheet()?.close();
    await settled;
    await this.deliver(answer, true);
  }

  /** The person closed the sheet without a second factor. */
  protected factorClosed(open: boolean): void {
    if (open || !this.factor()) return;
    this.factor.set(null);
    this.notice.set(FACTOR_MISSING);
  }

  private async open(notice: string | null = null): Promise<void> {
    const read = ++this.reads;
    this.undo.set(null);
    this.factor.set(null);
    this.busy.set(false);
    this.detailsOpen.set(false);
    this.proofOpen.set(false);
    this.notice.set(null);
    this.instruction.set('');
    this.state.set('loading');
    try {
      const id = this.occurrenceId();
      // An address opened directly has no list yet.
      if (!this.list.find(id)) await this.list.load();
      const item = this.list.find(id);
      if (!item && this.list.state() !== 'ready') throw new Error('The list is not loaded.');
      if (item && !this.list.walk().includes(id)) this.list.startWalk(item.group);
      const question = item ? await this.questions.load(item) : null;
      if (read !== this.reads || this.destroyRef.destroyed) return;
      this.question.set(question);
      this.selected.set(question?.options.filter(option => option.recommended && !option.disabled).map(option => option.id) ?? []);
      this.state.set(question ? 'ready' : 'gone');
      this.notice.set(question ? notice : null);
      if (item && !question) this.list.hide(item);
      afterNextRender(() => this.heading()?.nativeElement.focus({ preventScroll: true }), { injector: this.injector });
    } catch (error: unknown) {
      if (read !== this.reads || this.destroyRef.destroyed) return;
      this.state.set(error instanceof HttpErrorResponse && error.status === 0 && !navigator.onLine ? 'offline' : 'error');
    }
  }

  private async deliver(answer: Answer, verified = false): Promise<void> {
    const { item } = answer.question;
    const here = () => !this.destroyRef.destroyed && this.question() === answer.question && this.occurrenceId() === item.occurrenceId;
    if (here()) {
      this.undo.set(null);
      this.busy.set(true);
    }
    this.list.hide(item);
    const outcome = await this.questions.send(answer.question, answer.reply);
    if (outcome.kind === 'sent') {
      void this.list.reload();
      if (here()) this.later();
      return;
    }
    this.list.show(item);
    const message = outcome.kind === 'failed' ? outcome.message : outcome.kind === 'changed' ? CHANGED : FACTOR_MISSING;
    if (!here()) {
      this.list.fail(item, message);
      return;
    }
    this.busy.set(false);
    if (outcome.kind === 'changed') {
      void this.list.reload();
      await this.open(CHANGED);
    } else if (outcome.kind === 'step-up' && !verified) this.factor.set({ answer, target: outcome.target });
    else this.notice.set(message);
  }
}
