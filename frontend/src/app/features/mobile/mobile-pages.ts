import type { Type } from '@angular/core';
import type { MobilePageId } from './models/mobile-route';

/**
 * One page of the phone view: its navigation label, icon and lazy component.
 * Each page owns its folder under `pages/`. The tabs stand in this order.
 */
export interface MobilePage {
  readonly id: MobilePageId;
  readonly label: string;
  /** Path data of the 24 px stroke icon (`viewBox="0 0 24 24"`); empty without a tab that shows it. */
  readonly icon: readonly string[];
  /** False for a page below another one; it has a back button and no tab. */
  readonly tab: boolean;
  readonly load: () => Promise<Type<unknown>>;
}

export const MOBILE_PAGES: readonly MobilePage[] = [
  {
    id: 'today',
    label: 'Today',
    icon: ['M8 12a4 4 0 1 0 8 0a4 4 0 1 0 -8 0', 'M12 3v2M12 19v2M3 12h2M19 12h2M5.6 5.6 7 7M17 17l1.4 1.4M18.4 5.6 17 7M7 17l-1.4 1.4'],
    tab: true,
    load: () => import('./pages/today/today').then(m => m.MobileTodayPageComponent),
  },
  {
    id: 'decide',
    label: 'Decide',
    icon: ['M3 12a9 9 0 1 0 18 0a9 9 0 1 0 -18 0', 'm8.5 12.2 2.4 2.4 4.6-5'],
    tab: true,
    load: () => import('./pages/decide/decide').then(m => m.MobileDecidePageComponent),
  },
  {
    id: 'projects',
    label: 'Projects',
    icon: ['M4 5h7v6H4zM13 5h7v6h-7zM4 13h7v6H4zM13 13h7v6h-7z'],
    tab: true,
    load: () => import('./pages/projects/projects').then(m => m.MobileProjectsPageComponent),
  },
  {
    id: 'project',
    label: 'Project',
    icon: ['M4 5h16v14H4z'],
    tab: false,
    load: () => import('./pages/project/project').then(m => m.MobileProjectPageComponent),
  },
  {
    id: 'server',
    label: 'Server',
    icon: ['M4 5h16v6H4zM4 13h16v6H4z'],
    tab: false,
    load: () => import('./pages/server/server').then(m => m.MobileServerPageComponent),
  },
  {
    id: 'read',
    label: 'Read',
    icon: ['M12 6.5C10 5 7 4.5 4 5v13c3-.5 6 0 8 1.5 2-1.5 5-2 8-1.5V5c-3-.5-6 0-8 1.5Zm0 0v13'],
    tab: true,
    load: () => import('./pages/read/read').then(m => m.MobileReadPageComponent),
  },
  {
    id: 'team',
    label: 'Team',
    icon: [
      'M5.8 8a3.2 3.2 0 1 0 6.4 0a3.2 3.2 0 1 0 -6.4 0',
      'M3 19c.6-3.4 2.9-5 6-5s5.4 1.6 6 5M15.5 5.2a3 3 0 0 1 0 5.7M17.5 14.3c2 .7 3.2 2.2 3.5 4.7',
    ],
    tab: true,
    load: () => import('./pages/team/team').then(m => m.MobileTeamPageComponent),
  },
  {
    id: 'now',
    label: 'Operations',
    icon: ['M3 12h4l2.5-6 4.5 12 2.5-6H21'],
    tab: false,
    load: () => import('./pages/now/now').then(m => m.MobileNowPageComponent),
  },
  {
    id: 'listen',
    label: 'Podcast',
    icon: ['M7 4.5v15l12-7.5z'],
    tab: false,
    load: () => import('./pages/listen/listen').then(m => m.MobileListenPageComponent),
  },
  {
    id: 'card',
    label: 'Card',
    icon: [],
    tab: false,
    load: () => import('./pages/card/card').then(m => m.MobileCardPageComponent),
  },
  {
    id: 'journal',
    label: 'Journal',
    icon: ['M5 3v18M5 6h14M5 12h10M5 18h12'],
    tab: false,
    load: () => import('./pages/journal/journal').then(m => m.MobileJournalPageComponent),
  },
  {
    id: 'talk',
    label: 'Conversation',
    icon: ['M9 6a3 3 0 0 1 6 0v5a3 3 0 0 1 -6 0z', 'M5.5 11a6.5 6.5 0 0 0 13 0M12 17.5V21'],
    tab: false,
    load: () => import('./pages/talk/talk').then(m => m.MobileTalkPageComponent),
  },
];
