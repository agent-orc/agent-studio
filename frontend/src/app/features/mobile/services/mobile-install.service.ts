import { Injectable, computed, signal } from '@angular/core';

/** The menu offers "Add to home screen" on this many visits. */
const FIRST_VISITS = 5;
const VISITS_KEY = 'atp.studio.mobile.visits';

/** Chromium's install prompt; it can be shown once. */
interface InstallPromptEvent extends Event {
  prompt(): Promise<unknown>;
  readonly userChoice: Promise<{ readonly outcome: 'accepted' | 'dismissed' }>;
}

function installed(): boolean {
  return (navigator as Navigator & { standalone?: boolean }).standalone === true
    || (typeof window.matchMedia === 'function' && window.matchMedia('(display-mode: standalone)').matches);
}

/**
 * "Add to home screen" in the phone menu (AGT-5399). It starts with the app,
 * because the browser offers its install prompt only once, early in a visit.
 */
@Injectable({ providedIn: 'root' })
export class MobileInstallService {
  private readonly visits = signal(0);
  private readonly inBrowser = signal(!installed());
  private readonly event = signal<InstallPromptEvent | null>(null);
  readonly offered = computed(() => this.inBrowser() && this.visits() > 0 && this.visits() <= FIRST_VISITS);
  /** The app runs from the home screen. */
  readonly installed = computed(() => !this.inBrowser());
  /** The browser can install the app itself. */
  readonly canPrompt = computed(() => this.event() !== null);
  /** The device whose steps the menu shows; null shows both. */
  readonly platform: 'iphone' | 'android' | null = /iPhone|iPad|iPod/.test(navigator.userAgent) ? 'iphone'
    : /Android/.test(navigator.userAgent) ? 'android' : null;

  constructor() {
    window.addEventListener('beforeinstallprompt', event => {
      event.preventDefault();
      this.event.set(event as InstallPromptEvent);
    });
    window.addEventListener('appinstalled', () => this.inBrowser.set(false));
  }

  /** The phone view opened; one page load is one visit. */
  countVisit(): void {
    if (this.visits() > 0) return;
    let visits = 1;
    try {
      visits = (Number(localStorage.getItem(VISITS_KEY)) || 0) + 1;
      if (visits <= FIRST_VISITS + 1) localStorage.setItem(VISITS_KEY, String(visits));
    } catch { /* Storage blocked: every visit is the first one. */ }
    this.visits.set(visits);
  }

  async prompt(): Promise<void> {
    const event = this.event();
    if (!event) return;
    this.event.set(null);
    await event.prompt();
    if ((await event.userChoice).outcome === 'accepted') this.inBrowser.set(false);
  }
}
