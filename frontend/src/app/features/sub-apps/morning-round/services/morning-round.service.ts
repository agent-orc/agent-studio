import { HttpClient, HttpParams } from '@angular/common/http';
import { DestroyRef, Injectable, computed, effect, inject, signal, untracked } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { forkJoin, map, type Observable } from 'rxjs';
import type { GoalList } from '../../../../models/project-goals.model';
import { NowTickService } from '../../../../services/now-tick.service';
import { ProjectGoalsService } from '../../../../services/project-goals.service';
import { TaskService } from '../../../../services/task.service';
import { readStoredWorkspaceScope } from '../../../../services/workspace-scope.service';
import { DecideListService } from '../../../decide';
import {
  MAX_ROWS, bugsFigure, deploysFigure, environmentsFigure, questionsFigure, quotaFigure, reviewFigure,
  type BugsAnswer, type CycleTimeAnswer, type DeployRunPage, type FigureId, type OperationsAnswer, type QuotaAnswer, type RoundFigure,
} from '../models/round-figures';
import { roundProjects, type RoundProject } from '../models/round-project';
import { ROUND_ROLES, type RoundRole } from '../models/round-role';
import type { Part, RoundMember, RoundSeat } from '../models/round-seat';
import { goalsOf, latestReport, memberOf, nameOf, type RoundInstance, type RoundReportRecord } from '../models/round-team';
import { DAY_MS } from '../models/round-text';

/** Answers older than this are read again when the person returns to the page. */
const STALE_MS = 60_000;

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

/** The data of the morning round for one project. It only reads, and every part loads on its own. */
@Injectable()
export class MorningRoundService {
  private readonly http = inject(HttpClient);
  private readonly tasks = inject(TaskService);
  private readonly goalReads = inject(ProjectGoalsService);
  private readonly list = inject(DecideListService);
  private readonly now = inject(NowTickService).now;
  private readAt = Date.now();

  /**
   * Whether the live figures and the goals are read. The overview of a project
   * leaves them out while the board has the figures.
   */
  readonly details = signal(true);
  /** Counts how often everything was read again; other reads of the page follow it. */
  readonly rereads = signal(0);

  /** The project shown; null until the address names one. */
  readonly project = signal<RoundProject | null>(null);

  readonly projects = rxResource({
    stream: () => this.tasks.getRegistryWorkspaces().pipe(map(workspaces => roundProjects(list(workspaces), readStoredWorkspaceScope()))),
  });
  private readonly instances = this.read(project =>
    this.http.get<RoundInstance[]>(`${this.team(project)}/instances`).pipe(map(list)));
  private readonly reports = this.read(project =>
    this.http.get<RoundReportRecord[]>(`${this.team(project)}/reports`).pipe(map(list)));
  private readonly goals = this.readDetail(project =>
    this.goalReads.list(project.name).pipe(map((goals: GoalList) => list(goals.items))));
  private readonly figures = {
    deploys: this.readDetail(project => forkJoin([this.deploys(project, 'succeeded'), this.deploys(project, 'failed')])
      .pipe(map(([succeeded, failed]) => deploysFigure(succeeded, failed, project, Date.now())))),
    environments: this.readDetail(project => this.http.get<OperationsAnswer>(`${this.root(project)}/deploy/operations`)
      .pipe(map(answer => environmentsFigure(answer, project)))),
    bugs: this.readDetail(project => this.http.get<BugsAnswer>(`${this.root(project)}/bugs`, {
      // The server counts bugs per UTC day.
      params: { from: new Date(Date.now() - 7 * DAY_MS).toISOString().slice(0, 10), to: new Date().toISOString().slice(0, 10) },
    }).pipe(map(answer => bugsFigure(answer, project)))),
    review: this.readDetail(project => this.http.get<CycleTimeAnswer>(`${this.root(project)}/cycle-time`, { params: { window: '7d' } })
      .pipe(map(answer => reviewFigure(answer, project)))),
    quota: this.readDetail(project => this.http.get<QuotaAnswer>('/api/usage/cockpit', { params: { workspaceId: project.workspaceId } })
      .pipe(map(answer => quotaFigure(answer, Date.now())))),
  } satisfies Record<Exclude<FigureId, 'questions'>, unknown>;
  /** Counted from the list the decisions of the round stand on, so both agree. */
  private readonly questions = computed<Part<RoundFigure>>(() => {
    const project = this.project();
    const state = this.list.state();
    if (!project || state === 'loading') return { state: 'loading' };
    return state === 'ready' ? { state: 'ready', value: questionsFigure(this.list.items(), this.list.unread(), project, this.now()) } : { state: 'failed' };
  });
  private readonly parts = [this.instances, this.reports, this.goals, ...Object.values(this.figures)];

  readonly seats = computed<readonly RoundSeat[]>(() => {
    const project = this.project();
    return project ? ROUND_ROLES.map(role => ({
      role, figure: role.figure === 'questions' ? this.questions() : partOf(this.figures[role.figure], figure => figure),
      member: partOf(this.instances, instances => this.member(role, project, instances)),
    })) : [];
  });
  /** True when a part did not load; "Try again" reads those parts again. */
  readonly incomplete = computed(() => this.list.pageState().failed || this.parts.some(part => part.status() === 'error'));

  constructor() {
    effect(() => {
      if (this.project()) untracked(() => void this.list.load());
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

  private reload(which: (part: { status(): string }) => boolean): void {
    this.readAt = Date.now();
    for (const part of this.parts) if (which(part)) part.reload();
  }

  private member(role: RoundRole, project: RoundProject, instances: readonly RoundInstance[]): RoundMember | null {
    const instance = memberOf(role, project, instances);
    return instance && {
      id: instance.instanceId ?? instance.teamMemberId, name: nameOf(instance, role),
      report: partOf(this.reports, reports => latestReport(instance, reports, this.now())),
      goals: partOf(this.goals, goals => goalsOf(instance, goals)),
    };
  }

  private read<T>(stream: (project: RoundProject) => Observable<T>) {
    return rxResource({ params: () => this.project() ?? undefined, stream: ({ params }) => stream(params) });
  }

  private readDetail<T>(stream: (project: RoundProject) => Observable<T>) {
    return rxResource({ params: () => this.details() ? this.project() ?? undefined : undefined, stream: ({ params }) => stream(params) });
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
