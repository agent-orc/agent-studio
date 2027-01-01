import { DestroyRef, Injectable, computed, inject, signal } from '@angular/core';
import { DecideListService, DecideQuestionService, type DecideItem, type DecideQuestion } from '../../../decide';
import { isRoundQuestion, isSendable, isUnanswered, roleOfQuestion, sameQuestion, type RoundResult, type RoundRow } from '../models/round-question';
import { ROUND_ROLES } from '../models/round-role';
import { MorningRoundService } from './morning-round.service';

interface Entry {
  readonly item: DecideItem;
  readonly question: DecideQuestion | null;
  readonly read: 'loading' | 'ready' | 'failed';
  readonly optionIds: readonly string[];
  readonly result: RoundResult | null;
  /** Another answer of this round changed the document behind the question. */
  readonly outdated?: boolean;
}

const PLACE = new Map(ROUND_ROLES.map((role, index) => [role.id, index]));

/**
 * The answers of the round. A chosen answer stays in this open page until
 * "Send"; then the answers go out one after the other through the calls of the
 * Decide page. One that needs the second factor waits until all others are
 * sent, and each of them has its own confirmation.
 */
@Injectable()
export class RoundAnswersService {
  private readonly list = inject(DecideListService);
  private readonly questions = inject(DecideQuestionService);
  private readonly round = inject(MorningRoundService);
  private readonly entries = signal<ReadonlyMap<string, Entry>>(new Map());
  private readonly running = signal(false);
  private closed = false;

  /** Answers are on their way; no answer can be changed meanwhile. */
  readonly sending = this.running.asReadonly();
  /** The question "Change" leads to; its page moves to it once. */
  readonly wanted = signal<string | null>(null);

  /** The waiting questions of the project and what became of answered ones, in the order of the round, longest wait first. */
  readonly rows = computed<readonly RoundRow[]>(() => {
    const project = this.round.project();
    if (!project) return [];
    const entries = this.entries();
    const open = this.list.items().filter(item => isRoundQuestion(item, project));
    const ids = new Set(open.map(item => item.occurrenceId));
    const settled = [...entries.values()].filter(({ item, optionIds, result }) =>
      !ids.has(item.occurrenceId) && isRoundQuestion(item, project) && (optionIds.length > 0 || result !== null));
    return [
      // A sent question that waits again is a new one.
      ...open.map(item => {
        const entry = entries.get(item.occurrenceId);
        return this.row(item, entry?.result?.kind === 'sent' ? undefined : entry, true);
      }),
      ...settled.map(entry => this.row(entry.item, entry, false)),
    ].sort((a, b) => PLACE.get(a.role)! - PLACE.get(b.role)!
      || Date.parse(a.item.waitingSince) - Date.parse(b.item.waitingSince) || a.id.localeCompare(b.id));
  });
  readonly toSend = computed(() => this.rows().filter(isSendable));
  /** The answers that wait for the second factor, in the order they are confirmed. */
  readonly toConfirm = computed(() => this.rows().filter(row => row.result?.kind === 'waits'));
  /** The answers of every project that leaving the round would lose. */
  readonly unsent = computed(() => [...this.entries().values()]
    .filter(entry => entry.optionIds.length > 0 && entry.result?.kind !== 'sent').length);
  /** Whether the list of questions arrived. */
  readonly state = this.list.state;

  constructor() {
    inject(DestroyRef).onDestroy(() => { this.closed = true; });
  }

  of(role: string): readonly RoundRow[] {
    return this.rows().filter(row => row.role === role);
  }

  /** The number on the portrait. */
  unanswered(role: string): number {
    return this.of(role).filter(isUnanswered).length;
  }

  /** Read a question for its page. One with an answer stays as the person read it. */
  async read(item: DecideItem): Promise<void> {
    const id = item.occurrenceId;
    const before = this.entries().get(id);
    const known = before?.result?.kind === 'sent' ? undefined : before;
    if (known && (known.read === 'loading' || known.optionIds.length > 0)) return;
    this.put({ item, question: known?.question ?? null, read: 'loading', optionIds: [], result: known?.result?.kind === 'changed' ? known.result : null });
    let question: DecideQuestion | null;
    try {
      question = await this.questions.load(item);
    } catch {
      this.patch(id, { read: this.entries().get(id)?.question ? 'ready' : 'failed' });
      return;
    }
    if (!question) this.list.hide(this.list.find(id) ?? item);
    // The person may have answered the question that was still shown.
    const answered = this.entries().get(id)!.optionIds.length > 0;
    this.patch(id, answered ? { read: 'ready' } : { question, read: 'ready', outdated: false });
  }

  choose(id: string, optionId: string): void {
    const entry = this.entries().get(id);
    const option = entry?.question?.options.find(candidate => candidate.id === optionId);
    if (!entry || !option || option.disabled || this.running()) return;
    const chosen = entry.optionIds;
    const optionIds = !entry.question?.multiple ? [optionId]
      : chosen.includes(optionId) ? chosen.filter(other => other !== optionId) : [...chosen, optionId];
    this.patch(id, { optionIds, result: null });
  }

  /** The person takes an answer back that was not sent. */
  clear(id: string): void {
    if (!this.running()) this.patch(id, { optionIds: [], result: null });
  }

  /** Send every chosen answer, one after the other. */
  async send(): Promise<void> {
    await this.pass(this.toSend());
  }

  /** The person gave the second factor: it covers the first waiting answer only. */
  async confirmed(): Promise<void> {
    await this.pass(this.toConfirm().slice(0, 1));
  }

  private async pass(rows: readonly RoundRow[]): Promise<void> {
    if (this.running() || rows.length === 0) return;
    this.running.set(true);
    try {
      for (const { id } of rows) {
        // The person left the round: what was not sent stays unsent.
        if (this.closed) return;
        await this.deliver(id);
      }
    } finally {
      this.running.set(false);
    }
    const results = rows.map(({ id }) => this.entries().get(id)!);
    if (results.some(entry => entry.result?.kind === 'sent')) void this.list.reload();
    // The person looks at the new state of a changed question before answering again.
    for (const entry of results) if (entry.result?.kind === 'changed') void this.read(entry.item);
  }

  private async deliver(id: string): Promise<void> {
    const entry = this.entries().get(id)!;
    this.patch(id, { result: { kind: 'sending' } });
    const question = entry.outdated ? await this.readAgain(entry) : entry.question;
    if (question === 'failed') {
      this.patch(id, { result: { kind: 'failed', message: 'The question could not be read again. Your answer was not sent.' } });
      return;
    }
    const outcome = question ? await this.questions.send(question, { optionIds: entry.optionIds, instruction: '' }) : { kind: 'changed' as const };
    switch (outcome.kind) {
      case 'sent':
        this.list.hide(this.list.find(id) ?? entry.item);
        this.patch(id, { result: outcome });
        this.outdate(entry.item);
        break;
      case 'step-up': this.patch(id, { result: { kind: 'waits', target: outcome.target } }); break;
      case 'changed': this.patch(id, { question: null, optionIds: [], result: { kind: 'changed' } }); break;
      default: this.patch(id, { result: outcome });
    }
  }

  /**
   * Every answer in a document gives the document a new revision. The other
   * questions of the same document are read again before their answer is sent.
   */
  private outdate(answered: DecideItem): void {
    if (answered.subjectKind !== 'dossier') return;
    this.entries.update(entries => new Map([...entries].map(([id, entry]) => [id,
      id !== answered.occurrenceId && entry.item.subjectKind === 'dossier' && entry.item.subjectKey === answered.subjectKey
        && entry.item.project === answered.project && entry.result?.kind !== 'sent' ? { ...entry, outdated: true } : entry])));
  }

  /** The question with its new revision, or null when it is not the one the person answered. */
  private async readAgain(entry: Entry): Promise<DecideQuestion | 'failed' | null> {
    try {
      const question = await this.questions.load(entry.item);
      return question && sameQuestion(question, entry.question!) ? question : null;
    } catch {
      return 'failed';
    }
  }

  private patch(id: string, change: Partial<Entry>): void {
    const entry = this.entries().get(id);
    if (entry) this.put({ ...entry, ...change });
  }

  private put(entry: Entry): void {
    this.entries.update(entries => new Map(entries).set(entry.item.occurrenceId, entry));
  }

  private row(item: DecideItem, entry: Entry | undefined, waiting: boolean): RoundRow {
    return {
      id: item.occurrenceId, item, role: roleOfQuestion(item, this.round.holders()), waiting,
      question: entry?.question ?? null, read: entry?.read ?? 'loading', result: entry?.result ?? null,
      chosen: entry?.question?.options.filter(option => entry.optionIds.includes(option.id)) ?? [],
    };
  }
}
