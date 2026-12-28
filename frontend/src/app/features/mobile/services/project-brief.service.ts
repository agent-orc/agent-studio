import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
import { firstValueFrom, timeout } from 'rxjs';
import { connectionLost } from '../../../services/server-connection.service';
import { readProjectsBrief, type BriefProject, type ProjectsBrief } from '../models/project-brief';
import type { MobilePageState } from '../models/state-line';
import { DeviceCopyStore } from './device-copy.store';
import { MobileScrollService } from './mobile-scroll.service';
import { onPersonGone } from './person';

/** The server measures every five minutes. */
const PROJECTS_REFRESH_MS = 5 * 60_000;
/** The ages on the page move once a minute. */
const CLOCK_MS = 60_000;
const REQUEST_TIMEOUT_MS = 15_000;

/**
 * How every project is doing: `GET /api/operator/projects/brief` (AGT-5590).
 * The pages Projects and Today share the answer. The first one comes from this
 * device when it has one; a failed read keeps the last answer.
 */
@Injectable({ providedIn: 'root' })
export class ProjectBriefService {
  private readonly http = inject(HttpClient);
  private readonly copy = inject(DeviceCopyStore);
  private readonly scroll = inject(MobileScrollService);
  private readonly answer = signal<ProjectsBrief | null>(null);
  /** `absent`: this person or this server has no numbers of projects. */
  private readonly failure = signal<'error' | 'offline' | 'absent' | null>(null);
  private readonly readAt = signal<number | null>(null);
  private readonly fromCopy = signal(false);
  private readonly clockState = signal(Date.now());
  private reading: Promise<void> | null = null;
  /** Counts how often the answer was forgotten, so a read that started before has no effect. */
  private turn = 0;

  readonly brief = this.answer.asReadonly();
  readonly clock = this.clockState.asReadonly();
  /** A read that failed keeps an earlier answer on the screen. */
  readonly state = computed(() => this.answer() ? 'ready' : this.failure() ?? 'loading');
  readonly pageState = computed<MobilePageState>(() => ({ at: this.readAt(), fromCopy: this.fromCopy(), failed: this.failure() !== null }));

  constructor() {
    onPersonGone(() => {
      ++this.turn;
      this.reading = null;
      this.show(null, null, false);
      this.failure.set(null);
    });
  }

  /** Keeps the answer fresh while a page is open and visible; returns the function that stops it. */
  watch(): () => void {
    let timer: ReturnType<typeof setInterval> | undefined;
    const follow = () => {
      clearInterval(timer);
      if (document.visibilityState === 'hidden') return;
      this.refreshOld();
      timer = setInterval(() => this.refreshOld(), CLOCK_MS);
    };
    follow();
    document.addEventListener('visibilitychange', follow);
    return () => {
      clearInterval(timer);
      document.removeEventListener('visibilitychange', follow);
    };
  }

  /** Ask now; a read that is still running answers every caller. */
  load(): Promise<void> {
    if (this.reading) return this.reading;
    const reading = this.read(this.turn).finally(() => { if (this.reading === reading) this.reading = null; });
    return this.reading = reading;
  }

  /** Store what success means for a project. Resolves to the sentence to show when it did not work, else to null. */
  async choose(project: BriefProject, id: string, target: number): Promise<string | null> {
    try {
      await firstValueFrom(this.http.put(`/api/projects/${encodeURIComponent(project.id)}/success-measure`, { id, target }));
    } catch (error: unknown) {
      const status = error instanceof HttpErrorResponse ? error.status : -1;
      return connectionLost(error) ? 'There is no connection. The choice may not be saved.'
        : status === 403 ? 'You do not have the right to choose the measure.' : 'The choice was not saved. Please try again.';
    }
    // A read that started before the choice does not count.
    if (this.reading) await this.reading;
    await this.load();
    return this.failure() === null ? null : 'The choice is saved, but the page could not refresh. It shows when the page loads again.';
  }

  /** The workspace of a project by its id or name, for an address that names only the project. */
  async workspaceOf(project: string): Promise<string | null> {
    if (!this.answer()) await this.load();
    return this.answer()?.projects.find(entry => entry.id === project || entry.name === project)?.workspace ?? null;
  }

  private refreshOld(): void {
    this.clockState.set(Date.now());
    const at = this.readAt();
    if (at === null || this.fromCopy() || this.failure() !== null || Date.now() - at >= PROJECTS_REFRESH_MS) void this.load();
  }

  private async read(turn: number): Promise<void> {
    if (!this.answer()) this.failure.set(null);
    const request = firstValueFrom(this.http.get<unknown>('/api/operator/projects/brief').pipe(timeout(REQUEST_TIMEOUT_MS)));
    const copied = this.answer() ? null : this.showCopy(turn);
    try {
      const brief = readProjectsBrief(await request);
      if (!brief) throw new Error('The answer is not the state of the projects.');
      if (turn !== this.turn) return;
      const now = Date.now();
      this.scroll.keep(() => this.show(brief, now, false));
      this.failure.set(null);
      void this.copy.write('projects', brief, now);
    } catch (error: unknown) {
      // The copy must not appear after the error.
      await copied;
      if (turn !== this.turn) return;
      const absent = error instanceof HttpErrorResponse && [403, 404].includes(error.status);
      if (absent) {
        this.show(null, null, false);
        void this.copy.remove('projects');
      }
      this.failure.set(absent ? 'absent' : connectionLost(error) ? 'offline' : 'error');
    }
    this.clockState.set(Date.now());
  }

  private show(brief: ProjectsBrief | null, at: number | null, fromCopy: boolean): void {
    this.answer.set(brief);
    this.readAt.set(at);
    this.fromCopy.set(fromCopy);
  }

  private async showCopy(turn: number): Promise<void> {
    const copy = await this.copy.read<ProjectsBrief>('projects');
    if (copy && turn === this.turn && !this.answer()) this.show(copy.value, copy.at, true);
  }
}
