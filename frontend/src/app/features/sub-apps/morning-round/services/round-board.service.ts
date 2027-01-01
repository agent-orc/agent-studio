import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, computed, effect, inject, signal, untracked } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { catchError, firstValueFrom, map, of, throwError } from 'rxjs';
import type { RoundBoardMember } from '../../../report-widgets';
import { finishedMembers, type RoundDay, type RoundRun, type RoundSettings } from '../models/round-day';
import { refusalOf, type RoundOutcome, type RoundPlan, type RoundScope } from '../models/round-plan';
import type { RoundProject } from '../models/round-project';
import type { Part } from '../models/round-seat';
import { MorningRoundService } from './morning-round.service';

/** How often a run that is not finished is read again. */
const RUN_POLL_MS = 5_000;

/** The server does not have the route yet, or the person may not read it. */
function isAbsent(error: unknown): boolean {
  return !(error instanceof HttpErrorResponse) || error.status === 404 || error.status === 403;
}

/**
 * The round of the day on the tiles: texts and states, the chosen widgets, the
 * schedule and the run that writes. A route that is absent leaves its part out;
 * one that fails is part of `incomplete`.
 */
@Injectable()
export class RoundBoardService {
  private readonly http = inject(HttpClient);
  private readonly round = inject(MorningRoundService);

  private readonly dayRead = this.read<RoundDay>('', answer => Array.isArray(answer.members));
  private readonly boardRead = this.read<{ members: RoundBoardMember[] }>('/board', answer => Array.isArray(answer.members));
  private readonly settingsRead = this.read<RoundSettings>('/settings', answer => typeof answer.enabled === 'boolean');
  private readonly reads = [this.dayRead, this.boardRead, this.settingsRead];
  private readonly newestRun = signal<RoundRun | null>(null);
  private readonly runRoute = signal(false);
  /** Outdates the answers of an earlier project or an earlier read. */
  private turn = 0;
  private timer: ReturnType<typeof setTimeout> | undefined;

  readonly day = computed(() => this.dayRead.hasValue() ? this.dayRead.value() : null);
  /** The round with the state of its read. */
  readonly dayPart = computed<Part<RoundDay | null>>(() => this.dayRead.status() === 'error' ? { state: 'failed' }
    : this.dayRead.hasValue() ? { state: 'ready', value: this.dayRead.value() } : { state: 'loading' });
  readonly board = computed(() => this.boardRead.hasValue() ? this.boardRead.value()?.members ?? null : null);
  readonly settings = computed(() => this.settingsRead.hasValue() ? this.settingsRead.value() : null);
  /** The texts or the figures are not here yet. */
  readonly loading = computed(() => [this.dayRead, this.boardRead].some(part => part.status() === 'loading'));
  readonly incomplete = computed(() => this.reads.some(part => part.status() === 'error'));
  /** The run that writes now. */
  readonly run = computed(() => {
    const run = this.newestRun();
    return run && !run.finishedAtUtc ? run : null;
  });
  /** The server can start a run. */
  readonly canRun = this.runRoute.asReadonly();

  constructor() {
    effect(() => {
      // Without the widgets of the board the tiles show the live figures.
      if (this.boardRead.status() === 'error' || (this.boardRead.hasValue() && !this.board())) this.round.details.set(true);
    });
    effect(onCleanup => {
      const project = this.round.project();
      this.newestRun.set(null);
      this.runRoute.set(false);
      if (project) untracked(() => void this.readRun(project, true));
      onCleanup(() => this.stop());
    });
    effect(() => {
      if (this.round.rereads() === 0) return;
      untracked(() => {
        this.reload(() => true);
        const project = this.round.project();
        if (project) void this.readRun(project);
      });
    });
  }

  /** Repeats only what failed. */
  retry(): void {
    this.reload(part => part.status() === 'error');
  }

  /** What a run would cost; it starts nothing. */
  plan(scope: RoundScope): Promise<RoundOutcome<RoundPlan>> {
    return this.post<RoundPlan>('/runs/plan', { scope });
  }

  async start(scope: RoundScope, confirmed: readonly string[] | null): Promise<RoundOutcome<unknown>> {
    const project = this.round.project()!;
    const outcome = await this.post<unknown>('/runs', confirmed
      ? { scope: 'members', instanceIds: confirmed, allowOverLimit: true } : { scope });
    if (outcome.kind === 'done' && project === this.round.project()) await this.readRun(project);
    return outcome;
  }

  private async post<T>(route: string, body: object): Promise<RoundOutcome<T>> {
    const project = this.round.project()!;
    try {
      return { kind: 'done', value: await firstValueFrom(this.http.post<T>(this.root(project) + route, body)) };
    } catch (error: unknown) {
      const outcome = refusalOf(error instanceof HttpErrorResponse ? error.error : null);
      // Somebody else started it: the tiles show who writes.
      if (outcome.kind === 'active' && project === this.round.project()) await this.readRun(project);
      return outcome;
    }
  }

  private async readRun(project: RoundProject, first = false): Promise<void> {
    this.stop();
    const turn = this.turn;
    const before = this.newestRun();
    try {
      const answer = await firstValueFrom(this.http.get<RoundRun[]>(`${this.root(project)}/runs`, { params: { limit: 1 } }));
      if (turn !== this.turn) return;
      const run = Array.isArray(answer) ? answer[0] ?? null : null;
      this.newestRun.set(run);
      this.runRoute.set(Array.isArray(answer));
      if (run && !first) this.follow(before, run);
    } catch (error: unknown) {
      if (turn !== this.turn) return;
      // A read that fails once says nothing about the run.
      this.runRoute.set(!isAbsent(error));
    }
    if (this.run()) this.timer = setTimeout(() => void this.readRun(project), RUN_POLL_MS);
  }

  /** Reads what the run changed: the texts after each member, the figures and the weekly balances at its end. */
  private follow(before: RoundRun | null, run: RoundRun): void {
    const same = before?.id === run.id;
    if (run.finishedAtUtc && !(same && before.finishedAtUtc)) this.reload(() => true);
    else if (finishedMembers(run) > (same ? finishedMembers(before) : 0)) this.dayRead.reload();
  }

  private stop(): void {
    this.turn++;
    clearTimeout(this.timer);
  }

  private reload(which: (part: { status(): string }) => boolean): void {
    for (const part of this.reads) if (which(part)) part.reload();
  }

  private read<T>(route: string, valid: (answer: T) => boolean) {
    return rxResource({
      params: () => this.round.project() ?? undefined,
      stream: ({ params }) => this.http.get<T>(this.root(params) + route).pipe(
        map(answer => {
          if (!answer || !valid(answer)) throw new Error('The answer has another shape.');
          return answer as T | null;
        }),
        catchError((error: unknown) => error instanceof HttpErrorResponse && isAbsent(error) ? of(null) : throwError(() => error))),
    });
  }

  private root(project: RoundProject): string {
    return `/api/projects/${encodeURIComponent(project.name)}/morning-round`;
  }
}
