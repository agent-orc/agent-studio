import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { MOBILE_THEME } from '../../models/mobile-theme';
import { MobileBadgesService } from '../../services/mobile-badges.service';
import { MobileRouteService } from '../../services/mobile-route.service';
import { MobileRootComponent } from './mobile-root';

function setHash(hash: string): void {
  window.history.replaceState(null, '', window.location.pathname + window.location.search + hash);
}

async function settle(fixture: ComponentFixture<MobileRootComponent>): Promise<void> {
  for (let round = 0; round < 3; round++) {
    await fixture.whenStable();
    await new Promise(resolve => setTimeout(resolve, 0));
  }
}

describe('MobileRootComponent', () => {
  const originalHash = window.location.hash;
  let fixture: ComponentFixture<MobileRootComponent>;
  let root: HTMLElement;

  beforeEach(async () => {
    setHash('#/m/decide');
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
        { provide: MOBILE_THEME, useValue: { preference: signal('light'), set: vi.fn() } },
      ],
    });
    fixture = TestBed.createComponent(MobileRootComponent);
    root = fixture.nativeElement as HTMLElement;
    await vi.waitFor(async () => {
      await settle(fixture);
      expect(root.querySelector('[data-testid="mobile-page-title"]')).not.toBeNull();
    }, { timeout: 10_000 });
  });

  afterEach(() => {
    TestBed.resetTestingModule();
    vi.restoreAllMocks();
    setHash(originalHash);
  });

  it('shows the open page and the four tabs with Decide marked', () => {
    expect(root.querySelector('[data-testid="mobile-page-title"]')?.textContent).toBe('Decide');
    const tabs = [...root.querySelectorAll<HTMLAnchorElement>('[data-testid^="mobile-tab-"]')];
    expect(tabs.map(tab => tab.textContent?.trim())).toEqual(['Decide', 'Read', 'Team', 'Now']);
    expect(tabs.map(tab => tab.getAttribute('href'))).toEqual(['#/m/decide', '#/m/read', '#/m/team', '#/m/now']);
    expect(tabs[0].getAttribute('aria-current')).toBe('page');
    expect(tabs[1].getAttribute('aria-current')).toBeNull();
  });

  it('opens another page from its tab', async () => {
    root.querySelector<HTMLAnchorElement>('[data-testid="mobile-tab-team"]')!.click();
    expect(window.location.hash).toBe('#/m/team');
    await vi.waitFor(async () => {
      await settle(fixture);
      expect(root.querySelector('[data-testid="mobile-page-title"]')?.textContent).toBe('Team');
    }, { timeout: 10_000 });
  });

  it('shows the badge a page sets on its tab', async () => {
    TestBed.inject(MobileBadgesService).set('decide', 6);
    await settle(fixture);
    expect(root.querySelector('[data-testid="mobile-tab-decide"] .count-badge')?.textContent?.trim()).toBe('6');
    TestBed.inject(MobileBadgesService).set('decide', 0);
    await settle(fixture);
    expect(root.querySelector('[data-testid="mobile-tab-decide"] .count-badge')).toBeNull();
  });

  it('hides the navigation bar on a sub-page', async () => {
    TestBed.inject(MobileRouteService).open('read', ['doc-1']);
    await settle(fixture);
    expect(root.querySelector('[data-testid="mobile-tabs"]')).toBeNull();
  });

  it('keeps the scroll position of each page', async () => {
    const scroller = root.querySelector<HTMLElement>('[data-testid="mobile-scroll"]')!;
    let top = 0;
    Object.defineProperty(scroller, 'scrollTop', { configurable: true, get: () => top, set: value => { top = value; } });
    top = 240;
    scroller.dispatchEvent(new Event('scroll'));
    TestBed.inject(MobileRouteService).open('read');
    await vi.waitFor(async () => {
      await settle(fixture);
      expect(root.querySelector('[data-testid="mobile-page-title"]')?.textContent).toBe('Read');
    }, { timeout: 10_000 });
    expect(top).toBe(0);
    TestBed.inject(MobileRouteService).open('decide');
    await settle(fixture);
    expect(top).toBe(240);
  });

  it('opens the menu from the page header', async () => {
    root.querySelector<HTMLButtonElement>('[data-testid="mobile-menu-button"]')!.click();
    await settle(fixture);
    expect(root.querySelector('[data-testid="mobile-menu"]')).not.toBeNull();
    expect(root.querySelector('[data-testid="mobile-open-full-studio"]')?.textContent).toContain('Open the full Studio');
  });
});
