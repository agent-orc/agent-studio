import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { connectionLost } from '../../../services/server-connection.service';
import { readEpisodeList, type EpisodeDetail, type EpisodeList } from '../models/listen';
import type { MobilePageState } from '../models/state-line';
import { DeviceCopyStore } from './device-copy.store';
import { MobileScrollService } from './mobile-scroll.service';
import { onPersonGone } from './person';

const URL = '/api/operator/daily-update/episodes';

type Details = Readonly<Record<string, EpisodeDetail>>;

/** The episodes as this device keeps them: the list, and the ones that were opened. */
interface CopiedEpisodes {
  readonly list: EpisodeList;
  readonly details: Details;
}

/** The episodes of the daily update: the list of the last days and one episode with its text. */
@Injectable({ providedIn: 'root' })
export class ListenService {
  private readonly http = inject(HttpClient);
  private readonly copy = inject(DeviceCopyStore);
  private readonly scroll = inject(MobileScrollService);
  private readonly answer = signal<EpisodeList | null>(null);
  private readonly details = signal<Details>({});
  private readonly failure = signal<'error' | 'offline' | 'denied' | null>(null);
  private readonly readAt = signal<number | null>(null);
  private readonly fromCopy = signal(false);
  private reading: Promise<void> | null = null;
  /** Counts how often the episodes were forgotten, so a read that started before has no effect. */
  private turn = 0;

  readonly list = this.answer.asReadonly();
  /** A read that failed keeps an earlier list on the screen. */
  readonly state = computed(() => this.answer() ? 'ready' : this.failure() ?? 'loading');
  readonly pageState = computed<MobilePageState>(() => ({ at: this.readAt(), fromCopy: this.fromCopy(), failed: this.failure() !== null }));

  constructor() {
    onPersonGone(() => this.forget());
  }

  /** Read the list; a read that is still running answers every caller. */
  load(): Promise<void> {
    if (this.reading) return this.reading;
    const reading = this.read(this.turn).finally(() => { if (this.reading === reading) this.reading = null; });
    return this.reading = reading;
  }

  detail(id: string): EpisodeDetail | null {
    return this.details()[id] ?? null;
  }

  /** Read one episode. Throws when it cannot be read; an earlier answer stays in {@link detail}. */
  async loadDetail(id: string): Promise<EpisodeDetail> {
    const turn = this.turn;
    const detail = await firstValueFrom(this.http.get<EpisodeDetail>(`${URL}/${encodeURIComponent(id)}`));
    if (!Array.isArray(detail?.chapters)) throw new Error('The answer is not an episode.');
    if (turn === this.turn) {
      this.details.update(details => ({ ...details, [id]: detail }));
      this.keep();
    }
    return detail;
  }

  private async read(turn: number): Promise<void> {
    if (!this.answer()) this.failure.set(null);
    const request = firstValueFrom(this.http.get<unknown>(URL));
    const copied = this.answer() ? null : this.showCopy(turn);
    try {
      const list = readEpisodeList(await request);
      if (!list) throw new Error('The answer is not a list of episodes.');
      // The copy's episodes must not replace the ones of this answer.
      await copied;
      if (turn !== this.turn) return;
      const known = new Set(list.episodes.map(episode => episode.id));
      this.scroll.keep(() => this.answer.set(list));
      this.details.update(details => Object.fromEntries(Object.entries(details).filter(([id]) => known.has(id))));
      this.readAt.set(Date.now());
      this.fromCopy.set(false);
      this.failure.set(null);
      this.keep();
    } catch (error: unknown) {
      await copied;
      if (turn !== this.turn) return;
      if (error instanceof HttpErrorResponse && error.status === 403) {
        this.forget();
        void this.copy.remove('listen');
        this.failure.set('denied');
        return;
      }
      this.failure.set(connectionLost(error) ? 'offline' : 'error');
    }
  }

  private keep(): void {
    const list = this.answer();
    // An episode opened directly is kept with the list.
    if (list && !this.fromCopy()) void this.copy.write('listen', { list, details: this.details() } satisfies CopiedEpisodes, this.readAt() ?? Date.now());
  }

  private async showCopy(turn: number): Promise<void> {
    const copy = await this.copy.read<CopiedEpisodes>('listen');
    if (!copy || turn !== this.turn || this.answer()) return;
    this.details.update(details => ({ ...copy.value.details, ...details }));
    this.answer.set(copy.value.list);
    this.readAt.set(copy.at);
    this.fromCopy.set(true);
  }

  private forget(): void {
    ++this.turn;
    this.reading = null;
    this.answer.set(null);
    this.details.set({});
    this.readAt.set(null);
    this.fromCopy.set(false);
    this.failure.set(null);
  }
}
