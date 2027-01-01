import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { DestroyRef, Injectable, computed, effect, inject, untracked, type ResourceRef } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { firstValueFrom, map } from 'rxjs';
import { nextRunText, roundSettings, type RoundSchedule, type RoundSettings } from '../../../../../models/morning-round-settings.model';
import { TaskState } from '../../../../../models/task.model';
import { NowTickService } from '../../../../../services/now-tick.service';
import { TaskService } from '../../../../../services/task.service';
import type { RoundBoardMember } from '../../../../report-widgets';
import type { RoundProject } from '../../models/round-project';
import { ROUND_ROLES } from '../../models/round-role';
import { MorningRoundService } from '../../services/morning-round.service';
import { isOpen, type RoundRun } from '../models/round-run';
import { wishPrompt, type RoundSkill, type WishSubject } from '../models/round-skill';
import type { SetupPart } from '../models/setup-part';
import { personLabel, personOf } from '../models/setup-person';
import { SaveQueue, sentenceOf } from './save-queue';

/** While members write, their state is read again at this distance. */
const FOLLOW_MS = 10_000;

export interface WidgetChoice { readonly overview: string; readonly report: readonly string[] }

/** What a request for a run led to. */
export type StartAnswer =
  | { readonly kind: 'started' }
  | { readonly kind: 'over-limit'; readonly estimatedTokens: number; readonly tokensLeft: number }
  | { readonly kind: 'refused'; readonly sentence: string };

function list<T>(value: readonly T[]): readonly T[] {
  if (!Array.isArray(value)) throw new Error('The answer is not a list.');
  return value;
}

function part<T>(source: ResourceRef<T | undefined>): SetupPart<T> {
  if (source.status() === 'error') {
    const error = source.error();
    return { state: error instanceof HttpErrorResponse && error.status === 404 ? 'missing' : 'failed' };
  }
  return source.hasValue() ? { state: 'ready', value: source.value() as T } : { state: 'loading' };
}

/** Schedule, runs, skills and widgets of the round of one project. Every part loads on its own. */
@Injectable()
export class RoundSetupService {
  private readonly http = inject(HttpClient);
  private readonly tasks = inject(TaskService);
  private readonly now = inject(NowTickService).now;
  private readonly round = inject(MorningRoundService);
  private readonly project = this.round.project;
  /** Counts the saved schedules, so that an older answer does not replace a newer one. */
  private saved = 0;
  /** Runs and budgets can finish in a different order. Keep the newest successful read of each. */
  private refreshNumber = 0;
  private runsApplied = 0;
  private settingsApplied = 0;
  private closed = false;

  private readonly settingsRead = this.read('settings', roundSettings);
  private readonly runsRead = this.read('runs?limit=20', list<RoundRun>);
  private readonly skillsRead = this.read('skills', list<RoundSkill>);
  private readonly boardRead = this.read('board', (answer: { members: RoundBoardMember[] }) => list(answer.members));

  /** The schedule waiting to be saved, and the choice of each role; another project starts with none. */
  private readonly queues = computed(() => {
    const project = this.project();
    return project && {
      schedule: new SaveQueue<RoundSchedule>(schedule => this.sendSchedule(project, schedule)),
      choices: new Map<string, SaveQueue<WidgetChoice>>(ROUND_ROLES.map(role => [role.id, new SaveQueue<WidgetChoice>(choice => this.sendChoice(project, role.id, choice))])),
    };
  });

  /** The six roles with their members. */
  readonly people = computed(() => this.round.seats().map(personOf));

  readonly settings = computed<SetupPart<RoundSettings>>(() => {
    const read = part(this.settingsRead);
    const wanted = this.queues()?.schedule.wanted();
    return read.state === 'ready' && wanted ? { state: 'ready', value: { ...read.value, ...wanted } } : read;
  });
  readonly scheduleSaving = computed(() => !!this.queues()?.schedule.wanted());
  readonly scheduleFailure = computed(() => this.queues()?.schedule.failure() ?? null);
  readonly nextRun = computed(() => {
    const settings = this.settings();
    return settings.state === 'ready' ? nextRunText(settings.value, new Date(this.now())) : null;
  });
  readonly runs = computed(() => part(this.runsRead));
  readonly skills = computed(() => part(this.skillsRead));
  readonly board = computed(() => part(this.boardRead));
  /** Every part has an answer, so the page keeps its height. */
  readonly settled = computed(() => [this.settings(), this.runs(), this.skills(), this.board()].every(read => read.state !== 'loading'));
  private readonly writing = computed(() => {
    const runs = this.runs();
    return runs.state === 'ready' && runs.value.some(isOpen);
  });

  constructor() {
    effect(onCleanup => {
      if (!this.writing()) return;
      const timer = setInterval(() => this.refresh(), FOLLOW_MS);
      onCleanup(() => clearInterval(timer));
    });
    const onVisible = () => this.refresh();
    document.addEventListener('visibilitychange', onVisible);
    inject(DestroyRef).onDestroy(() => {
      this.closed = true;
      document.removeEventListener('visibilitychange', onVisible);
    });
  }

  /** A role as "Casey (Release manager)"; a role the round does not know keeps its id. */
  label(roleId: string): string {
    const person = this.people().find(candidate => candidate.role.id === roleId);
    return person ? personLabel(person) : roleId;
  }

  /** Reads a part again that failed. */
  retry(name: 'settings' | 'runs' | 'skills' | 'board'): void {
    ({ settings: this.settingsRead, runs: this.runsRead, skills: this.skillsRead, board: this.boardRead })[name].reload();
  }

  setSchedule(change: Partial<RoundSchedule>): void {
    const settings = untracked(this.settings);
    if (settings.state !== 'ready') return;
    const { enabled, days, start } = { ...settings.value, ...change };
    void this.queues()?.schedule.save({ enabled, days, start });
  }

  /** The widgets chosen for a member, with a change that is on its way. */
  choiceOf(member: RoundBoardMember): WidgetChoice {
    return this.queues()?.choices.get(member.roleId)?.wanted() ?? { overview: member.overview, report: member.report };
  }

  choiceFailure(roleId: string): string | null {
    return this.queues()?.choices.get(roleId)?.failure() ?? null;
  }

  choose(roleId: string, choice: WidgetChoice): void {
    void this.queues()?.choices.get(roleId)?.save(choice);
  }

  /** Lets one member write again. Without enough tokens nothing starts, until the Owner allows it. */
  async writeAgain(instanceId: string, allowOverLimit: boolean): Promise<StartAnswer> {
    const project = this.project();
    if (!project) return { kind: 'refused', sentence: 'The run could not be started.' };
    try {
      await firstValueFrom(this.http.post(`${this.root(project)}/runs`,
        { scope: 'members', instanceIds: [instanceId], ...(allowOverLimit ? { allowOverLimit } : {}) }));
      this.refresh();
      return { kind: 'started' };
    } catch (error) {
      const refusal = error instanceof HttpErrorResponse ? error.error as { errorCode?: string; estimatedTokens?: number; tokensLeft?: number } | null : null;
      if (refusal?.errorCode === 'over-limit') {
        return { kind: 'over-limit', estimatedTokens: refusal.estimatedTokens ?? 0, tokensLeft: refusal.tokensLeft ?? 0 };
      }
      if (refusal?.errorCode === 'run-active') this.refresh();
      return { kind: 'refused', sentence: sentenceOf(error, refusal?.errorCode === 'run-active'
        ? 'Members are still writing. Try again when they are finished.' : 'The run could not be started. Try again.') };
    }
  }

  /** Puts a suggestion as a card into the backlog of the project and returns the key of the card. */
  async suggest(subject: WishSubject, text: string): Promise<string> {
    const project = this.project();
    if (!project) throw new Error('No project is open.');
    const card = await firstValueFrom(this.tasks.createJob({
      title: subject.title, promptMarkdown: wishPrompt(subject, text), agent: 'claude', watchPath: project.id,
      targetState: TaskState.Backlog, kind: 'task', mode: 'coding', taskType: 'chore',
    }));
    return card.taskKey || card.id;
  }

  /** Runs and used tokens change while members write. A failed read keeps what is shown. */
  private refresh(): void {
    const project = untracked(this.project);
    if (!project || document.visibilityState !== 'visible') return;
    const saved = this.saved;
    const refresh = ++this.refreshNumber;
    const current = () => !this.closed && untracked(this.project) === project;
    this.http.get<RoundRun[]>(`${this.root(project)}/runs?limit=20`).pipe(map(list)).subscribe({
      next: runs => {
        if (!current() || refresh < this.runsApplied) return;
        this.runsApplied = refresh;
        this.runsRead.set(runs);
      }, error: () => undefined,
    });
    this.http.get<RoundSettings>(`${this.root(project)}/settings`).pipe(map(roundSettings)).subscribe({
      next: settings => {
        if (!current() || saved !== this.saved || refresh < this.settingsApplied) return;
        this.settingsApplied = refresh;
        this.settingsRead.set(settings);
      }, error: () => undefined,
    });
  }

  private async sendSchedule(project: RoundProject, schedule: RoundSchedule): Promise<void> {
    this.saved++;
    const settings = roundSettings(await firstValueFrom(this.http.put<RoundSettings>(`${this.root(project)}/settings`, schedule)));
    this.saved++;
    if (this.closed || this.project() !== project) return;
    this.settingsRead.set(settings);
    // Switching the round off ends the sessions that have not started.
    if (!settings.enabled) this.refresh();
  }

  private async sendChoice(project: RoundProject, roleId: string, choice: WidgetChoice): Promise<void> {
    await firstValueFrom(this.http.put(`${this.root(project)}/board/${encodeURIComponent(roleId)}/choice`, choice));
    if (this.closed || this.project() !== project) return;
    this.boardRead.update(members => members?.map(member => member.roleId === roleId ? { ...member, overview: choice.overview, report: [...choice.report] } : member));
  }

  private read<A, T>(path: string, check: (answer: A) => T) {
    return rxResource({
      params: () => this.project() ?? undefined,
      stream: ({ params }) => this.http.get<A>(`${this.root(params)}/${path}`).pipe(map(check)),
    });
  }

  private root(project: RoundProject): string {
    return `/api/projects/${encodeURIComponent(project.name)}/morning-round`;
  }
}
