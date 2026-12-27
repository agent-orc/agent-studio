import { signal, type WritableSignal } from '@angular/core';
import { STEP_UP_ACTIONS, type StepUpAction, type StepUpTarget } from '../../../models/step-up.model';
import type { TeamGrantRenewal, TeamManageAction, TeamManageVerification } from '../team-manage/team-manage';
import type { TeamMemberEntry } from './team-member-team.model';

export interface TeamActionOptions {
  rollback?: () => void;
  previewId?: string;
  body?: object;
  /** Completes "You confirm: …" when the action needs a second factor. */
  what?: string;
  stepUpAction?: StepUpAction;
  /** Takes the confirmation the server asked for; without it the page shows it with the error. */
  stepUp?: (target: StepUpTarget) => void;
}

interface ManageHost {
  workspaceId: () => string;
  workspaceName: () => string;
  entries: WritableSignal<TeamMemberEntry[]>;
  /** Posts a team action; null when it failed or the workspace changed meanwhile. */
  action: <T>(path: string, key: string, options: TeamActionOptions) => Promise<T | null>;
}

/** The team-wide actions of the Manage page: when the server asks for a second factor, the code field opens in that row. */
export function manageActions(host: ManageHost) {
  /** The row whose request runs, and the one the server refused until a second factor is proven. */
  const pending = signal<TeamManageAction | null>(null);
  const verifying = signal<TeamManageVerification | null>(null);
  /** The last renewal: whom it reached and whom it left out (AGT-5457). */
  const renewal = signal<TeamGrantRenewal | null>(null);

  async function run(row: TeamManageAction): Promise<void> {
    verifying.set(null);
    renewal.set(null);
    pending.set(row);
    const stepUp = (target: StepUpTarget) => verifying.set({ row, target });
    await (row === 'stop' ? stopAll(stepUp) : renew(stepUp));
    pending.set(null);
  }

  async function renew(stepUp: (target: StepUpTarget) => void): Promise<void> {
    const workspaceId = host.workspaceId();
    const answer = await host.action<Omit<TeamGrantRenewal, 'workspaceId'>>('renew-grants', 'Renew team permission',
      { what: `renew the team permission of ${host.workspaceName()}`, stepUpAction: STEP_UP_ACTIONS.teamGrantsRenew, stepUp });
    if (answer) renewal.set({ ...answer, workspaceId });
  }

  async function stopAll(stepUp: (target: StepUpTarget) => void): Promise<void> {
    const before = host.entries();
    host.entries.set(before.map(entry => entry.activation && entry.activation.state !== 'inactive'
      && entry.activation.state !== 'retired'
      ? { ...entry, activation: { ...entry.activation, state: 'inactive' } } : entry));
    await host.action('stop-all', 'Stop all team members',
      { rollback: () => host.entries.set(before), what: `stop all members of ${host.workspaceName()}`, stepUp });
  }

  return { pending: pending.asReadonly(), verifying: verifying.asReadonly(), renewal: renewal.asReadonly(), run,
    clear: () => { verifying.set(null); renewal.set(null); } };
}
