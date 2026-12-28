import { HttpClient } from '@angular/common/http';
import { DestroyRef, Injectable, computed, inject, signal } from '@angular/core';
import { catchError, firstValueFrom, of } from 'rxjs';

const POLL_MS = 1000;
/** Failed reads in a row after which a lookup counts as lost. */
const MAX_FAILED_READS = 5;

export interface LookupResult {
  /** The sentence for the voice. */
  readonly spoken: string;
  readonly text: string;
  readonly sources: readonly string[];
  readonly mark: 'proven' | 'derived' | 'unknown';
}

/** One question to the strong model of the member, as the page shows it. */
export interface VoiceLookup {
  readonly key: number;
  readonly question: string;
  readonly model: string | null;
  readonly state: 'checking' | 'done' | 'stopped' | 'failed';
  readonly startedAt: number;
  readonly endedAt: number | null;
  readonly step: string | null;
  readonly stopping: boolean;
  readonly result: LookupResult | null;
  readonly error: string | null;
}

/** The body of `POST /api/runner/project:{project}/orchestrator-chat/lookups` (AGT-5519). */
export interface LookupQuestion {
  readonly question: string;
  readonly recipient: { readonly instanceId: string };
  readonly place: { readonly pageRef: string; readonly pageTitle: string; readonly pageExcerpt: string };
  readonly recent: readonly { readonly role: 'user' | 'orchestrator'; readonly text: string }[];
}

interface EventPage {
  readonly status: string;
  readonly events: readonly {
    readonly type: string;
    readonly seq: number;
    readonly label?: string | null;
    readonly stepId?: string | null;
    readonly error?: string | null;
    readonly lookup?: LookupResult | null;
  }[];
}

const ENDS: Readonly<Record<string, VoiceLookup['state']>> = { 'turn.finished': 'done', 'turn.stopped': 'stopped', 'turn.failed': 'failed' };

/** The message of a refused request; the server words it for the person. */
export function refusalOf(failure: unknown, fallback: string): string {
  const message = (failure as { error?: { error?: unknown } } | null)?.error?.error;
  return typeof message === 'string' && message ? message : fallback;
}

/** Starts lookups, follows their steps and stops them. */
@Injectable()
export class VoiceLookups {
  private readonly http = inject(HttpClient);
  /** The address of each lookup the server has accepted. */
  private readonly addresses = new Map<number, string>();
  private readonly rows = signal<readonly VoiceLookup[]>([]);
  private lastKey = 0;

  /** The newest question first. */
  readonly all = this.rows.asReadonly();
  readonly running = computed(() => this.rows().some(row => row.state === 'checking'));

  constructor() {
    inject(DestroyRef).onDestroy(() => this.clear());
  }

  /** Runs one lookup to its end; the answer is null when the page let go of it before. */
  async run(project: string, question: LookupQuestion, model: string | null): Promise<VoiceLookup | null> {
    const key = ++this.lastKey;
    this.rows.update(rows => [{
      key, question: question.question, model, state: 'checking', startedAt: Date.now(), endedAt: null,
      step: null, stopping: false, result: null, error: null,
    }, ...rows]);
    const lookups = `/api/runner/project:${encodeURIComponent(project)}/orchestrator-chat/lookups`;
    try {
      const { turnId } = await firstValueFrom(this.http.post<{ turnId: string }>(lookups, question));
      const address = `${lookups}/${encodeURIComponent(turnId)}`;
      this.addresses.set(key, address);
      const row = this.row(key);
      // The page changed, or the person pressed Stop, before the server knew the lookup.
      if (!row) this.requestStop(address);
      else if (row.stopping) this.stop(key);
      await this.follow(key, address);
    } catch (failure) {
      this.end(key, 'failed', { error: refusalOf(failure, 'The lookup could not be started.') });
    }
    this.addresses.delete(key);
    return this.row(key);
  }

  stop(key: number): void {
    this.change(key, { stopping: true });
    const address = this.addresses.get(key);
    if (address) this.requestStop(address, () => this.change(key, { stopping: false }));
  }

  /** Empties the list and stops what still runs. */
  clear(): void {
    for (const address of this.addresses.values()) this.requestStop(address);
    this.addresses.clear();
    this.rows.set([]);
  }

  private async follow(key: number, address: string): Promise<void> {
    const steps = new Map<string, string>();
    let after = 0;
    let failedReads = 0;
    while (this.row(key)) {
      const page = await firstValueFrom(this.http.get<EventPage>(`${address}/events`, { params: { after } })
        .pipe(catchError(() => of(null))));
      failedReads = page ? 0 : failedReads + 1;
      if (failedReads === MAX_FAILED_READS) return this.end(key, 'failed', { error: 'The lookup could not be followed.' });
      for (const event of page?.events ?? []) {
        after = Math.max(after, event.seq);
        const end = ENDS[event.type];
        if (end === 'done' && !event.lookup) return this.end(key, 'failed', { error: 'The lookup brought no result.' });
        if (end) return this.end(key, end, { result: event.lookup ?? null, error: event.error ?? null });
        if (event.type === 'step.started' && event.stepId) steps.set(event.stepId, event.label ?? '');
        if (event.type === 'step.completed' && event.stepId) steps.delete(event.stepId);
      }
      if (page && page.status !== 'running') return this.end(key, 'failed', { error: 'The lookup ended without a result.' });
      this.change(key, { step: [...steps.values()].at(-1) || null });
      await new Promise(resolve => setTimeout(resolve, POLL_MS));
    }
  }

  private requestStop(address: string, failed?: () => void): void {
    this.http.post(`${address}/stop`, null).subscribe({ error: () => failed?.() });
  }

  private end(key: number, state: VoiceLookup['state'], change: Partial<VoiceLookup>): void {
    this.change(key, { ...change, state, endedAt: Date.now(), step: null, stopping: false });
  }

  private row(key: number): VoiceLookup | null {
    return this.rows().find(row => row.key === key) ?? null;
  }

  private change(key: number, change: Partial<VoiceLookup>): void {
    this.rows.update(rows => rows.map(row => row.key === key ? { ...row, ...change } : row));
  }
}
