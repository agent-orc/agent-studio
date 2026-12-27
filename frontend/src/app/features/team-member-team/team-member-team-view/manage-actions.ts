import { signal } from '@angular/core';
import type { TeamManageAction } from '../team-manage/team-manage';
import type { TeamRightsDuration } from '../team-rights.model';

type StepUp = () => void;

interface ManageHost {
  renew: (stepUp: StepUp) => Promise<void>;
  stop: (stepUp: StepUp) => Promise<void>;
  saveDuration: (duration: TeamRightsDuration, stepUp: StepUp) => Promise<void>;
}

/** The actions of the Manage rows. When the server asks for a second factor, the code field opens in that row. */
export function manageActions(host: ManageHost) {
  /** The row whose request runs, and the one the server refused until a second factor is proven. */
  const pending = signal<TeamManageAction | null>(null);
  const verifying = signal<TeamManageAction | null>(null);
  /** The duration being saved; it stays visible while its second factor is asked for. */
  const chosenDuration = signal<TeamRightsDuration | null>(null);

  const reset = () => { verifying.set(null); chosenDuration.set(null); };
  const run = async (row: TeamManageAction, request: (stepUp: StepUp) => Promise<void>) => {
    pending.set(row);
    await request(() => verifying.set(row));
    pending.set(null);
  };
  return {
    pending, verifying, chosenDuration, reset,
    run: (row: 'renew' | 'stop'): Promise<void> => {
      reset();
      return run(row, row === 'stop' ? host.stop : host.renew);
    },
    saveDuration: async (duration: TeamRightsDuration): Promise<void> => {
      reset();
      chosenDuration.set(duration);
      await run('duration', stepUp => host.saveDuration(duration, stepUp));
      if (verifying() !== 'duration') chosenDuration.set(null);
    },
  };
}
