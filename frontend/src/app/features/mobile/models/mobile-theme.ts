import { InjectionToken, type Signal } from '@angular/core';

type MobileThemeChoice = 'light' | 'dark' | 'system';

/**
 * The theme choice the phone menu offers. The app root provides the Studio
 * theme service under this token, so the phone chunk does not pull the
 * desktop shell's modules into the start bundle.
 */
export interface MobileThemeControl {
  readonly preference: Signal<MobileThemeChoice>;
  set(choice: MobileThemeChoice): void;
}

export const MOBILE_THEME = new InjectionToken<MobileThemeControl>('MOBILE_THEME');
