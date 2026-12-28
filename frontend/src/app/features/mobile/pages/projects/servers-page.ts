import { DestroyRef, computed, inject } from '@angular/core';
import { MobileConnectionService } from '../../services/mobile-connection.service';
import { ServerBriefService } from '../../services/server-brief.service';
import { age } from '../now/models/now-text';

/** What both pages over the servers do: keep the answer fresh, say how old it is, and name what is missing. Call it in a constructor. */
export function serversPage() {
  const source = inject(ServerBriefService);
  const connection = inject(MobileConnectionService);
  connection.describe(source.pageState);
  connection.onReturn(() => void source.load());
  inject(DestroyRef).onDestroy(source.watch());
  const refused = computed(() => source.state() === 'absent' || source.brief()?.restricted === true);
  return {
    /** Null for a person who may not see the servers. */
    brief: computed(() => refused() ? null : source.brief()),
    clock: computed(() => new Date(source.clock())),
    /** Without a connection the line at the top names the time of the copy. */
    age: computed(() => {
      const { at, fromCopy, failed } = source.pageState();
      if (at === null || refused() || connection.offline()) return null;
      return `${failed ? 'Could not refresh. ' : ''}${failed || fromCopy ? 'This is from' : 'Updated'} ${age(Math.max(0, source.clock() - at))}.`;
    }),
    /** What stands on the page while it has no servers. */
    stateKind: computed(() => {
      const state = source.state();
      return refused() || state === 'ready' || state === 'absent' ? 'empty' : state;
    }),
    stateMessage: computed(() => refused() ? 'You cannot see the servers here.' : null),
    /** The answer comes from this device and may be older than a server. */
    unsure: computed((): 'loading' | 'offline' | 'error' | null => {
      const { fromCopy, failed } = source.pageState();
      return !fromCopy ? null : !failed ? 'loading' : connection.offline() ? 'offline' : 'error';
    }),
    load: () => void source.load(),
  };
}
