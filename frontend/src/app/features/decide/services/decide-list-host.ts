import { InjectionToken } from '@angular/core';
import type { DecideAnswer } from '../models/decide-item';

/**
 * What a surface adds to the list it shows. The phone view keeps a copy on the
 * device, the place in its scroll area and a count on its tab.
 */
export interface DecideListHost {
  /** The list this device kept, with the time the server gave it. */
  readCopy(): Promise<{ readonly at: number; readonly value: DecideAnswer } | null>;
  writeCopy(answer: DecideAnswer, at: number): Promise<void>;
  removeCopy(): Promise<void>;
  /** Runs `update`, which replaces the shown list. */
  replace(update: () => void): void;
  /** Runs `read` every time the connection came back; called in a constructor. */
  onReturn(read: () => void): void;
  /** The number of open questions and stuck cards. */
  showCount(count: number): void;
}

/** Without a host the list keeps nothing outside the open page. */
export const DECIDE_LIST_HOST = new InjectionToken<DecideListHost>('DECIDE_LIST_HOST', {
  providedIn: 'root',
  factory: () => ({
    readCopy: () => Promise.resolve(null),
    writeCopy: () => Promise.resolve(),
    removeCopy: () => Promise.resolve(),
    replace: update => update(),
    onReturn: () => undefined,
    showCount: () => undefined,
  }),
});
