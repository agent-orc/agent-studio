import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { MOBILE_THEME } from '../../models/mobile-theme';
import { MobileBadgesService } from '../../services/mobile-badges.service';
import { MobileRouteService } from '../../services/mobile-route.service';
import { MobileNowService } from '../../pages/now/services/mobile-now.service';
import { ReadingListStore } from '../../pages/read/state/reading-list.store';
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

/** Waits until the page shows the expected state; one read after a fixed number of rounds can hit a state in between. */
async function waitForPage(fixture: ComponentFixture<MobileRootComponent>, expectState: () => void): Promise<void> {
  await vi.waitFor(async () => {
    await settle(fixture);
    expectState();
  }, { timeout: 10_000 });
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
    await waitForPage(fixture, () => {
      expect(root.querySelector('[data-testid="mobile-page-title"]')).not.toBeNull();
    });
  });

  afterEach(() => {
    TestBed.resetTestingModule();
    vi.restoreAllMocks();
    setHash(originalHash);
  });

  it('shows the open page and the five tabs with Decide marked', () => {
    expect(root.querySelector('[data-testid="mobile-page-title"]')?.textContent).toBe('Decide');
    const tabs = [...root.querySelectorAll<HTMLAnchorElement>('[data-testid^="mobile-tab-"]')];
    expect(tabs.map(tab => tab.textContent?.trim())).toEqual(['Today', 'Decide', 'Projects', 'Read', 'Team']);
    expect(tabs.map(tab => tab.getAttribute('href'))).toEqual(['#/m/today', '#/m/decide', '#/m/projects', '#/m/read', '#/m/team']);
    expect(tabs[1].getAttribute('aria-current')).toBe('page');
    expect(tabs[0].getAttribute('aria-current')).toBeNull();
  });

  it('opens another page from its tab', async () => {
    root.querySelector<HTMLAnchorElement>('[data-testid="mobile-tab-team"]')!.click();
    expect(window.location.hash).toBe('#/m/team');
    await waitForPage(fixture, () => {
      expect(root.querySelector('[data-testid="mobile-page-title"]')?.textContent).toBe('Team');
    });
  });

  it('shows the badge a page sets on its tab', async () => {
    fixture.debugElement.injector.get(MobileBadgesService).set('decide', 6);
    await waitForPage(fixture, () => {
      expect(root.querySelector('[data-testid="mobile-tab-decide"] .count-badge')?.textContent?.trim()).toBe('6');
    });
    fixture.debugElement.injector.get(MobileBadgesService).set('decide', 0);
    await waitForPage(fixture, () => {
      expect(root.querySelector('[data-testid="mobile-tab-decide"] .count-badge')).toBeNull();
    });
  });

  it('hides the navigation bar on a sub-page', async () => {
    expect(root.querySelector('[data-testid="mobile-tabs"]')).not.toBeNull();
    TestBed.inject(MobileRouteService).open('read', ['PROJ-1', 'doc-1']);
    await waitForPage(fixture, () => {
      // The bar goes before the code of the page has loaded; only the loaded page could change the address.
      expect(root.querySelector('app-read-document')).not.toBeNull();
      expect(root.querySelector('[data-testid="mobile-tabs"]')).toBeNull();
    });
    expect(window.location.hash).toBe('#/m/read/PROJ-1/doc-1');
  });

  it('leads from a Read address with one part to the list, with the navigation bar', async () => {
    TestBed.inject(MobileRouteService).open('read', ['doc-1']);
    expect(window.location.hash).toBe('#/m/read/doc-1');
    await waitForPage(fixture, () => {
      expect(window.location.hash).toBe('#/m/read');
      expect(root.querySelector('app-read-list')).not.toBeNull();
      expect(root.querySelector('[data-testid="mobile-tabs"]')).not.toBeNull();
    });
  });

  it('keeps the scroll position of each page', async () => {
    const scroller = root.querySelector<HTMLElement>('[data-testid="mobile-scroll"]')!;
    let top = 0;
    Object.defineProperty(scroller, 'scrollTop', { configurable: true, get: () => top, set: value => { top = value; } });
    top = 240;
    scroller.dispatchEvent(new Event('scroll'));
    TestBed.inject(MobileRouteService).open('read');
    await waitForPage(fixture, () => {
      expect(root.querySelector('[data-testid="mobile-page-title"]')?.textContent).toBe('Read');
      expect(top).toBe(0);
    });
    TestBed.inject(MobileRouteService).open('decide');
    await waitForPage(fixture, () => {
      expect(root.querySelector('[data-testid="mobile-page-title"]')?.textContent).toBe('Decide');
      expect(top).toBe(240);
    });
  });

  /** Every card and row is 100 px high and stands below the one before it; jsdom has no layout of its own. */
  function layOut(scroller: HTMLElement): void {
    let top = 0;
    Object.defineProperty(scroller, 'scrollTop', { configurable: true, get: () => top, set: value => { top = value; } });
    vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockImplementation(function (this: HTMLElement) {
      const index = [...scroller.querySelectorAll('.m-card, .m-row')].indexOf(this);
      return new DOMRect(0, index < 0 ? 0 : index * 100 - top, 390, 100);
    });
  }

  it('keeps the place on the Now page when a fresh answer adds a card above it', async () => {
    const http = TestBed.inject(HttpTestingController);
    const answer = (problems: object[]) => http.expectOne('/api/operator/now').flush({
      at: '2026-12-27T10:00:00Z', timeZone: 'UTC', health: { state: 'good', problems }, counts: null, days: null, running: [], version: null,
      subscriptions: [], unavailable: [],
    });
    // The usage in the header of the page before.
    answer([]);
    TestBed.inject(MobileRouteService).open('now');
    await waitForPage(fixture, () => expect(root.querySelector('[data-testid="mobile-page-now"]')).not.toBeNull());
    expect(root.querySelector('[data-testid="mobile-tabs"]')).toBeNull();
    answer([]);
    await waitForPage(fixture, () => expect(root.querySelector('[data-testid="mobile-now-days"]')).not.toBeNull());
    const scroller = root.querySelector<HTMLElement>('[data-testid="mobile-scroll"]')!;
    layOut(scroller);
    scroller.scrollTop = 120;
    TestBed.inject(MobileNowService).refresh();
    answer([{ level: 'slow', text: 'The queue is slow.', target: '#/board' }]);
    await waitForPage(fixture, () => expect(root.querySelector('[data-testid="mobile-now-problem"]')).not.toBeNull());
    expect(scroller.scrollTop).toBe(220);
  });

  it('keeps the place in the Read list when a fresh answer adds a document above it', async () => {
    const http = TestBed.inject(HttpTestingController);
    const answer = (ids: string[]) => http.expectOne('/api/workbenches?view=brief').flush({ count: ids.length, projects: [{
      id: 'PROJ-1', name: 'Demo', documents: ids.map((id, index) => ({
        id, key: null, title: id, kind: 'concept', updatedAt: new Date(Date.UTC(2026, 0, 20 - index)).toISOString(), sentence: '', minutes: 1,
        questions: 0, current: true,
      })),
    }] });
    const rows = () => [...root.querySelectorAll('[data-testid="read-row"] h3')].map(row => row.textContent);
    TestBed.inject(MobileRouteService).open('read');
    await waitForPage(fixture, () => expect(root.querySelector('app-read-list')).not.toBeNull());
    answer(['one', 'two', 'three']);
    await waitForPage(fixture, () => expect(rows()).toEqual(['one', 'two', 'three']));
    const scroller = root.querySelector<HTMLElement>('[data-testid="mobile-scroll"]')!;
    layOut(scroller);
    scroller.scrollTop = 120;
    TestBed.inject(ReadingListStore).refresh();
    answer(['new', 'one', 'two', 'three']);
    await waitForPage(fixture, () => expect(rows()).toEqual(['new', 'one', 'two', 'three']));
    expect(scroller.scrollTop).toBe(220);
  });

  it('opens the menu from the page header', async () => {
    root.querySelector<HTMLButtonElement>('[data-testid="mobile-menu-button"]')!.click();
    await waitForPage(fixture, () => {
      expect(root.querySelector('[data-testid="mobile-menu"]')).not.toBeNull();
      expect(root.querySelector('[data-testid="mobile-open-full-studio"]')?.textContent).toContain('Open the full Studio');
    });
  });
});
