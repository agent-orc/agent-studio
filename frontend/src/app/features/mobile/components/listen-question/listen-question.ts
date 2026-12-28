import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, input, output, signal } from '@angular/core';
import { PublicDemoModeService } from '../../../../services/public-demo-mode.service';
import { DecideListService, DecideQuestionService, type DecideOption, type DecideQuestion } from '../../../decide';
import { MobileLinkDirective } from '../../kit/mobile-link/mobile-link';
import { MobileUndoComponent } from '../../kit/mobile-undo/mobile-undo';
import { DecideOutboxService } from '../../services/decide-outbox.service';
import { MobileConnectionService } from '../../services/mobile-connection.service';
import { MobileUpdateService } from '../../services/mobile-update.service';

/** The kinds a person may answer after hearing the question; an approval, for example, first shows its exact request. */
const HEARD_KINDS: ReadonlySet<DecideQuestion['kind']> = new Set(['card', 'dossier', 'delivery']);

/** The choices one tap answers completely. Everything else is answered on Decide. */
function tapOptions(question: DecideQuestion): readonly DecideOption[] {
  if (!HEARD_KINDS.has(question.kind) || question.multiple || question.blocked || question.notice || question.request) return [];
  return question.options.filter(option => !option.disabled && !option.asksInstruction);
}

/**
 * The choices of the question a chapter has just asked. A tap answers it the same way as on Decide: five seconds
 * of "Undo", then the answer is sent and the episode goes on.
 */
@Component({
  selector: 'app-mobile-listen-question',
  imports: [MobileLinkDirective, MobileUndoComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './listen-question.html',
})
export class ListenQuestionComponent {
  readonly occurrenceId = input.required<string>();
  /** The episode ends after this question. */
  readonly last = input(false);
  /** The person answered, chose "Later", or the question does not wait any more. */
  readonly goOn = output<void>();

  private readonly list = inject(DecideListService);
  private readonly questions = inject(DecideQuestionService);
  private readonly outbox = inject(DecideOutboxService);
  private readonly readOnly = inject(PublicDemoModeService).readOnly;
  private readonly destroyRef = inject(DestroyRef);

  protected readonly offline = inject(MobileConnectionService).offline;
  protected readonly state = signal<'loading' | 'ready' | 'failed'>('loading');
  protected readonly question = signal<DecideQuestion | null>(null);
  protected readonly undo = signal<{ message: string; send: () => void } | null>(null);
  protected readonly sending = signal(false);
  protected readonly problem = signal<{ readonly message: string; readonly repeatable: boolean } | null>(null);
  /** Answered on Decide while the choices were open here. */
  protected readonly answered = computed(() => this.state() === 'ready' && !this.undo()
    && !this.list.items().some(item => item.occurrenceId === this.occurrenceId()));
  protected readonly options = computed(() => {
    const question = this.question();
    return question && !this.answered() && !this.readOnly() ? tapOptions(question) : [];
  });

  constructor() {
    // A reload for a new version would lose the answer.
    this.destroyRef.onDestroy(inject(MobileUpdateService).holdForAnswer());
    queueMicrotask(() => void this.load());
  }

  protected async load(): Promise<void> {
    this.state.set('loading');
    try {
      const id = this.occurrenceId();
      if (!this.list.find(id)) await this.list.load();
      const item = this.list.items().find(candidate => candidate.occurrenceId === id);
      if (!item && (this.list.state() !== 'ready' || this.list.pageState().failed || this.list.unread() > 0)) throw new Error('The list is not complete.');
      const question = item ? await this.questions.load(item) : null;
      if (this.destroyRef.destroyed) return;
      if (!question) {
        // Answered meanwhile, so there is nothing to stop for.
        this.goOn.emit();
        return;
      }
      this.question.set(question);
      this.state.set('ready');
    } catch {
      if (!this.destroyRef.destroyed) this.state.set('failed');
    }
  }

  protected choose(option: DecideOption): void {
    const question = this.question();
    if (!question || this.undo() || this.sending()) return;
    this.problem.set(null);
    this.undo.set({ message: `You chose “${option.label}”`, send: () => void this.deliver(question, option) });
  }

  private async deliver(question: DecideQuestion, option: DecideOption): Promise<void> {
    // The bar also sends when the player closes; then nobody waits for the outcome, and Decide shows an answer that failed.
    if (!this.destroyRef.destroyed) this.sending.set(true);
    const outcome = await this.outbox.send(question, { optionIds: [option.id], instruction: '' });
    if (this.destroyRef.destroyed) return;
    this.sending.set(false);
    this.undo.set(null);
    if (outcome.kind === 'sent') {
      this.outbox.forgetDraft(question);
      this.goOn.emit();
    } else {
      // An answer that only failed can be given again; a changed question is read on Decide first.
      this.problem.set(this.outbox.find(question.item.occurrenceId) ?? { message: 'Your answer was not sent.', repeatable: false });
    }
  }
}
