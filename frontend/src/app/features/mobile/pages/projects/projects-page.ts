import { DestroyRef, computed, inject } from '@angular/core';
import { MobileConnectionService } from '../../services/mobile-connection.service';
import { ProjectBriefService } from '../../services/project-brief.service';
import { age } from '../now/models/now-text';

/** What every page over the numbers of the projects does: keep them fresh, say how old they are, and name what is missing. Call it in a constructor. */
export function projectsPage() {
  const projects = inject(ProjectBriefService);
  const connection = inject(MobileConnectionService);
  connection.describe(projects.pageState);
  connection.onReturn(() => void projects.load());
  inject(DestroyRef).onDestroy(projects.watch());
  return {
    /** The age of the numbers; without a connection the line at the top names the time. */
    age: computed(() => {
      const brief = projects.brief();
      const { at, fromCopy, failed } = projects.pageState();
      if (!brief || connection.offline()) return null;
      const ago = (time: number) => age(Math.max(0, projects.clock() - time));
      if (at !== null && (fromCopy || failed)) return `${failed ? 'Could not refresh. ' : ''}This is from ${ago(at)}.`;
      return brief.measuredAt ? `Measured ${ago(Date.parse(brief.measuredAt))}.` : 'The first measurement is still to come.';
    }),
    /** What stands on the page while it has no numbers. */
    stateKind: computed(() => {
      const state = projects.state();
      return state === 'absent' || state === 'ready' ? 'empty' : state;
    }),
    /** Why the last read failed, for a page whose copy does not have what it shows. */
    failedKind: computed((): 'offline' | 'error' => connection.offline() ? 'offline' : 'error'),
    stateMessage: computed(() => projects.state() === 'absent' ? 'You cannot see the numbers of the projects here.' : null),
  };
}
