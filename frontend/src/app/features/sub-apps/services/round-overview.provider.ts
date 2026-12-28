import type { Provider } from '@angular/core';
import { ROUND_OVERVIEW } from '../../../core/navigation/round-overview.port';

/** Gives the overview of a project the block of the morning round; the application root installs it once. */
export const ROUND_OVERVIEW_PROVIDER: Provider = {
  provide: ROUND_OVERVIEW,
  useValue: () => import('../morning-round/components/round-overview/round-overview').then(m => m.RoundOverviewComponent),
};
