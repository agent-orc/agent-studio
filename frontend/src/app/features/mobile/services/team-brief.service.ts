import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { DestroyRef, Injectable, computed, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { STEP_UP_ACTIONS, type StepUpTarget } from '../../../models/step-up.model';
import type { RegistryWorkspaceListItem } from '../../../models/task.model';
import { refusedStepUp } from '../../../services/step-up-error';
import { TaskService } from '../../../services/task.service';
import { readStoredWorkspaceScope } from '../../../services/workspace-scope.service';
import { readTeamBrief, type TeamBrief, type TeamGoalDetail, type TeamMemberDetail } from '../models/team-brief';

/** A team older than this is read again when the person returns to the phone. */
const STALE_MS = 60_000;

export type RenewOutcome = { readonly kind: 'renewed' } | { readonly kind: 'step-up'; readonly target: StepUpTarget } | { readonly kind: 'failed'; readonly message: string };

/** What a failed read shows. */
export function readFailure(error: unknown): 'gone' | 'offline' | 'error' {
  if (!(error instanceof HttpErrorResponse)) return 'error';
  return error.status === 404 ? 'gone' : error.status === 0 && !navigator.onLine ? 'offline' : 'error';
}

/**
 * The team of one workspace: `GET /api/workspaces/{id}/team-members/brief`,
 * its goals and members one by one, and the renewal of the permission.
 */
@Injectable({ providedIn: 'root' })
export class TeamBriefService {
  private readonly http = inject(HttpClient);
  private readonly tasks = inject(TaskService);
  private readonly answer = signal<{ readonly workspace: string; readonly brief: TeamBrief } | null>(null);
  private readonly failure = signal<'error' | 'offline' | null>(null);
  private reading: Promise<void> | null = null;
  private readAt = 0;

  readonly brief = computed(() => this.answer()?.brief ?? null);
  /** A read that failed keeps an earlier team on the screen. */
  readonly state = computed(() => this.answer() ? 'ready' : this.failure() ?? 'loading');

  constructor() {
    const onVisible = () => {
      if (document.visibilityState === 'visible' && this.readAt > 0 && Date.now() - this.readAt > STALE_MS) void this.load();
    };
    document.addEventListener('visibilitychange', onVisible);
    inject(DestroyRef).onDestroy(() => document.removeEventListener('visibilitychange', onVisible));
  }

  /** Read the team; a read that is still running answers every caller. */
  load(): Promise<void> {
    return this.reading ??= this.read().finally(() => { this.reading = null; });
  }

  async goal(project: string, key: string): Promise<TeamGoalDetail> {
    return firstValueFrom(this.http.get<TeamGoalDetail>(
      `${await this.url()}/brief/goals/${encodeURIComponent(project)}/${encodeURIComponent(key)}`));
  }

  async member(id: string): Promise<TeamMemberDetail> {
    return firstValueFrom(this.http.get<TeamMemberDetail>(`${await this.url()}/brief/members/${encodeURIComponent(id)}`));
  }

  /** Renew the permission of every member for seven days. The server asks for a second factor first. */
  async renew(): Promise<RenewOutcome> {
    try {
      await firstValueFrom(this.http.post(`${await this.url()}/renew-grants`, {}));
    } catch (error: unknown) {
      const target = refusedStepUp(error, STEP_UP_ACTIONS.teamGrantsRenew, 'You confirm: renew the permission of the team.');
      if (target) return { kind: 'step-up', target };
      const status = error instanceof HttpErrorResponse ? error.status : -1;
      return { kind: 'failed', message: status === 0 ? 'There is no connection. The permission may not be renewed.'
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
    return `/api/workspaces/${encodeURIComponent(workspace)}/team-members`;
  }

  private async read(): Promise<void> {
    this.failure.set(null);
    try {
      this.answer.set(await this.find());
      this.readAt = Date.now();
    } catch (error: unknown) {
      this.failure.set(readFailure(error) === 'offline' ? 'offline' : 'error');
    }
  }

  /**
   * The team of the workspace chosen in the Studio on this device. Without a
   * choice it is the first workspace that has members, the default one first.
   */
  private async find(): Promise<{ workspace: string; brief: TeamBrief }> {
    const known = this.answer()?.workspace;
    if (known) return this.readTeam(known);
    const workspaces: readonly RegistryWorkspaceListItem[] = await firstValueFrom(this.tasks.getRegistryWorkspaces());
    const chosen = workspaces.find(workspace => workspace.id === readStoredWorkspaceScope());
    if (chosen) return this.readTeam(chosen.id);
    let first: { workspace: string; brief: TeamBrief } | null = null;
    for (const workspace of [...workspaces].sort((a, b) => Number(b.isDefault) - Number(a.isDefault))) {
      const team = await this.readTeam(workspace.id);
      if (team.brief.members.length > 0) return team;
      first ??= team;
    }
    if (!first) throw new Error('There is no workspace.');
    return first;
  }

  private async readTeam(workspace: string): Promise<{ workspace: string; brief: TeamBrief }> {
    const brief = readTeamBrief(await firstValueFrom(
      this.http.get<unknown>(`/api/workspaces/${encodeURIComponent(workspace)}/team-members/brief`)));
    if (!brief) throw new Error('The answer is not a team.');
    return { workspace, brief };
  }
}
