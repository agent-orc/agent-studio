import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { DestroyRef, Injectable, computed, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { STEP_UP_ACTIONS, type StepUpTarget } from '../../../models/step-up.model';
import type { RegistryWorkspaceListItem } from '../../../models/task.model';
import { connectionLost } from '../../../services/server-connection.service';
import { refusedStepUp } from '../../../services/step-up-error';
import { TaskService } from '../../../services/task.service';
import { readStoredWorkspaceScope } from '../../../services/workspace-scope.service';
import type { MobilePageState } from '../models/state-line';
import { readTeamBrief, type TeamArchivedGoal, type TeamBrief, type TeamGoalDetail, type TeamMemberDetail } from '../models/team-brief';
import { DeviceCopyStore } from './device-copy.store';
import { ProjectBriefService } from './project-brief.service';
import { MobileScrollService } from './mobile-scroll.service';
import { onPersonGone } from './person';

/** A team older than this is read again when the person returns to the phone. */
const STALE_MS = 60_000;

interface WorkspaceTeam {
  readonly workspace: string;
  readonly brief: TeamBrief;
}

/** The team as this device keeps it. */
interface CopiedTeam extends WorkspaceTeam {
  /** The workspace that was chosen on this device when the team was read; null without a choice. */
  readonly chosen: string | null;
}

export type RenewOutcome = { readonly kind: 'renewed' } | { readonly kind: 'step-up'; readonly target: StepUpTarget } | { readonly kind: 'failed'; readonly message: string };

function teamUrl(workspace: string): string {
  return `/api/workspaces/${encodeURIComponent(workspace)}/team-members`;
}

/** What a failed read shows. */
export function readFailure(error: unknown): 'gone' | 'offline' | 'error' {
  if (!(error instanceof HttpErrorResponse)) return 'error';
  return error.status === 404 ? 'gone' : connectionLost(error) ? 'offline' : 'error';
}

/**
 * The team of one workspace: `GET /api/workspaces/{id}/team-members/brief`,
 * its goals and members one by one, and the renewal of the permission. The
 * first team comes from this device when it has one (AGT-5529).
 */
@Injectable({ providedIn: 'root' })
export class TeamBriefService {
  private readonly http = inject(HttpClient);
  private readonly tasks = inject(TaskService);
  private readonly copy = inject(DeviceCopyStore);
  private readonly projects = inject(ProjectBriefService);
  private readonly scroll = inject(MobileScrollService);
  private readonly answer = signal<WorkspaceTeam | null>(null);
  private readonly failure = signal<'error' | 'offline' | null>(null);
  private reading: Promise<void> | null = null;
  /** Counts how often the team was forgotten, so a read that started before has no effect. */
  private turn = 0;
  /** The workspace chosen on this device that `answer` belongs to; null without a choice. */
  private chosen: string | null = null;
  /** When the server gave the shown team. */
  private readonly readAt = signal<number | null>(null);
  private readonly fromCopy = signal(false);

  readonly brief = computed(() => this.answer()?.brief ?? null);
  /** A read that failed keeps an earlier team on the screen. */
  readonly state = computed(() => this.answer() ? 'ready' : this.failure() ?? 'loading');
  readonly pageState = computed<MobilePageState>(() => ({
    at: this.readAt(), fromCopy: this.fromCopy(), failed: this.failure() !== null,
  }));

  constructor() {
    const onVisible = () => {
      const readAt = this.readAt();
      if (document.visibilityState === 'visible' && readAt !== null && Date.now() - readAt > STALE_MS) void this.load();
    };
    document.addEventListener('visibilitychange', onVisible);
    onPersonGone(() => this.forget());
    inject(DestroyRef).onDestroy(() => document.removeEventListener('visibilitychange', onVisible));
  }

  /** Read the team; a read that is still running answers every caller. */
  load(): Promise<void> {
    const chosen = readStoredWorkspaceScope() || null;
    if (chosen !== this.chosen) this.forget();
    this.chosen = chosen;
    if (this.reading) return this.reading;
    const reading = this.read(this.turn, chosen).finally(() => { if (this.reading === reading) this.reading = null; });
    return this.reading = reading;
  }

  async goal(project: string, key: string): Promise<TeamGoalDetail> {
    const goal = `/brief/goals/${encodeURIComponent(project)}/${encodeURIComponent(key)}`;
    try {
      return await firstValueFrom(this.http.get<TeamGoalDetail>(await this.url() + goal));
    } catch (error: unknown) {
      // A project page also leads to goals of projects outside the workspace of the team.
      const workspace = readFailure(error) === 'gone' ? await this.projects.workspaceOf(project) : null;
      if (workspace === null || workspace === this.answer()?.workspace) throw error;
      return firstValueFrom(this.http.get<TeamGoalDetail>(teamUrl(workspace) + goal));
    }
  }

  /** The achieved, closed and dropped goals, newest first (AGT-5558). */
  async archive(): Promise<readonly TeamArchivedGoal[]> {
    return (await firstValueFrom(this.http.get<{ goals: TeamArchivedGoal[] }>(`${await this.url()}/brief/archive`))).goals;
  }

  async member(id: string): Promise<TeamMemberDetail> {
    return firstValueFrom(this.http.get<TeamMemberDetail>(`${await this.url()}/brief/members/${encodeURIComponent(id)}`));
  }

  /** Renew the permission of every member for the duration the Owner chose. The server asks for a second factor first. */
  async renew(): Promise<RenewOutcome> {
    try {
      await firstValueFrom(this.http.post(`${await this.url()}/renew-grants`, {}));
    } catch (error: unknown) {
      const target = refusedStepUp(error, STEP_UP_ACTIONS.teamGrantsRenew, 'You confirm: renew the permission of the team.');
      if (target) return { kind: 'step-up', target };
      const status = error instanceof HttpErrorResponse ? error.status : -1;
      return { kind: 'failed', message: connectionLost(error) ? 'There is no connection. The permission may not be renewed.'
        : status === 403 ? 'You do not have the right to renew the permission.' : 'The permission was not renewed. Please try again.' };
    }
    // A read that started before the renewal does not count.
    if (this.reading) await this.reading;
    await this.load();
    return { kind: 'renewed' };
  }

  private async url(): Promise<string> {
    // An address opened directly has no team yet.
    if (!this.answer()) await this.load();
    const workspace = this.answer()?.workspace;
    if (!workspace) throw new HttpErrorResponse({ status: this.failure() === 'offline' ? 0 : -1 });
    return teamUrl(workspace);
  }

  private forget(): void {
    ++this.turn;
    this.reading = null;
    this.answer.set(null);
    this.readAt.set(null);
    this.fromCopy.set(false);
    this.failure.set(null);
  }

  private async read(turn: number, chosen: string | null): Promise<void> {
    if (!this.answer()) this.failure.set(null);
    const request = this.find(chosen);
    const copied = this.answer() ? null : this.showCopy(turn, chosen);
    try {
      const team = await request;
      if (turn !== this.turn) return;
      const now = Date.now();
      this.scroll.keep(() => this.answer.set(team));
      this.readAt.set(now);
      this.fromCopy.set(false);
      this.failure.set(null);
      void this.copy.write('team', { ...team, chosen } satisfies CopiedTeam, now);
    } catch (error: unknown) {
      // The copy must not appear after the error.
      await copied;
      if (turn !== this.turn) return;
      if (error instanceof HttpErrorResponse && error.status === 403) {
        this.answer.set(null);
        this.readAt.set(null);
        this.fromCopy.set(false);
        void this.copy.remove('team');
      }
      this.failure.set(connectionLost(error) ? 'offline' : 'error');
    }
  }

  /** The copy of another workspace than the chosen one stays hidden; the next answer replaces it. */
  private async showCopy(turn: number, chosen: string | null): Promise<void> {
    const copy = await this.copy.read<CopiedTeam>('team');
    if (!copy || copy.value.chosen !== chosen || turn !== this.turn || this.answer()) return;
    this.answer.set({ workspace: copy.value.workspace, brief: copy.value.brief });
    this.readAt.set(copy.at);
    this.fromCopy.set(true);
  }

  /**
   * The team of the workspace chosen in the Studio on this device. Without a
   * choice it is the first workspace that has members, the default one first.
   */
  private async find(chosenId: string | null): Promise<WorkspaceTeam> {
    // The workspace of a copy may be gone by now, so only one the server answered for counts.
    const known = this.fromCopy() ? null : this.answer()?.workspace;
    if (known) return this.readTeam(known);
    const workspaces: readonly RegistryWorkspaceListItem[] = await firstValueFrom(this.tasks.getRegistryWorkspaces());
    const chosen = workspaces.find(workspace => workspace.id === chosenId);
    if (chosen) return this.readTeam(chosen.id);
    let first: WorkspaceTeam | null = null;
    for (const workspace of [...workspaces].sort((a, b) => Number(b.isDefault) - Number(a.isDefault))) {
      const team = await this.readTeam(workspace.id);
      if (team.brief.members.length > 0) return team;
      first ??= team;
    }
    if (!first) throw new Error('There is no workspace.');
    return first;
  }

  private async readTeam(workspace: string): Promise<WorkspaceTeam> {
    const brief = readTeamBrief(await firstValueFrom(
      this.http.get<unknown>(`${teamUrl(workspace)}/brief`)));
    if (!brief) throw new Error('The answer is not a team.');
    return { workspace, brief };
  }
}
