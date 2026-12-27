import { InjectionToken } from '@angular/core';

/** Opens the phone view's menu; the phone root provides it, so every page header can offer "More". */
export interface MobileMenu {
  open(): void;
}

export const MOBILE_MENU = new InjectionToken<MobileMenu>('MOBILE_MENU');
