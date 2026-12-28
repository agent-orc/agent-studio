import type { Type } from '@angular/core';
import type { MobilePageId, MobileTabId } from './models/mobile-route';

/** One page of the phone view; each owns its folder under `pages/` and loads lazily. */
export interface MobilePage {
  readonly id: MobilePageId;
  readonly load: () => Promise<Type<unknown>>;
}

/** A page with a tab in the navigation bar. */
export interface MobileTab extends MobilePage {
  readonly id: MobileTabId;
  readonly label: string;
  /** Path data of the 24 px stroke icon (`viewBox="0 0 24 24"`). */
  readonly icon: readonly string[];
}

export const MOBILE_TABS: readonly MobileTab[] = [
  {
    id: 'decide',
    label: 'Decide',
    icon: ['M3 12a9 9 0 1 0 18 0a9 9 0 1 0 -18 0', 'm8.5 12.2 2.4 2.4 4.6-5'],
    load: () => import('./pages/decide/decide').then(m => m.MobileDecidePageComponent),
  },
  {
    id: 'read',
    label: 'Read',
    icon: ['M12 6.5C10 5 7 4.5 4 5v13c3-.5 6 0 8 1.5 2-1.5 5-2 8-1.5V5c-3-.5-6 0-8 1.5Zm0 0v13'],
    load: () => import('./pages/read/read').then(m => m.MobileReadPageComponent),
  },
  {
    id: 'team',
    label: 'Team',
    icon: [
      'M5.8 8a3.2 3.2 0 1 0 6.4 0a3.2 3.2 0 1 0 -6.4 0',
      'M3 19c.6-3.4 2.9-5 6-5s5.4 1.6 6 5M15.5 5.2a3 3 0 0 1 0 5.7M17.5 14.3c2 .7 3.2 2.2 3.5 4.7',
    ],
    load: () => import('./pages/team/team').then(m => m.MobileTeamPageComponent),
  },
  {
    id: 'now',
    label: 'Now',
    icon: ['M3 12h4l2.5-6 4.5 12 2.5-6H21'],
    load: () => import('./pages/now/now').then(m => m.MobileNowPageComponent),
  },
];

export const MOBILE_PAGES: readonly MobilePage[] = [
  ...MOBILE_TABS,
  { id: 'card', load: () => import('./pages/card/card').then(m => m.MobileCardPageComponent) },
];
