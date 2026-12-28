import { provideZonelessChangeDetection } from '@angular/core';
import { bootstrapApplication } from '@angular/platform-browser';
import { ReportWidgetsPageComponent } from './app/report-widgets-page/report-widgets-page';

bootstrapApplication(ReportWidgetsPageComponent, { providers: [provideZonelessChangeDetection()] }).catch(error => console.error(error));
