import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { DestroyRef, Injectable, computed, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { readDecideAnswer, type DecideAnswer, type DecideGroup, type DecideItem } from '../models/decide-item';
import { SHOWN_FIRST, decideOrder, orderedItems, walkFrom } from '../models/decide-order';
import { connectionLost } from '../../../services/server-connection.service';
import { DECIDE_LIST_HOST } from './decide-list-host';

/** A list older than this is read again when the person returns to the page. */
const STALE_MS = 60_000;

/** The most important questions, one after the other. */
interface DecideRound {
  readonly ids: readonly string[];
  /** The question the person looked at last. */
  readonly at: string;
}

/**
 * What waits for the person: the list of `GET /api/operator/attention/brief`,
 * their count, and the row of questions the person walks through. An answered
 * item leaves the list at once and stays hidden until the server confirms it is
 * gone. The first list comes from this device when its host keeps one (AGT-5399).
 */
@Injectable({ providedIn: 'root' })
export class DecideListService {
  private readonly http = inject(HttpClient);
  private readonly host = inject(DECIDE_LIST_HOST);
  private readonly answer = signal<DecideAnswer | null>(null);
  /** Occurrence ID to the waiting time it was answered with; a new wait of the same item shows again. */
  private readonly answered = signal<ReadonlyMap<string, string>>(new Map());
  private readonly failure = signal<'error' | 'offline' | null>(null);
  private reading: Promise<void> | null = null;
  /** When the server gave the shown list. */
  private readonly readAt = signal<number | null>(null);
  private readonly fromCopy = signal(false);

  readonly items = computed(() => (this.answer()?.items ?? [])
    .filter(item => this.answered().get(item.occurrenceId) !== item.waitingSince));
  /** The answers of the last seven days; no count and no walk has them. */
  readonly recentAnswers = computed(() => this.answer()?.answers ?? []);
  readonly unread = computed(() => this.answer()?.unread ?? 0);
  /** A read that failed keeps an earlier list on the screen. */
  readonly state = computed(() => this.answer() ? 'ready' : this.failure() ?? 'loading');
  /** How old the shown list is. */
  readonly pageState = computed(() => ({
    at: this.readAt(), fromCopy: this.fromCopy(), failed: this.failure() !== null,
  }));
  /** A push message or a link led to a question that no longer waits; the list says so once (AGT-5447). */
  readonly openedAnswered = signal(false);
  /** The items of the walk that is open, in their order at its start. */
  readonly walk = signal<readonly string[]>([]);
  private readonly started = signal<DecideRound | null>(null);
  /** A round that was stopped and still has questions, with the one it goes on with. */
  readonly round = computed(() => {
    const round = this.started();
    if (!round) return null;
    const waiting = new Set(this.items().map(item => item.occurrenceId));
    const left = round.ids.filter(id => waiting.has(id));
    const next = round.ids.slice(round.ids.indexOf(round.at)).find(id => waiting.has(id)) ?? left[0];
    return next ? { size: round.ids.length, left: left.length, next } : null;
  });
  /** The walk that is open is the round, so the page shows how far it is. */
  readonly inRound = computed(() => this.started()?.ids === this.walk());

  constructor() {
    const onVisible = () => {
      if (document.visibilityState === 'visible' && Date.now() - (this.readAt() ?? 0) > STALE_MS) void this.load();
    };
    document.addEventListener('visibilitychange', onVisible);
    this.host.onReturn(() => void this.load());
    inject(DestroyRef).onDestroy(() => document.removeEventListener('visibilitychange', onVisible));
  }

  /** Read the list; a read that is still running answers every caller. */
  load(): Promise<void> {
    return this.reading ??= this.read().finally(() => { this.reading = null; });
  }

  /** The list as the server has it after an answer: a read that started before it does not count. */
  async reload(): Promise<void> {
    if (this.reading) await this.reading;
    await this.load();
  }

  of(group: DecideGroup): readonly DecideItem[] {
    return this.items().filter(item => item.group === group);
  }

  /** The questions of one document that wait for the person. */
  ofDocument(project: string, documentId: string): readonly DecideItem[] {
    return this.items().filter(item => item.subjectKind === 'dossier' && item.project === project && item.subjectKey === documentId);
  }

  find(occurrenceId: string): DecideItem | null {
    return this.answer()?.items.find(item => item.occurrenceId === occurrenceId) ?? null;
  }

  /** The server's current list is complete and does not have this wait any more. */
  answeredElsewhere(item: DecideItem): boolean {
    const answer = this.answer();
    return !!answer && !this.fromCopy() && answer.unread === 0
      && !answer.items.some(other => other.occurrenceId === item.occurrenceId && other.waitingSince === item.waitingSince);
  }

  /** Walk through the items in the order of the list, from this one on. */
  startWalk(from: DecideItem): void {
    this.walk.set(walkFrom(decideOrder(this.items(), Date.now()), from).map(item => item.occurrenceId));
  }

  /** Start the round over the most important questions, or go on with a stopped one. Answers the question to open. */
  startRound(): string | null {
    const next = this.round()?.next;
    if (!next) {
      const ids = orderedItems(decideOrder(this.items(), Date.now())).slice(0, SHOWN_FIRST).map(item => item.occurrenceId);
      this.started.set(ids.length > 0 ? { ids, at: ids[0] } : null);
    }
    this.walk.set(this.started()?.ids ?? []);
    return next ?? this.started()?.at ?? null;
  }

  /** The person looks at this question of the round. */
  passRound(occurrenceId: string): void {
    if (this.inRound()) this.started.update(round => round && { ...round, at: occurrenceId });
  }

  /** The round is over, also with questions left for later. */
  endRound(): void {
    if (this.inRound()) this.started.set(null);
  }

  /** Walk through the questions of one document only (AGT-5555). */
  startDocumentWalk(project: string, documentId: string): void {
    this.walk.set(this.ofDocument(project, documentId).map(item => item.occurrenceId));
  }

  /** The next item of the walk that still waits, or null at its end. */
  after(occurrenceId: string): string | null {
    const walk = this.walk();
    const waiting = new Set(this.items().map(item => item.occurrenceId));
    return walk.slice(walk.indexOf(occurrenceId) + 1).find(id => waiting.has(id)) ?? null;
  }

  hide(item: DecideItem): void {
    this.answered.update(answered => new Map(answered).set(item.occurrenceId, item.waitingSince));
    this.publish();
  }

  show(item: DecideItem): void {
    this.answered.update(answered => new Map([...answered].filter(([id]) => id !== item.occurrenceId)));
    this.publish();
  }

  /** The server took an answer: the copy forgets the question, so a start without a connection does not ask it again. */
  settle(): void {
    const answer = this.answer();
    if (answer) void this.host.writeCopy({ ...answer, items: this.items() }, this.readAt() ?? Date.now());
  }

  private async read(): Promise<void> {
    if (!this.answer()) this.failure.set(null);
    const request = firstValueFrom(this.http.get<unknown>('/api/operator/attention/brief'));
    const copied = this.answer() ? null : this.showCopy();
    try {
      const answer = readDecideAnswer(await request);
      if (!answer) throw new Error('The answer is not a list.');
      const open = new Set(answer.items.map(item => item.occurrenceId));
      this.answered.update(answered => new Map([...answered].filter(([id]) => open.has(id))));
      this.host.replace(() => this.answer.set(answer));
      this.readAt.set(Date.now());
      this.fromCopy.set(false);
      this.failure.set(null);
      this.settle();
      this.publish();
    } catch (error: unknown) {
      // The copy must not appear after the error.
      await copied;
      if (error instanceof HttpErrorResponse && error.status === 403) {
        this.answer.set(null);
        this.readAt.set(null);
        void this.host.removeCopy();
      }
      this.failure.set(connectionLost(error) ? 'offline' : 'error');
    }
  }

  private async showCopy(): Promise<void> {
    const copy = await this.host.readCopy();
    if (!copy || this.answer()) return;
    this.answer.set(copy.value);
    this.readAt.set(copy.at);
    this.fromCopy.set(true);
    this.publish();
  }

  private publish(): void {
    this.host.showCount(this.of('questions').length + this.of('stuck').length);
  }
}
