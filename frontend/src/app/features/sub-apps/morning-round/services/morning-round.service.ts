import { HttpClient, HttpErrorResponse, HttpParams } from '@angular/common/http';
import { DestroyRef, Injectable, computed, effect, inject, signal, untracked } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { catchError, concatMap, first, forkJoin, map, of, range, throwError, type Observable } from 'rxjs';
import { NowTickService } from '../../../../services/now-tick.service';
import { TaskService } from '../../../../services/task.service';
import { readStoredWorkspaceScope } from '../../../../services/workspace-scope.service';
import { DecideListService } from '../../../decide';
import type { RoundBoard } from '../../../report-widgets';
import {
  MAX_ROWS, bugsFigure, deploysFigure, environmentsFigure, questionsFigure, quotaFigure, reviewFigure,
  type BugsAnswer, type CycleTimeAnswer, type DeployRunPage, type FigureId, type LiveFigure, type OperationsAnswer, type QuotaAnswer, type RoundFigure,
} from '../models/round-figures';
import { SETUP, roundSubPath } from '../models/round-address';
import { dayBefore, entryOf, localDay } from '../models/round-page';
import { findRoundProject, roundProjects, type RoundProject } from '../models/round-project';
import type { RoundAnswer, RoundRun, RoundStoredText } from '../models/round-record';
import { ROUND_ROLES, type RoundRole } from '../models/round-role';
import type { Part, RoundMember, RoundSeat } from '../models/round-seat';
import { idOf, latestReport, memberOf, nameOf, type RoundInstance, type RoundReportRecord } from '../models/round-team';
import { DAY_MS } from '../models/round-text';

/** Answers older than this are read again when the person returns to the page. */
const STALE_MS = 60_000;
/** While a member writes, its new report is looked for this often. */
const WRITING_MS = 30_000;
/** The last text of a member is looked for in the rounds of so many earlier days. */
const EARLIER_DAYS = 7;

interface PartSource<T> {
  hasValue(): boolean;
  value(): T | undefined;
  status(): string;
}

function partOf<S, T>(source: PartSource<S>, project: (value: S) => T): Part<T> {
  if (source.status() === 'error') return { state: 'failed' };
  return source.hasValue() ? { state: 'ready', value: project(source.value() as S) } : { state: 'loading' };
}

/** An answer of another shape, such as an error page, is a failed read. */
function list<T>(value: readonly T[]): readonly T[] {
  if (!Array.isArray(value)) throw new Error('The answer is not a list.');
  return value;
}

function live(figure: RoundFigure): LiveFigure {
  return { ...figure, readAt: Date.now() };
}

/** The answers with one entry per member. */
function withMembers<T extends { readonly members: readonly unknown[] }>(answer: T): T {
  list(answer?.members);
  return answer;
}

/** The data of the morning round for one project. It only reads, and every part loads on its own. */
@Injectable()
export class MorningRoundService {
  private readonly http = inject(HttpClient);
  private readonly tasks = inject(TaskService);
  private readonly list = inject(DecideListService);
  private readonly now = inject(NowTickService).now;
  private readAt = Date.now();

  /** False until the page around it may be shown; nothing is read then. */
  readonly open = signal(false);
  /**
   * Whether the live figures are read. The overview of a project leaves them
   * out while the board has the figures.
   */
  readonly details = signal(true);
  /** Counts how often everything was read again; other reads of the page follow it. */
  readonly rereads = signal(0);

  /** The project shown; null until the address names one. */
  readonly project = signal<RoundProject | null>(null);

  readonly projects = rxResource({
    params: () => this.open() || undefined,
    stream: () => this.tasks.getRegistryWorkspaces().pipe(map(workspaces => roundProjects(list(workspaces), readStoredWorkspaceScope()))),
  });
  /** A project has the name of the page "Schedule and skills", so the address of that page names its project. */
  private readonly setupTaken = computed(() => this.projects.hasValue() && findRoundProject(this.projects.value(), SETUP) !== null);
  private readonly instances = this.read(project =>
    this.http.get<RoundInstance[]>(`${this.team(project)}/instances`, { params: { projectId: project.id } }).pipe(map(list)));
  private readonly reports = this.read(project =>
    this.http.get<RoundReportRecord[]>(`${this.team(project)}/reports`).pipe(map(list)));
  private readonly figures = {
    deploys: this.readDetail(project => forkJoin([this.deploys(project, 'succeeded'), this.deploys(project, 'failed')])
      .pipe(map(([succeeded, failed]) => live(deploysFigure(succeeded, failed, project, Date.now()))))),
    environments: this.readDetail(project => this.http.get<OperationsAnswer>(`${this.root(project)}/deploy/operations`)
      .pipe(map(answer => live(environmentsFigure(answer, project))))),
    bugs: this.readDetail(project => this.http.get<BugsAnswer>(`${this.root(project)}/bugs`, {
      // The server counts bugs per UTC day.
      params: { from: new Date(Date.now() - 7 * DAY_MS).toISOString().slice(0, 10), to: new Date().toISOString().slice(0, 10) },
    }).pipe(map(answer => live(bugsFigure(answer, project))))),
    review: this.readDetail(project => this.http.get<CycleTimeAnswer>(`${this.root(project)}/cycle-time`, { params: { window: '7d' } })
      .pipe(map(answer => live(reviewFigure(answer, project))))),
    quota: this.readDetail(project => this.http.get<QuotaAnswer>('/api/usage/cockpit', { params: { workspaceId: project.workspaceId } })
      .pipe(map(answer => live(quotaFigure(answer, Date.now()))))),
  } satisfies Record<Exclude<FigureId, 'questions'>, unknown>;
  /** Counted from the list the decisions of the round stand on, so both agree. */
  private readonly questions = computed<Part<LiveFigure>>(() => {
    const project = this.project();
    const state = this.list.state();
    if (!project || state === 'loading') return { state: 'loading' };
    return state === 'ready' ? { state: 'ready', value: { ...questionsFigure(this.list.items(), this.list.unread(), project, this.now()), readAt: this.now() } } : { state: 'failed' };
  });
  private readonly parts = [this.instances, this.reports, ...Object.values(this.figures)];

  /** True once a page of a member was opened: the tiles of the first page have their own reads in `RoundBoardService`. */
  private readonly inReports = signal(false);
  private readonly round = this.read(project => this.http.get<RoundAnswer>(`${this.root(project)}/morning-round`).pipe(map(withMembers)), this.inReports);
  private readonly boardRead = this.read(project => this.http.get<RoundBoard>(`${this.root(project)}/morning-round/board`).pipe(map(withMembers)), this.inReports);
  /** Null while this Studio has no such route. */
  private readonly runReads = this.read(project => this.http.get<readonly RoundRun[]>(`${this.root(project)}/morning-round/runs`, { params: { limit: 20 } })
    .pipe(map(list), catchError((error: unknown) => error instanceof HttpErrorResponse && error.status === 404 ? of(null) : throwError(() => error))), this.inReports);
  private readonly reportParts = [this.round, this.boardRead, this.runReads];
  /** The newest round; its date is null without one. */
  readonly texts = computed<Part<RoundAnswer>>(() => partOf(this.round, answer => answer));
  readonly board = computed<Part<RoundBoard>>(() => partOf(this.boardRead, answer => answer));
  readonly runs = computed<Part<readonly RoundRun[] | null>>(() => partOf(this.runReads, runs => runs));
  /** The day of the project's workspace, or of this device until the board says it. */
  readonly today = computed(() => {
    const board = this.board();
    return board.state === 'ready' ? board.value.date : localDay(new Date(this.now()));
  });
  private readonly writing = computed(() => {
    const runs = this.runs();
    const texts = this.texts();
    return runs.state === 'ready' && !!runs.value?.some(run => run.finishedAtUtc === null)
      || texts.state === 'ready' && (texts.value.date ?? '') >= this.today() && texts.value.members.some(entry => entry.state === 'running');
  });
  private textsAt = 0;

  readonly seats = computed<readonly RoundSeat[]>(() => {
    const project = this.project();
    return project ? ROUND_ROLES.map(role => ({
      role, figure: role.figure === 'questions' ? this.questions() : partOf(this.figures[role.figure], figure => figure),
      member: partOf(this.instances, instances => this.member(role, project, instances)),
    })) : [];
  });
  /** Instance of the member on the page of each role; null while nobody holds it or the team is not read. */
  readonly holders = computed<ReadonlyMap<string, string | null>>(() => {
    const project = this.project();
    const instances = this.instances.hasValue() ? this.instances.value() : [];
    return new Map(project ? ROUND_ROLES.map(role => {
      const instance = memberOf(role, project, instances);
      return [role.id, instance && idOf(instance)];
    }) : []);
  });
  /** True when a part did not load; "Try again" reads those parts again. */
  readonly incomplete = computed(() => this.list.pageState().failed || this.parts.some(part => part.status() === 'error'));

  constructor() {
    effect(() => {
      if (this.open() && this.project()) untracked(() => void this.list.load());
    });
    effect(() => {
      const now = this.now();
      if (!this.writing() || now - this.textsAt < WRITING_MS) return;
      const first = this.textsAt === 0;
      this.textsAt = now;
      if (!first) untracked(() => { this.round.reload(); this.runReads.reload(); });
    });
    const onVisible = () => {
      // The list of questions looks after itself.
      if (document.visibilityState === 'visible' && Date.now() - this.readAt > STALE_MS) this.refresh();
    };
    document.addEventListener('visibilitychange', onVisible);
    inject(DestroyRef).onDestroy(() => document.removeEventListener('visibilitychange', onVisible));
  }

  /** Read everything but the questions again. */
  refresh(): void {
    this.reload(() => true);
    this.rereads.update(count => count + 1);
  }

  retry(): void {
    if (this.list.pageState().failed) void this.list.load();
    this.reload(part => part.status() === 'error');
  }

  /** The complete address of a page of a project. */
  subPath(project: RoundProject, page: string, member: string | null = null): string[] {
    return roundSubPath(project.segment, page, member, this.setupTaken());
  }

  /** Read what the pages of the members need. */
  openReports(): void {
    this.inReports.set(true);
  }

  /** The newest text a member wrote in the days before a round, or null. */
  earlierText(project: RoundProject, instanceId: string, before: string): Observable<RoundStoredText | null> {
    return range(1, EARLIER_DAYS).pipe(
      concatMap(days => this.http.get<RoundAnswer>(`${this.root(project)}/morning-round`, { params: { date: dayBefore(before, days) } })),
      map(answer => entryOf(withMembers(answer), instanceId)?.text ?? null),
      first(text => text !== null, null));
  }

  private reload(which: (part: { status(): string }) => boolean): void {
    this.readAt = Date.now();
    for (const part of [...this.parts, ...this.reportParts]) if (which(part)) part.reload();
  }

  private member(role: RoundRole, project: RoundProject, instances: readonly RoundInstance[]): RoundMember | null {
    const instance = memberOf(role, project, instances);
    return instance && {
      id: idOf(instance), name: nameOf(instance, role),
      line: instance.presentation?.line ?? null, portraitUrl: instance.presentation?.portraitUrl ?? null,
      report: partOf(this.reports, reports => latestReport(instance, reports, this.now())),
    };
  }

  private read<T>(stream: (project: RoundProject) => Observable<T>, wanted: () => boolean = () => true) {
    return rxResource({ params: () => this.open() && wanted() ? this.project() ?? undefined : undefined, stream: ({ params }) => stream(params) });
  }

  private readDetail<T>(stream: (project: RoundProject) => Observable<T>) {
    return this.read(stream, this.details);
  }

  private root(project: RoundProject): string {
    return `/api/projects/${encodeURIComponent(project.name)}`;
  }

  private team(project: RoundProject): string {
    return `/api/workspaces/${encodeURIComponent(project.workspaceId)}/team-members`;
  }

  /** The newest runs in one final state; `total` counts all of them. */
  private deploys(project: RoundProject, state: 'succeeded' | 'failed'): Observable<DeployRunPage> {
    const params = new HttpParams().set('state', state).set('sinceUtc', new Date(Date.now() - 7 * DAY_MS).toISOString()).set('limit', MAX_ROWS);
    return this.http.get<DeployRunPage>(`${this.root(project)}/deploy/deployments/page`, { params });
  }
}
