import {
  ChangeDetectionStrategy, Component, DestroyRef, ElementRef, Injector, afterNextRender, computed, effect, inject, input, signal,
  untracked, viewChild,
} from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { RovingFocusDirective } from '@studio/ui/directives/roving-focus.directive';
import { CommentFieldComponent } from '../../../../../components/comment-field/comment-field';
import { OwnerStepUpComponent } from '../../../../../components/owner-step-up/owner-step-up';
import { connectionLost } from '../../../../../services/server-connection.service';
import { PublicDemoModeService } from '../../../../../services/public-demo-mode.service';
import { MOBILE_MENU } from '../../../kit/mobile-menu';
import { MobileLinkDirective } from '../../../kit/mobile-link/mobile-link';
import { MobileNotSentComponent } from '../../../kit/mobile-not-sent/mobile-not-sent';
import { MobileSheetComponent } from '../../../../../components/mobile-sheet/mobile-sheet';
import { MobileStateComponent } from '../../../kit/mobile-state/mobile-state';
import { MobileUndoComponent } from '../../../kit/mobile-undo/mobile-undo';
import {
  DecideListService, DecideQuestionService, OWNER_CHECK_TEXT, cardKeyOf, commentLimit, heldText, proofText, sentenceStart, waitingText,
  type DecideOption, type DecideQuestion, type DecideReply,
} from '../../../../decide';
import { OFFLINE_REASON } from '../../../models/state-line';
import { ANSWER_CHANGED, ANSWER_NEEDS_FACTOR, DecideOutboxService, type UnsentAnswer } from '../../../services/decide-outbox.service';
import { MobileConnectionService } from '../../../services/mobile-connection.service';
import { MobileUpdateService } from '../../../services/mobile-update.service';
import { MobileRouteService } from '../../../services/mobile-route.service';
import { DecideDeliveryComponent } from '../decide-delivery/decide-delivery';

/** More steps than this do not fit beside each other; the text "14 of 61" stays. */
const MAX_STEPS = 12;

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
 * earlier the answer is sent at once, and a refusal shows on the list. An
 * answer that was not sent stays here and on the list with "Try again".
 */
@Component({
  selector: 'app-mobile-decide-question',
  imports: [
    CommentFieldComponent, DecideDeliveryComponent, MobileLinkDirective, MobileNotSentComponent, MobileSheetComponent, MobileStateComponent,
    MobileUndoComponent, OwnerStepUpComponent, PendingButtonDirective, RovingFocusDirective,
  ],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './decide-question.html',
  styleUrl: './decide-question.scss',
})
export class DecideQuestionComponent {
  readonly occurrenceId = input.required<string>();

  private readonly list = inject(DecideListService);
  private readonly questions = inject(DecideQuestionService);
  private readonly outbox = inject(DecideOutboxService);
  private readonly connection = inject(MobileConnectionService);
  private readonly route = inject(MobileRouteService);
  private readonly injector = inject(Injector);
  private readonly destroyRef = inject(DestroyRef);
  private readonly readOnly = inject(PublicDemoModeService).readOnly;
  private readonly heading = viewChild<ElementRef<HTMLElement>>('heading');
  private readonly factorSheet = viewChild<MobileSheetComponent>('factorSheet');
  protected readonly menu = inject(MOBILE_MENU, { optional: true });

  protected readonly state = signal<'loading' | 'ready' | 'gone' | 'error' | 'offline'>('loading');
  protected readonly offline = this.connection.offline;
  protected readonly offlineReason = OFFLINE_REASON;
  protected readonly unsent = computed(() => this.outbox.find(this.occurrenceId()));
  /** What the list knows of a question that cannot be read without a connection. */
  protected readonly preview = computed(() => this.list.find(this.occurrenceId()));
  protected readonly question = signal<DecideQuestion | null>(null);
  protected readonly selected = signal<readonly string[]>([]);
  protected readonly instruction = signal('');
  protected readonly comment = signal('');
  protected readonly notice = signal<string | null>(null);
  protected readonly undo = signal<{ message: string; send: () => void } | null>(null);
  protected readonly busy = signal(false);
  protected readonly detailsOpen = signal(false);
  protected readonly proofOpen = signal(false);
  protected readonly factor = signal<Answer | null>(null);
  protected readonly proofText = proofText;
  protected readonly cardKeyOf = cardKeyOf;
  protected readonly checkText = OWNER_CHECK_TEXT;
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
  /** How long the comment may be; null when this answer takes none. */
  protected readonly commentLimit = computed(() => { const question = this.question(); return question && !this.blocked() ? commentLimit(question) : null; });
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
  protected readonly canAnswer = computed(() => !this.busy() && !this.readOnly() && !this.offline()
    && (this.asksInstruction() ? this.instruction().trim().length > 0 : this.choices().length > 0)
    && this.choices().every(option => !option.disabled));

  constructor() {
    this.connection.describe(this.list.pageState);
    this.connection.onReturn(() => { if (this.state() === 'offline') this.reload(); });
    // A reload for a new version would lose an answer the person is giving.
    inject(DestroyRef).onDestroy(inject(MobileUpdateService).holdForAnswer());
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
      question, reply: {
        optionIds: [...this.selected()], instruction: this.asksInstruction() ? this.instruction().trim() : '',
        ...(this.commentLimit() && this.comment().trim() ? { comment: this.comment().trim() } : {}),
      },
    };
    const label = this.choices().length > 1 ? `${this.choices().length} answers` : this.choices()[0]?.label ?? 'Your instruction';
    this.notice.set(null);
    this.undo.set({ message: `You chose “${label}”`, send: () => void this.deliver(answer) });
  }

  protected async retry(entry: UnsentAnswer): Promise<void> {
    await this.deliver({ question: entry.question, reply: entry.reply }, false, entry);
  }

  protected reload(): void {
    void this.open();
  }

  protected async verified(): Promise<void> {
    const answer = this.factor();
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
    this.notice.set(ANSWER_NEEDS_FACTOR);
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
    this.comment.set('');
    this.state.set('loading');
    try {
      const id = this.occurrenceId();
      // An address opened directly has no list yet.
      if (!this.list.find(id)) await this.list.load();
      const item = this.list.find(id);
      // An older list that stayed on the screen does not know a new question.
      if (!item && (this.list.state() !== 'ready' || this.list.pageState().failed)) throw new Error('The list is not loaded.');
      if (item && !this.list.walk().includes(id)) this.list.startWalk(item);
      const question = item ? await this.questions.load(item) : null;
      if (read !== this.reads || this.destroyRef.destroyed) return;
      if (item && !question) this.list.hide(item);
      if (!question && this.route.openedOutside()) {
        // A list with unread documents may only miss the question, and says that itself.
        this.list.openedAnswered.set(!!item || this.list.unread() === 0);
        this.route.replace('decide', []);
        return;
      }
      this.question.set(question);
      this.selected.set(question?.options.filter(option => option.recommended && !option.disabled).map(option => option.id) ?? []);
      this.state.set(question ? 'ready' : 'gone');
      this.notice.set(question ? notice : null);
      afterNextRender(() => this.heading()?.nativeElement.focus({ preventScroll: true }), { injector: this.injector });
    } catch (error: unknown) {
      if (read !== this.reads || this.destroyRef.destroyed) return;
      this.state.set(connectionLost(error) || this.list.state() === 'offline' || this.offline() ? 'offline' : 'error');
    }
  }

  private async deliver(answer: Answer, verified = false, repeated?: UnsentAnswer): Promise<void> {
    const { item } = answer.question;
    const read = this.reads;
    const here = () => !this.destroyRef.destroyed && this.reads === read && this.occurrenceId() === item.occurrenceId;
    if (here()) {
      this.undo.set(null);
      this.busy.set(true);
    }
    const outcome = await (repeated ? this.outbox.retry(repeated) : this.outbox.send(answer.question, answer.reply));
    if (!here()) return;
    if (outcome.kind === 'sent') {
      this.later();
      return;
    }
    this.busy.set(false);
    if (outcome.kind === 'failed') return;
    // The page asks for the next step itself.
    this.outbox.drop(item);
    if (outcome.kind === 'changed') {
      void this.list.reload();
      await this.open(ANSWER_CHANGED);
    } else if (!verified) this.factor.set(answer);
    else this.notice.set(ANSWER_NEEDS_FACTOR);
  }
}
