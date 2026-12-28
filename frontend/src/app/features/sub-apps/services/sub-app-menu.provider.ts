import { inject, type Provider } from '@angular/core';
import { SUB_APP_MENU, type SubAppMenu } from '../../../core/navigation/sub-app-menu.port';
import { SUB_APPS } from '../sub-app.registry';
import { SubAppRouteService } from './sub-app-route.service';

/** Gives the menus of the desktop the registered sub-apps; the application root installs it once. */
export const SUB_APP_MENU_PROVIDER: Provider = {
  provide: SUB_APP_MENU,
  useFactory: (): SubAppMenu => {
    const route = inject(SubAppRouteService);
    return { apps: SUB_APPS, enter: id => route.enter(id) };
  },
};
