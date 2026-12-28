import { InjectionToken, type Type } from '@angular/core';

/**
 * Port between the overview of a project and the morning round of
 * `features/sub-apps`: loads the block that shows the round. The sub-app uses
 * features the overview belongs to, so the overview does not import it. The
 * component takes the inputs `projectName` and `refreshGeneration`. Without a
 * provider the overview has no block.
 */
export const ROUND_OVERVIEW = new InjectionToken<(() => Promise<Type<unknown>>) | null>('ROUND_OVERVIEW', {
  providedIn: 'root', factory: () => null,
});
