import type { Type } from '@angular/core';

interface SubAppBase {
  /** Address `#/apps/<id>` and key of stored choices; never changes. */
  readonly id: string;
  readonly name: string;
  /** Path data of the 24 px stroke icon (`viewBox="0 0 24 24"`). */
  readonly icon: readonly string[];
  /** Role or person who answers for the sub-app. */
  readonly owner: string;
  /** Day it was delivered, `YYYY-MM-DD`. */
  readonly since: string;
  /** Every route the sub-app reads, as `GET /api/...` templates. Empty while it reads nothing. */
  readonly reads: readonly string[];
  /** Every route that writes, as `<METHOD> /api/...` templates. Empty means read-only. */
  readonly actions: readonly string[];
  /** Whether the phone menu offers it. */
  readonly phone: boolean;
  readonly load: () => Promise<Type<unknown>>;
}

/**
 * One sub-app: another way to look at the same work, next to the normal
 * Studio pages. An experiment carries the day (`YYYY-MM-DD`) on which its
 * owner decides whether it stays; an adopted sub-app has none.
 */
export type SubAppManifest = SubAppBase & (
  | { readonly state: 'experiment'; readonly reviewOn: string }
  | { readonly state: 'adopted'; readonly reviewOn: null }
);

/** The registry behind the header menu, the phone menu, the addresses and the start choice. */
export const SUB_APPS: readonly SubAppManifest[] = [
  {
    id: 'morning-round',
    name: 'Morning round',
    // Six dots in a circle, one per team member.
    icon: [
      'M10.4 5a1.6 1.6 0 1 0 3.2 0a1.6 1.6 0 1 0 -3.2 0',
      'M16.5 8.5a1.6 1.6 0 1 0 3.2 0a1.6 1.6 0 1 0 -3.2 0',
      'M16.5 15.5a1.6 1.6 0 1 0 3.2 0a1.6 1.6 0 1 0 -3.2 0',
      'M10.4 19a1.6 1.6 0 1 0 3.2 0a1.6 1.6 0 1 0 -3.2 0',
      'M4.3 15.5a1.6 1.6 0 1 0 3.2 0a1.6 1.6 0 1 0 -3.2 0',
      'M4.3 8.5a1.6 1.6 0 1 0 3.2 0a1.6 1.6 0 1 0 -3.2 0',
    ],
    owner: 'Chief of staff',
    state: 'experiment',
    since: '2026-12-27',
    reviewOn: '2027-01-24',
    reads: [],
    actions: [],
    phone: true,
    load: () => import('./morning-round/morning-round').then(m => m.MorningRoundComponent),
  },
];

export function findSubApp(id: string | null | undefined): SubAppManifest | null {
  return SUB_APPS.find(app => app.id === id) ?? null;
}
