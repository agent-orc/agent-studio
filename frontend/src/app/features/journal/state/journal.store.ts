import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
import { firstValueFrom, timeout } from 'rxjs';
import { connectionLost } from '../../../services/server-connection.service';
import type { JournalEntry, JournalFilter, JournalPage, JournalStep } from '../models/journal.model';
import { journalSections } from '../models/journal-text';

const REQUEST_TIMEOUT_MS = 15_000;

type JournalFailure = 'error' | 'offline' | 'denied';

/** Which part of the journal a page shows; null does not filter. */
export interface JournalScope {
  readonly workspace: string | null;
  readonly project: string | null;
}

const EVERYTHING: JournalScope = { workspace: null, project: null };

/** The entries of one open journal page. A page provides its own instance, so nothing outlives it. */
@Injectable()
export class JournalStore {
  private readonly http = inject(HttpClient);
  private readonly list = signal<readonly JournalEntry[] | null>(null);
  private readonly single = signal<JournalEntry | null>(null);
  private readonly next = signal<string | null>(null);
  private readonly failureState = signal<JournalFailure | null>(null);
  private readonly since = signal<string | null>(null);
  private readonly readTime = signal<number | null>(null);
  private readonly now = signal(new Date());
  private scope: JournalScope = EVERYTHING;
  /** Counts the reads of a first page, so an older answer has no effect. */
  private turn = 0;
  private entryTurn = 0;

  readonly filter = signal<JournalFilter>('all');
  readonly steps = signal<readonly JournalStep[] | null>(null);
  readonly unread = signal<readonly string[]>([]);
  readonly loading = signal(false);
  readonly loadingMore = signal(false);
  readonly moreFailed = signal(false);
  readonly entries = this.list.asReadonly();
  readonly failure = this.failureState.asReadonly();
  readonly readAt = this.readTime.asReadonly();
  /** The time of the last read; the days in the list count from it. */
  readonly clock = this.now.asReadonly();
  readonly hasMore = computed(() => this.next() !== null);
  readonly sections = computed(() => journalSections(this.list() ?? [], this.since()));

  /** Records the visit of the person. Without an answer the list has no line "New since your last visit". */
  async visit(): Promise<void> {
    try {
      const visit = await firstValueFrom(this.http.post<{ since: string | null }>('/api/journal/visit', null).pipe(timeout(REQUEST_TIMEOUT_MS)));
      this.since.set(visit.since ?? null);
    } catch { /* The line is missing; the entries do not depend on it. */ }
  }

  show(scope: JournalScope, filter: JournalFilter = this.filter()): Promise<void> {
    if (scope.workspace !== this.scope.workspace || scope.project !== this.scope.project) this.steps.set(null);
    this.scope = scope;
    this.filter.set(filter);
    this.list.set(null);
    this.failureState.set(null);
    return this.load();
  }

  /** Reads the first page again; the shown entries stay until the answer is there. */
  async load(): Promise<void> {
    const turn = ++this.turn;
    this.loading.set(true);
    try {
      const page = await this.read(null);
      if (turn !== this.turn) return;
      this.list.set(page.entries);
      this.next.set(page.next ?? null);
      this.steps.set(page.steps ?? null);
      this.unread.set(page.unread ?? []);
      this.failureState.set(null);
      this.moreFailed.set(false);
      this.loadingMore.set(false);
      this.now.set(new Date());
      this.readTime.set(Date.now());
    } catch (error: unknown) {
      if (turn === this.turn) this.failureState.set(failureOf(error));
    }
    if (turn === this.turn) this.loading.set(false);
  }

  async more(): Promise<void> {
    const before = this.next();
    if (before === null || this.loadingMore()) return;
    const turn = this.turn;
    this.loadingMore.set(true);
    this.moreFailed.set(false);
    try {
      const page = await this.read(before);
      if (turn !== this.turn) return;
      this.list.update(shown => [...shown ?? [], ...page.entries]);
      this.next.set(page.next ?? null);
      if (page.unread) this.unread.update(names => [...new Set([...names, ...page.unread!])]);
    } catch {
      if (turn === this.turn) this.moreFailed.set(true);
    }
    if (turn === this.turn) this.loadingMore.set(false);
  }

  /** An entry of the shown list, or the one {@link open} read. */
  entry(id: string): JournalEntry | null {
    return this.list()?.find(entry => entry.id === id) ?? (this.single()?.id === id ? this.single() : null);
  }

  /** Reads one entry that the shown pages do not have, for an address that names it. Resolves to what is missing. */
  async open(id: string): Promise<JournalFailure | 'missing' | null> {
    const turn = ++this.entryTurn;
    if (this.entry(id)) return null;
    try {
      const entry = await firstValueFrom(this.http.get<JournalEntry>('/api/journal/entry', { params: { id } }).pipe(timeout(REQUEST_TIMEOUT_MS)));
      if (turn === this.entryTurn) this.single.set(entry);
      return null;
    } catch (error: unknown) {
      if (turn !== this.entryTurn) return null;
      return error instanceof HttpErrorResponse && error.status === 404 ? 'missing' : failureOf(error);
    }
  }

  private async read(before: string | null): Promise<JournalPage> {
    const params = Object.fromEntries(Object.entries({
      kind: this.filter() === 'all' ? null : this.filter(), ...this.scope, before,
    }).filter((entry): entry is [string, string] => entry[1] !== null));
    const page = await firstValueFrom(this.http.get<JournalPage>('/api/journal', { params }).pipe(timeout(REQUEST_TIMEOUT_MS)));
    if (!Array.isArray(page?.entries)) throw new Error('The answer is not a page of the journal.');
    return page;
  }
}

function failureOf(error: unknown): JournalFailure {
  if (error instanceof HttpErrorResponse && error.status === 403) return 'denied';
  return connectionLost(error) ? 'offline' : 'error';
}
