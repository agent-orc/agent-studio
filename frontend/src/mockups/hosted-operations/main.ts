import { provideZonelessChangeDetection } from '@angular/core';
import { bootstrapApplication } from '@angular/platform-browser';
import { HostedOperationsComponent } from './hosted-operations';

bootstrapApplication(HostedOperationsComponent, {
  providers: [provideZonelessChangeDetection()],
}).catch(error => console.error(error));
