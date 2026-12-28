import { signal, type WritableSignal } from '@angular/core';
import { STEP_UP_ACTIONS, type StepUpAction, type StepUpTarget } from '../../../models/step-up.model';
import type { TeamGrantRenewal, TeamManageAction, TeamManageVerification } from '../team-manage/team-manage';
import { TEAM_RIGHTS_DURATIONS, type TeamRightsDuration } from '../../../models/team-standstill.model';
import type { TeamMemberEntry } from './team-member-team.model';

type StepUp = (target: StepUpTarget) => void;

export interface TeamActionOptions {
  rollback?: () => void;
  previewId?: string;
  body?: object;
  method?: 'POST' | 'PUT';
  /** Completes "You confirm: …" when the action needs a second factor. */
  what?: string;
  stepUpAction?: StepUpAction;
  /** Takes the confirmation the server asked for; without it the page shows it with the error. */
  stepUp?: StepUp;
}

interface ManageHost {
  workspaceId: () => string;
  workspaceName: () => string;
  entries: WritableSignal<TeamMemberEntry[]>;
  /** Sends a team action; null when it failed or the workspace changed meanwhile. */
  action: <T>(path: string, key: string, options: TeamActionOptions) => Promise<T | null>;
}

/** The team-wide actions of the Manage page: when the server asks for a second factor, the code field opens in that row. */
export function manageActions(host: ManageHost) {
  /** The row whose request runs, and the one the server refused until a second factor is proven. */
  const pending = signal<TeamManageAction | null>(null);
  const verifying = signal<TeamManageVerification | null>(null);
  /** The last renewal, also by a new duration: whom it reached and whom it left out (AGT-5457). */
  const renewal = signal<TeamGrantRenewal | null>(null);
  /** The duration being saved; it stays visible while its second factor is asked for. */
  const chosenDuration = signal<TeamRightsDuration | null>(null);

  const clear = () => { verifying.set(null); renewal.set(null); chosenDuration.set(null); };

  async function send(row: TeamManageAction, request: (stepUp: StepUp) => Promise<void>): Promise<void> {
    pending.set(row);
    await request(target => verifying.set({ row, target }));
    pending.set(null);
  }

  function run(row: Exclude<TeamManageAction, 'duration'>): Promise<void> {
    clear();
    return send(row, row === 'stop' ? stopAll : stepUp => renew('renew-grants', 'Renew team permission',
      { what: `renew the team permission of ${host.workspaceName()}`, stepUpAction: STEP_UP_ACTIONS.teamGrantsRenew, stepUp }));
  }

  async function saveDuration(duration: TeamRightsDuration): Promise<void> {
    clear();
    chosenDuration.set(duration);
    const label = TEAM_RIGHTS_DURATIONS.find(option => option.value === duration)?.label ?? duration;
    await send('duration', stepUp => renew('grant-duration', 'Save the duration', { body: { duration }, method: 'PUT',
      what: `set how long the team permission of ${host.workspaceName()} lasts: ${label}`,
      stepUpAction: STEP_UP_ACTIONS.teamGrantDurationChange, stepUp }));
    if (verifying()?.row !== 'duration') chosenDuration.set(null);
  }

  async function renew(path: string, key: string, options: TeamActionOptions): Promise<void> {
    const workspaceId = host.workspaceId();
    const answer = await host.action<Omit<TeamGrantRenewal, 'workspaceId'>>(path, key, options);
    if (answer) renewal.set({ workspaceId, grants: answer.grants, skipped: answer.skipped });
  }

  async function stopAll(stepUp: StepUp): Promise<void> {
    const before = host.entries();
    host.entries.set(before.map(entry => entry.activation && entry.activation.state !== 'inactive'
      && entry.activation.state !== 'retired'
      ? { ...entry, activation: { ...entry.activation, state: 'inactive' } } : entry));
    await host.action('stop-all', 'Stop all team members',
      { rollback: () => host.entries.set(before), what: `stop all members of ${host.workspaceName()}`, stepUp });
  }

  return { pending: pending.asReadonly(), verifying: verifying.asReadonly(), renewal: renewal.asReadonly(),
    chosenDuration: chosenDuration.asReadonly(), run, saveDuration, clear };
}
