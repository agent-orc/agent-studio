import {
  ChangeDetectionStrategy, Component, DestroyRef, ElementRef, Injector, afterNextRender, computed, effect, inject, input, signal,
  untracked, viewChild,
} from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { OwnerStepUpComponent } from '../../../../../components/owner-step-up/owner-step-up';
import type { StepUpTarget } from '../../../../../models/step-up.model';
import { connectionLost } from '../../../../../services/server-connection.service';
import { PublicDemoModeService } from '../../../../../services/public-demo-mode.service';
import { MobileHeaderActionsComponent } from '../../../kit/mobile-header-actions/mobile-header-actions';
import { MobileNotSentComponent } from '../../../kit/mobile-not-sent/mobile-not-sent';
import { MobileSheetComponent } from '../../../../../components/mobile-sheet/mobile-sheet';
import { MobileStateComponent } from '../../../kit/mobile-state/mobile-state';
import { MobileUndoComponent } from '../../../kit/mobile-undo/mobile-undo';
import { DecideListService, DecideQuestionService, kindName, type DecideQuestion, type DecideReply } from '../../../../decide';
import { OFFLINE_REASON } from '../../../models/state-line';
import { ANSWER_CHANGED, ANSWER_NEEDS_FACTOR, DecideOutboxService, type UnsentAnswer } from '../../../services/decide-outbox.service';
import { MobileConnectionService } from '../../../services/mobile-connection.service';
import { MobileUpdateService } from '../../../services/mobile-update.service';
import { MobileRouteService } from '../../../services/mobile-route.service';
import { DecideContextComponent } from '../decide-context/decide-context';
import { DecideDeliveryComponent } from '../decide-delivery/decide-delivery';
import { DecideDetailsComponent } from '../decide-details/decide-details';
import { DecideDoneComponent, type SentAnswer } from '../decide-done/decide-done';
import { DecideOptionsComponent } from '../decide-options/decide-options';
import { actionText, isComplete, newDraft, replyOf } from '../models/decide-answer';

const OPEN_AGAIN = 'The question is open again. Choose your new answer.';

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
 * "Undo" and is then sent; the page after it says what happens now, and the
 * next question comes on a tap. When the person leaves earlier the answer is
 * sent at once, and a refusal shows on the list. An answer that was not sent
 * stays here and on the list with "Try again".
 */
@Component({
  selector: 'app-mobile-decide-question',
  imports: [
    DecideContextComponent, DecideDeliveryComponent, DecideDetailsComponent, DecideDoneComponent, DecideOptionsComponent, MobileHeaderActionsComponent,
    MobileNotSentComponent, MobileSheetComponent, MobileStateComponent, MobileUndoComponent, OwnerStepUpComponent, PendingButtonDirective,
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

  protected readonly state = signal<'loading' | 'ready' | 'done' | 'gone' | 'error' | 'offline'>('loading');
  protected readonly offline = this.connection.offline;
  protected readonly offlineReason = OFFLINE_REASON;
  protected readonly unsent = computed(() => this.outbox.find(this.occurrenceId()));
  /** What the list knows of a question that cannot be read without a connection. */
  protected readonly preview = computed(() => this.list.find(this.occurrenceId()));
  protected readonly question = signal<DecideQuestion | null>(null);
  /** What the person has entered; it stays when the page is left without an answer. */
  protected readonly draft = signal(newDraft(null));
  protected readonly done = signal<SentAnswer | null>(null);
  protected readonly notice = signal<string | null>(null);
  protected readonly undo = signal<{ message: string; send: () => void } | null>(null);
  protected readonly busy = signal(false);
  protected readonly factor = signal<{ answer: Answer; target: StepUpTarget } | null>(null);
  /** Counts the reads, so a late answer for an earlier question is dropped. */
  private reads = 0;

  /** Only the round counts its questions; another page shows the kind of the question. */
  protected readonly steps = computed(() => {
    const walk = this.list.inRound() ? this.list.walk() : [];
    const position = walk.indexOf(this.occurrenceId());
    return walk.length > 1 ? walk.map((id, index) => ({ id, done: index <= position })) : [];
  });
  protected readonly place = computed(() => {
    const steps = this.steps();
    if (steps.length > 0) return `${steps.filter(step => step.done).length} of ${steps.length}`;
    const item = this.question()?.item ?? this.preview();
    return item ? kindName(item) : '';
  });
  /** The next question of the walk, for the page after an answer. */
  protected readonly next = computed(() => this.list.after(this.occurrenceId()));
  /** Every phone page renews the permission of the team in one place. */
  private readonly permission = computed(() => this.question()?.item.occurrenceId.startsWith('team-rights.ending|') ?? false);
  protected readonly blocked = computed(() => this.readOnly() ? 'This is the public demo. You cannot answer here.'
    : this.permission() ? 'The owner renews the permission on the page Team.' : this.question()?.blocked ?? null);
  protected readonly page = computed(() => this.permission() ? { name: 'Open the team', href: '#/m/team' }
    : this.question()?.page ?? { name: 'Open in the full Studio', href: '#/decisions' });
  protected readonly locked = computed(() => this.busy() || !!this.undo());
  protected readonly action = computed(() => {
    const question = this.question();
    return question ? actionText(question, this.draft()) : '';
  });
  protected readonly canAnswer = computed(() => {
    const question = this.question();
    return !!question && !this.busy() && !this.readOnly() && !this.offline() && isComplete(question, this.draft());
  });

  constructor() {
    this.connection.describe(this.list.pageState);
    this.connection.onReturn(() => { if (this.state() === 'offline') this.reload(); });
    // A reload for a new version would lose an answer the person is giving.
    inject(DestroyRef).onDestroy(inject(MobileUpdateService).holdForAnswer());
    effect(() => {
      this.occurrenceId();
      untracked(() => void this.open());
    });
    effect(() => {
      const draft = this.draft();
      const question = untracked(this.question);
      if (question && untracked(this.state) === 'ready') this.outbox.keepDraft(question, draft);
    });
  }

  protected back(): void {
    this.route.up();
  }

  /** The next question of the walk, or back to where the first one was opened. */
  protected later(): void {
    const next = this.next();
    if (next) {
      this.route.replace('decide', [next]);
      return;
    }
    this.list.endRound();
    this.route.up();
  }

  /** Shows the undo bar; the bar sends the answer after its time or when the person leaves. */
  protected answer(): void {
    const question = this.question();
    if (!question || !this.canAnswer()) return;
    const reply = replyOf(question, this.draft());
    this.notice.set(null);
    const message = reply.ownAnswer ? 'You answered in your own words' : reply.optionIds.length === 0 ? 'You wrote an instruction'
      : reply.optionIds.length > 1 ? `You chose ${reply.optionIds.length} answers`
      : `You chose “${question.options.find(option => option.id === reply.optionIds[0])?.label}”`;
    this.undo.set({ message, send: () => void this.deliver({ question, reply }) });
  }

  /** "Change the answer": a decision card waits again in the list, a document takes the next answer right here. */
  protected async change(question: DecideQuestion | null): Promise<void> {
    if (question) {
      this.show(question, OPEN_AGAIN);
      return;
    }
    const item = this.done()?.question.item;
    if (item) this.list.show(item);
    this.state.set('loading');
    await this.list.reload();
    if (!this.destroyRef.destroyed && this.done()?.question.item === item) await this.open(OPEN_AGAIN);
  }

  protected async retry(entry: UnsentAnswer): Promise<void> {
    await this.deliver({ question: entry.question, reply: entry.reply }, false, entry);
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
    this.notice.set(ANSWER_NEEDS_FACTOR);
  }

  private async open(notice: string | null = null): Promise<void> {
    const read = ++this.reads;
    this.undo.set(null);
    this.factor.set(null);
    this.busy.set(false);
    this.done.set(null);
    this.question.set(null);
    this.notice.set(null);
    this.state.set('loading');
    try {
      const id = this.occurrenceId();
      this.list.passRound(id);
      // The list does not have a question whose sent answer the person was changing.
      const again = this.outbox.find(id)?.question;
      if (again?.again) {
        this.show(again);
        return;
      }
      // An address opened directly has no list yet.
      if (!this.list.find(id)) await this.list.load();
      const item = this.list.find(id);
      // An older list that stayed on the screen does not know a new question.
      if (!item && (this.list.state() !== 'ready' || this.list.pageState().failed)) throw new Error('The list is not loaded.');
      if (item && !this.list.walk().includes(id)) this.list.startWalk(item);
      const question = item ? await this.questions.load(item) : null;
      if (read !== this.reads || this.destroyRef.destroyed) return;
      if (item && !question) this.list.hide(item);
      const unsent = this.outbox.find(id);
      // A missing detail confirms the answer even when the list is stale. An incomplete list alone cannot.
      if (!question && unsent && (item || !unsent.repeatable)) this.outbox.drop(unsent.question.item);
      if (!question && this.route.openedOutside()) {
        // A list with unread documents may only miss the question, and says that itself.
        this.list.openedAnswered.set(!!item || this.list.unread() === 0);
        this.route.replace('decide', []);
        return;
      }
      if (question) this.show(question, notice);
      else this.state.set('gone');
    } catch (error: unknown) {
      if (read !== this.reads || this.destroyRef.destroyed) return;
      this.state.set(connectionLost(error) || this.list.state() === 'offline' || this.offline() ? 'offline' : 'error');
    }
  }

  private show(question: DecideQuestion, notice: string | null = null): void {
    this.done.set(null);
    this.question.set(question);
    this.draft.set(this.outbox.draftOf(question) ?? newDraft(question));
    this.state.set('ready');
    this.notice.set(notice);
    afterNextRender(() => this.heading()?.nativeElement.focus({ preventScroll: true }), { injector: this.injector });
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
    if (outcome.kind === 'sent') this.outbox.forgetDraft(answer.question);
    if (!here()) return;
    this.busy.set(false);
    if (outcome.kind === 'sent') {
      this.done.set({ ...answer, result: outcome.result });
      this.state.set('done');
      return;
    }
    if (outcome.kind === 'failed') return;
    // The page asks for the next step itself.
    this.outbox.drop(item);
    if (outcome.kind === 'changed') {
      void this.list.reload();
      await this.open(ANSWER_CHANGED);
    } else if (!verified) this.factor.set({ answer, target: outcome.target });
    else this.notice.set(ANSWER_NEEDS_FACTOR);
  }
}
