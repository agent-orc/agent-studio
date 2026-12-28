import { Injectable, signal, type TemplateRef } from '@angular/core';

/**
 * What the open sub-app adds to the bar of its frame. The frame provides one
 * instance per visit; the page sets its templates and clears them when it closes.
 */
@Injectable()
export class SubAppBar {
  /** Below the name: what the page shows, for example its project. */
  readonly subject = signal<TemplateRef<unknown> | null>(null);
  /** Between the name and the "Studio" control: the navigation of the sub-app. */
  readonly navigation = signal<TemplateRef<unknown> | null>(null);
}
