import { InjectionToken } from '@angular/core';

/** The sub-apps the menus of the desktop list, and how one is opened. */
export interface SubAppMenu {
  readonly apps: readonly { readonly id: string; readonly name: string; readonly state: 'experiment' | 'adopted' }[];
  readonly enter: (id: string) => void;
}

/**
 * Port between the menus of the desktop and `features/sub-apps`. A sub-app may
 * use features the shell itself hosts, so the shell does not import sub-apps.
 * Without a provider the menus list none.
 */
export const SUB_APP_MENU = new InjectionToken<SubAppMenu>('SUB_APP_MENU', {
  providedIn: 'root', factory: () => ({ apps: [], enter: () => undefined }),
});
