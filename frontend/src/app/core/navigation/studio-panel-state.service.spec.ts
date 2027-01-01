import { beforeEach, describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { StudioPanelStateService } from './studio-panel-state.service';
import { StudioTabStateService } from './studio-tab-state.service';

const FILTERS_KEY = 'atp.studio.boardFiltersOpen.v1';

describe('StudioPanelStateService', () => {
  beforeEach(() => {
    TestBed.resetTestingModule();
    localStorage.removeItem(FILTERS_KEY);
    localStorage.removeItem('atp.studio.tabs.v1');
  });

  it('persists the board filter panel across service reloads', () => {
    let service = TestBed.inject(StudioPanelStateService);
    expect(service.filtersOpen()).toBe(false);

    expect(service.toggleFilters()).toBe(true);
    expect(localStorage.getItem(FILTERS_KEY)).toBe('1');

    TestBed.resetTestingModule();
    service = TestBed.inject(StudioPanelStateService);
    expect(service.filtersOpen()).toBe(true);
    service.setFiltersOpen(false);
    expect(localStorage.getItem(FILTERS_KEY)).toBe('0');
  });

  it('keeps the phone navigation drawer closed on every load', () => {
    let service = TestBed.inject(StudioPanelStateService);
    service.setMobileNavOpen(true);
    expect(service.mobileNavOpen()).toBe(true);

    TestBed.resetTestingModule();
    service = TestBed.inject(StudioPanelStateService);
    expect(service.mobileNavOpen()).toBe(false);
  });

  it('removes the posture keys of the retired activity-bar layout', () => {
    localStorage.setItem('atp.studio.panelState.v1', JSON.stringify({ active: 'filters', visible: true }));
    localStorage.setItem('atp.studio.sidebarWidth', '320');
    localStorage.setItem('atp.studio.activityBarSide', 'right');
    TestBed.inject(StudioPanelStateService);

    expect(localStorage.getItem('atp.studio.panelState.v1')).toBeNull();
    expect(localStorage.getItem('atp.studio.sidebarWidth')).toBeNull();
    expect(localStorage.getItem('atp.studio.activityBarSide')).toBeNull();
  });

  it('opens the surfaces the retired sidebar panels became', () => {
    const service = TestBed.inject(StudioPanelStateService);
    const tabs = TestBed.inject(StudioTabStateService);

    service.open('chats');
    expect(tabs.activeTab()).toEqual({ kind: 'welcome', page: 'chats' });
    expect(service.active()).toBe('chats');
    expect(service.visible()).toBe(true);

    service.open('explorer');
    expect(tabs.activeTab()).toEqual({ kind: 'welcome', page: 'projects' });
    expect(service.visible()).toBe(true);

    service.open('filters');
    expect(tabs.activeTab()?.kind).toBe('board');
    expect(service.filtersOpen()).toBe(true);
    expect(service.visible()).toBe(true);

    tabs.open({ kind: 'feed' });
    expect(service.visible()).toBe(false);
  });
});
