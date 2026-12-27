import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { DestroyRef, Injectable, computed, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { readDecideAnswer, type DecideAnswer, type DecideGroup, type DecideItem } from '../models/decide-item';
import { MobileBadgesService } from './mobile-badges.service';

/** A list older than this is read again when the person returns to the phone. */
const STALE_MS = 60_000;

/** An answer the server did not take after the person had left its question. */
export interface DecideFailure {
  readonly item: DecideItem;
  readonly message: string;
}

/**
 * What waits for the person: the list of `GET /api/operator/attention/brief`,
 * the count on the Decide tab, and the row of questions the person walks
 * through. An answered item leaves the list at once and stays hidden until the
 * server confirms it is gone.
 */
@Injectable({ providedIn: 'root' })
export class DecideListService {
  private readonly http = inject(HttpClient);
  private readonly badges = inject(MobileBadgesService);
  private readonly answer = signal<DecideAnswer | null>(null);
  /** Occurrence ID to the waiting time it was answered with; a new wait of the same item shows again. */
  private readonly answered = signal<ReadonlyMap<string, string>>(new Map());
  private readonly failure = signal<'error' | 'offline' | null>(null);
  private reading: Promise<void> | null = null;
  private readAt = 0;

  readonly items = computed(() => (this.answer()?.items ?? [])
    .filter(item => this.answered().get(item.occurrenceId) !== item.waitingSince));
  readonly unread = computed(() => this.answer()?.unread ?? 0);
  /** A read that failed keeps an earlier list on the screen. */
  readonly state = computed(() => this.answer() ? 'ready' : this.failure() ?? 'loading');
  readonly group = signal<DecideGroup>('questions');
  /** The items of the walk that is open, in their order at its start. */
  readonly walk = signal<readonly string[]>([]);
  readonly failures = signal<readonly DecideFailure[]>([]);

  constructor() {
    const onVisible = () => {
      if (document.visibilityState === 'visible' && Date.now() - this.readAt > STALE_MS) void this.load();
    };
    document.addEventListener('visibilitychange', onVisible);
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

  find(occurrenceId: string): DecideItem | null {
    return this.answer()?.items.find(item => item.occurrenceId === occurrenceId) ?? null;
  }

  /** Walk through the items of a group as the list shows them now. */
  startWalk(group: DecideGroup): readonly DecideItem[] {
    const items = this.of(group);
    this.walk.set(items.map(item => item.occurrenceId));
    return items;
  }

  /** The next item of the walk that still waits, or null at its end. */
  after(occurrenceId: string): string | null {
    const walk = this.walk();
    const waiting = new Set(this.items().map(item => item.occurrenceId));
    return walk.slice(walk.indexOf(occurrenceId) + 1).find(id => waiting.has(id)) ?? null;
  }

  hide(item: DecideItem): void {
    this.answered.update(answered => new Map(answered).set(item.occurrenceId, item.waitingSince));
    this.failures.update(failures => failures.filter(failure => failure.item.occurrenceId !== item.occurrenceId));
    this.publish();
  }

  show(item: DecideItem): void {
    this.answered.update(answered => new Map([...answered].filter(([id]) => id !== item.occurrenceId)));
    this.publish();
  }

  fail(item: DecideItem, message: string): void {
    this.failures.update(failures => [...failures.filter(failure => failure.item.occurrenceId !== item.occurrenceId), { item, message }]);
  }

  private async read(): Promise<void> {
    this.failure.set(null);
    try {
      const answer = readDecideAnswer(await firstValueFrom(this.http.get<unknown>('/api/operator/attention/brief')));
      if (!answer) throw new Error('The answer is not a list.');
      const open = new Set(answer.items.map(item => item.occurrenceId));
      this.answered.update(answered => new Map([...answered].filter(([id]) => open.has(id))));
      this.answer.set(answer);
      this.readAt = Date.now();
      this.publish();
    } catch (error: unknown) {
      this.failure.set(error instanceof HttpErrorResponse && error.status === 0 && !navigator.onLine ? 'offline' : 'error');
    }
  }

  private publish(): void {
    this.badges.set('decide', this.of('questions').length + this.of('stuck').length);
  }
}
