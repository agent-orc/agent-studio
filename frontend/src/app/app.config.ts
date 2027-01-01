import { ApplicationConfig, ENVIRONMENT_INITIALIZER, ErrorHandler, effect, inject, provideBrowserGlobalErrorListeners, isDevMode } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { HttpClient, provideHttpClient, withInterceptors } from '@angular/common/http';
import { provideServiceWorker } from '@angular/service-worker';
import { STUDIO_TOOLTIP_RENDERER } from '@studio/ui/components/tooltip/legacy-tooltip.directive';
import { STUDIO_HELP_RENDERER } from '@studio/ui/components/info-button/info-button-markdown-body/info-button-markdown-body.component';
import { STUDIO_HELP_LOADER, type HelpDocument } from '@studio/ui/components/info-button/help-loader';
import { TooltipController } from 'coding-agent-chat/shared';
import { CHAT_MEDIA_LIGHTBOX } from 'coding-agent-chat/shared';
import { ModalErrorHandler } from './services/error-dialog.service';
import { projectSettingsInterceptor } from './services/project-settings-reads.service';
import { clientIdInterceptor } from './services/client-id.interceptor';
import { offlineGuardInterceptor } from './services/offline-guard.interceptor';
import { publicDemoGuardInterceptor } from './services/public-demo-guard.interceptor';
import { sessionSecurityInterceptor } from './services/session-security.interceptor';
import { shellReadInterceptor } from './services/shell-read.interceptor';
import { serverConnectionInterceptor } from './services/server-connection.service';
import { MobileDeviceService, MobileInstallService } from './features/mobile';
import { buildIdentityInterceptor } from './services/build-identity.interceptor';
import { MediaLightboxService } from '@studio/ui/services/media-lightbox.service';
import { loadReferenceHydratorsOnFirstDocument } from './services/reference-hydrator-loader';
import { ProviderAuthStatusService } from './features/remote-hosts';
import { mobileHomeRoute } from './features/mobile';
import { ROUND_OVERVIEW_PROVIDER, STUDIO_HOME_ROUTE, SUB_APP_MENU_PROVIDER, SubAppRouteService } from './features/sub-apps';
import { ShellAccessService } from './services/shell-access.service';
import { WORKSPACE_DIRECTORY_PROVIDER } from './services/workspace-directory.provider';

export const appConfig: ApplicationConfig = {
  providers: [
    { provide: STUDIO_HELP_LOADER, useFactory: () => {
      const http = inject(HttpClient);
      return (topic: string) => firstValueFrom(http.get<HelpDocument>(`/api/concept-docs/${encodeURIComponent(topic)}`));
    } },
    { provide: STUDIO_TOOLTIP_RENDERER, useExisting: TooltipController },
    { provide: STUDIO_HELP_RENDERER, useValue: () => import('./components/info-button/info-button-markdown-body/info-button-markdown-body.component').then(m => m.InfoButtonMarkdownBodyComponent) },
    provideBrowserGlobalErrorListeners(),
    provideHttpClient(withInterceptors([
      offlineGuardInterceptor,
      publicDemoGuardInterceptor,
      shellReadInterceptor,
      sessionSecurityInterceptor,
      clientIdInterceptor,
      projectSettingsInterceptor,
      buildIdentityInterceptor,
      serverConnectionInterceptor,
    ])),
    { provide: ErrorHandler, useClass: ModalErrorHandler },
    // Click-to-enlarge images route into the app's existing root service.
    // Markdown task-key links are provided by the views that render Markdown.
    { provide: CHAT_MEDIA_LIGHTBOX, useExisting: MediaLightboxService },
    // Core workspace state reads the registry and refreshes tasks through this port.
    WORKSPACE_DIRECTORY_PROVIDER,
    // A sub-app left without a page before it opens what this device opens without an address.
    { provide: STUDIO_HOME_ROUTE, useValue: () => mobileHomeRoute() },
    SUB_APP_MENU_PROVIDER,
    ROUND_OVERVIEW_PROVIDER,
    {
      provide: ENVIRONMENT_INITIALIZER,
      multi: true,
      useValue: loadReferenceHydratorsOnFirstDocument,
    },
    {
      provide: ENVIRONMENT_INITIALIZER,
      multi: true,
      // AGT-5399: the copy of the phone view belongs to one person, also when the desktop signs out.
      // The device service reads the phone route, and the start choice of a sub-app comes before the phone rule.
      useValue: () => { inject(SubAppRouteService); inject(MobileDeviceService); inject(MobileInstallService); },
    },
    {
      provide: ENVIRONMENT_INITIALIZER,
      multi: true,
      useValue: () => {
        const access = inject(ShellAccessService);
        const providerAuth = inject(ProviderAuthStatusService);
        effect(() => {
          if (access.operator()) providerAuth.start();
          else providerAuth.stop();
        });
      },
    },
    provideServiceWorker('ngsw-worker.js', {
      enabled: !isDevMode(),
      registrationStrategy: 'registerWhenStable:30000',
    }),
  ],
};
