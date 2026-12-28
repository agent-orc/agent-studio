import { signal, type WritableSignal } from '@angular/core';
import type { TeamGrantRenewal, TeamManageAction } from '../team-manage/team-manage';
import type { TeamRightsDuration } from '../../../models/team-standstill.model';
import type { TeamMemberEntry } from './team-member-team.model';

type StepUp = () => void;

interface ManageHost {
  workspaceId: () => string;
  entries: WritableSignal<TeamMemberEntry[]>;
  /** Sends a team action; null when it failed or the workspace changed meanwhile. */
  action: <T>(path: string, key: string, rollback: (() => void) | undefined, stepUp: StepUp, body?: object,
    method?: 'POST' | 'PUT') => Promise<T | null>;
}

/** The team-wide actions of the Manage page: when the server asks for a second factor, the code field opens in that row. */
export function manageActions(host: ManageHost) {
  /** The row whose request runs, and the one the server refused until a second factor is proven. */
  const pending = signal<TeamManageAction | null>(null);
  const verifying = signal<TeamManageAction | null>(null);
  /** The last renewal, also by a new duration: whom it reached and whom it left out (AGT-5457). */
  const renewal = signal<TeamGrantRenewal | null>(null);
  /** The duration being saved; it stays visible while its second factor is asked for. */
  const chosenDuration = signal<TeamRightsDuration | null>(null);

  const clear = () => { verifying.set(null); renewal.set(null); chosenDuration.set(null); };

  async function send(row: TeamManageAction, request: (stepUp: StepUp) => Promise<void>): Promise<void> {
    pending.set(row);
    await request(() => verifying.set(row));
    pending.set(null);
  }

  function run(row: Exclude<TeamManageAction, 'duration'>): Promise<void> {
    clear();
    return send(row, row === 'stop' ? stopAll : stepUp => renew('renew-grants', 'Renew team permission', stepUp));
  }

  async function saveDuration(duration: TeamRightsDuration): Promise<void> {
    clear();
    chosenDuration.set(duration);
    await send('duration', stepUp => renew('grant-duration', 'Save the duration', stepUp, { duration }, 'PUT'));
    if (verifying() !== 'duration') chosenDuration.set(null);
  }

  async function renew(path: string, key: string, stepUp: StepUp, body?: object, method?: 'POST' | 'PUT'): Promise<void> {
    const workspaceId = host.workspaceId();
    const answer = await host.action<Omit<TeamGrantRenewal, 'workspaceId'>>(path, key, undefined, stepUp, body, method);
    if (answer) renewal.set({ workspaceId, grants: answer.grants, skipped: answer.skipped });
  }

  async function stopAll(stepUp: StepUp): Promise<void> {
    const before = host.entries();
    host.entries.set(before.map(entry => entry.activation && entry.activation.state !== 'inactive'
      && entry.activation.state !== 'retired'
      ? { ...entry, activation: { ...entry.activation, state: 'inactive' } } : entry));
    await host.action('stop-all', 'Stop all team members', () => host.entries.set(before), stepUp);
  }

  return { pending: pending.asReadonly(), verifying: verifying.asReadonly(), renewal: renewal.asReadonly(),
    chosenDuration: chosenDuration.asReadonly(), run, saveDuration, clear };
}
