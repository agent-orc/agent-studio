import { Injectable, computed, inject, signal } from '@angular/core';

import { StudioTabStateService } from './studio-tab-state.service';

const FILTERS_OPEN_STORAGE_KEY = 'atp.studio.boardFiltersOpen.v1';

/**
 * Surfaces the retired sidebar panels became (AGT-5019): `explorer` is the
 * project directory page, `chats` the Chat sessions page and `filters` the
 * Taskboard filter panel. Callers outside the shell (the orchestrator side
 * sheet's session list link) still name them.
 */
type StudioPanelKind = 'explorer' | 'filters' | 'chats';
/** Sidebar-panel posture of the retired VS Code-like layout; removed on boot. */
const RETIRED_PANEL_STATE_KEYS = [
  'atp.studio.panelState.v1',
  'atp.studio.sidebarWidth',
  'atp.studio.activityBarSide',
  'atp.studio.chatRailOpen',
];

/**
 * Shell panel posture of the Increment 3 shell (AGT-5019).
 *
 * - `filtersOpen`: the Taskboard filter panel beside the board. It used to be
 *   the activity-bar Filters panel; it now opens from the board toolbar or the
 *   `/` shortcut and stays open across reloads.
 * - `mobileNavOpen`: the sidebar drawer below the phone breakpoint. It is
 *   closed on every load; the desktop sidebar ignores it.
 *
 * The collapsed 56 px rail is a user preference and lives in
 * `UiPreferencesService.sidebarCollapsed`.
 */
@Injectable({ providedIn: 'root' })
export class StudioPanelStateService {
  private readonly tabs = inject(StudioTabStateService);
  private readonly _filtersOpen = signal<boolean>(readFiltersOpen());
  private readonly _mobileNavOpen = signal(false);

  private readonly _active = signal<StudioPanelKind | null>(null);

  readonly filtersOpen = this._filtersOpen.asReadonly();
  readonly mobileNavOpen = this._mobileNavOpen.asReadonly();
  /** The surface last opened through {@link open}. */
  readonly active = this._active.asReadonly();
  /** Whether the surface last opened through {@link open} is showing. */
  readonly visible = computed(() => {
    const tab = this.tabs.activeTab();
    switch (this._active()) {
      case 'explorer': return tab?.kind === 'welcome' && tab.page === 'projects';
      case 'chats': return tab?.kind === 'welcome' && tab.page === 'chats';
      case 'filters': return this._filtersOpen() && tab?.kind === 'board';
      default: return false;
    }
  });

  constructor() {
    try {
      for (const key of RETIRED_PANEL_STATE_KEYS) window.localStorage?.removeItem(key);
    } catch { /* storage blocked */ }
  }

  setFiltersOpen(open: boolean): void {
    this._filtersOpen.set(open);
    try { window.localStorage?.setItem(FILTERS_OPEN_STORAGE_KEY, open ? '1' : '0'); } catch { /* storage blocked */ }
  }

  toggleFilters(): boolean {
    this.setFiltersOpen(!this._filtersOpen());
    return this._filtersOpen();
  }

  setMobileNavOpen(open: boolean): void {
    this._mobileNavOpen.set(open);
  }

  /** Open the surface a retired sidebar panel became; see {@link StudioPanelKind}. */
  open(panel: StudioPanelKind): void {
    this._active.set(panel);
    if (panel === 'filters') {
      this.setFiltersOpen(true);
      if (this.tabs.activeTab()?.kind !== 'board') this.tabs.activateAllProjectsBoard();
      return;
    }
    this.tabs.open({ kind: 'welcome', page: panel === 'chats' ? 'chats' : 'projects' });
  }
}

function readFiltersOpen(): boolean {
  if (typeof window === 'undefined') return false;
  try {
    return window.localStorage?.getItem(FILTERS_OPEN_STORAGE_KEY) === '1';
  } catch {
    return false;
  }
}
