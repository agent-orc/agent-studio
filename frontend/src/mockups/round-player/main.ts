import { provideHttpClient } from '@angular/common/http';
import { provideZonelessChangeDetection } from '@angular/core';
import { bootstrapApplication } from '@angular/platform-browser';

import { RoundPlayerHostComponent } from './app/round-player-host.component';

// The real players on an empty page. The Playwright spec answers their one route.
bootstrapApplication(RoundPlayerHostComponent, {
  providers: [provideZonelessChangeDetection(), provideHttpClient()],
}).catch((err) => console.error(err));
