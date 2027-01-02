import { Injectable, computed, effect, inject, signal, untracked } from '@angular/core';
import {
  DecideListService, DecideQuestionService, type DecideItem, type DecideOutcome, type DecideQuestion, type DecideReply,
} from '../../decide';
import type { DecideDraft } from '../models/decide-draft';
import { DeviceCopyStore } from './device-copy.store';
import { MobileUpdateService } from './mobile-update.service';

export const ANSWER_CHANGED = 'This question has changed. Please look again.';
export const ANSWER_NEEDS_FACTOR = 'Nothing was sent. This answer needs your second factor.';
const INTERRUPTED = 'The app closed before your answer was confirmed.';

/** An answer the server did not confirm. */
export interface UnsentAnswer {
  readonly question: DecideQuestion;
  readonly reply: DecideReply;
  /** A repeat with the same key is the same request for the server. */
  readonly key: string;
  readonly message: string;
  /** False when the question has to be read again before it can be answered. */
  readonly repeatable: boolean;
}

/**
 * Sends the answers of the Decide page and keeps every one the server did not
 * confirm, also across a restart of the app (AGT-5399). It never repeats one
 * without the person.
 */
@Injectable({ providedIn: 'root' })
export class DecideOutboxService {
  private readonly list = inject(DecideListService);
  private readonly questions = inject(DecideQuestionService);
  private readonly copy = inject(DeviceCopyStore);
  private readonly updates = inject(MobileUpdateService);
  private readonly entries = signal<readonly UnsentAnswer[]>([]);
  private readonly sending = signal<ReadonlySet<string>>(new Set());
  private readonly loaded = this.load();
  /** What the person entered for a question and did not send, so a look at its document does not lose it. */
  private readonly drafts = new Map<string, {
    readonly waitingSince: string;
    readonly revision: string | undefined;
    readonly draft: DecideDraft;
  }>();

  /** The answers that wait for "Try again". */
  readonly unsent = computed(() => this.entries().filter(entry => !this.sending().has(entry.question.item.occurrenceId)));

  constructor() {
    // The server's list no longer has the question: it took the answer after all, or somebody else answered.
    effect(() => {
      const gone = this.unsent().filter(entry => !entry.question.again && this.list.answeredElsewhere(entry.question.item));
      if (gone.length > 0) untracked(() => gone.forEach(entry => this.drop(entry.question.item)));
    });
  }

  find(occurrenceId: string): UnsentAnswer | null {
    return this.unsent().find(entry => entry.question.item.occurrenceId === occurrenceId) ?? null;
  }

  async send(question: DecideQuestion, reply: DecideReply, key = this.questions.keyOf(question, reply)): Promise<DecideOutcome> {
    const { item } = question;
    const release = this.updates.holdForAnswer();
    const entry: UnsentAnswer = { question, reply, key, message: INTERRUPTED, repeatable: true };
    this.sending.update(ids => new Set(ids).add(item.occurrenceId));
    // Kept before it is sent, so an app that closes meanwhile still has it.
    this.put(entry);
    this.list.hide(item);
    try {
      const outcome = await this.questions.send(question, reply, key);
      if (outcome.kind === 'sent') {
        this.drop(item);
        this.list.settle();
        void this.list.reload();
      } else {
        this.list.show(item);
        this.put(outcome.kind === 'failed' ? { ...entry, message: outcome.message }
          : { ...entry, message: outcome.kind === 'changed' ? ANSWER_CHANGED : ANSWER_NEEDS_FACTOR, repeatable: false });
      }
      return outcome;
    } finally {
      this.sending.update(ids => new Set([...ids].filter(id => id !== item.occurrenceId)));
      release();
    }
  }

  /** "Try again": the same answer with the same key. */
  retry(entry: UnsentAnswer): Promise<DecideOutcome> {
    return this.send(entry.question, entry.reply, entry.key);
  }

  drop(item: DecideItem): void {
    this.change(entries => entries.filter(entry => entry.question.item.occurrenceId !== item.occurrenceId));
  }

  keepDraft(question: DecideQuestion, draft: DecideDraft): void {
    this.drafts.set(question.item.occurrenceId, { waitingSince: question.item.waitingSince, revision: question.detail?.revision, draft });
  }

  /** The entered answer, unless the question has changed since. */
  draftOf(question: DecideQuestion): DecideDraft | null {
    const kept = this.drafts.get(question.item.occurrenceId);
    return kept && kept.waitingSince === question.item.waitingSince && kept.revision === question.detail?.revision ? kept.draft : null;
  }

  forgetDraft(question: DecideQuestion): void {
    this.drafts.delete(question.item.occurrenceId);
  }

  private put(entry: UnsentAnswer): void {
    const id = entry.question.item.occurrenceId;
    this.change(entries => [...entries.filter(other => other.question.item.occurrenceId !== id), entry]);
  }

  private change(update: (entries: readonly UnsentAnswer[]) => readonly UnsentAnswer[]): void {
    this.entries.update(update);
    // Never before the stored ones are read, or this write would replace them.
    void this.loaded.then(() => this.copy.write('unsent', this.entries()));
  }

  private async load(): Promise<void> {
    const stored = await this.copy.read<readonly UnsentAnswer[]>('unsent');
    if (!stored) return;
    this.entries.update(entries => {
      const known = new Set(entries.map(entry => entry.question.item.occurrenceId));
      return [...stored.value.filter(entry => !known.has(entry.question.item.occurrenceId)), ...entries];
    });
  }
}
