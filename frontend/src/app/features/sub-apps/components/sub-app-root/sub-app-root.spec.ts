import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { SUB_APPS } from '../../sub-app.registry';
import { SUB_APP_START_KEY } from '../../services/sub-app-route.service';
import { SubAppRootComponent } from './sub-app-root';

function setHash(hash: string): void {
  window.history.replaceState(null, '', window.location.pathname + window.location.search + hash);
}

describe('SubAppRootComponent', () => {
  const originalHash = window.location.hash;
  let storedChoice: string | null;
  let fixture: ComponentFixture<SubAppRootComponent>;

  const find = (id: string) => document.querySelector<HTMLElement>(`[data-testid="${id}"]`);
  async function open(dates: Record<string, string | null> = {}): Promise<void> {
    fixture = TestBed.createComponent(SubAppRootComponent);
    TestBed.inject(HttpTestingController).expectOne('/api/operator/sub-apps/reviews').flush(dates);
    await fixture.whenStable();
  }
  /** The page of the sub-app reads its projects; there is none here. */
  async function shows(id: string): Promise<void> {
    await vi.waitFor(() => {
      fixture.detectChanges();
      for (const read of TestBed.inject(HttpTestingController).match('/api/v1/workspaces')) read.flush([]);
      expect(find(id)).not.toBeNull();
    }, { timeout: 10_000 });
  }

  beforeEach(() => {
    storedChoice = localStorage.getItem(SUB_APP_START_KEY);
    localStorage.removeItem(SUB_APP_START_KEY);
    setHash('#/apps/morning-round');
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
  });

  afterEach(() => {
    TestBed.resetTestingModule();
    vi.restoreAllMocks();
    if (storedChoice === null) localStorage.removeItem(SUB_APP_START_KEY);
    else localStorage.setItem(SUB_APP_START_KEY, storedChoice);
    setHash(originalHash);
  });

  it('frames the page with its name, the Experiment label and the way back', async () => {
    await open();
    await shows('morning-round-empty');
    expect(find('sub-app-name')?.textContent).toBe('Morning round');
    expect(find('sub-app-state')?.textContent?.trim()).toBe('Experiment');
    find('sub-app-studio')!.click();
    await fixture.whenStable();
    expect(window.location.hash).toBe('');
    expect(find('sub-app-root')).toBeNull();
  });

  it('shows the installation date even when the phone hides the Experiment label', async () => {
    await open({ 'morning-round': '2027-02-21' });
    await shows('morning-round-empty');
    find('sub-app-studio-options')!.click();
    await fixture.whenStable();
    expect(document.body.textContent).toContain('Review on 21 February 2027');
    expect(document.body.textContent).not.toContain('24 January 2027');
  });

  it('sets and clears the start choice in the menu of the control', async () => {
    await open();
    await shows('morning-round-empty');
    for (const [stored, hint] of [['morning-round', 'Off. Studio opens as usual.'], [null, 'On. Morning round opens first.']] as const) {
      find('sub-app-studio-options')!.click();
      await fixture.whenStable();
      const row = find('sub-app-studio-menu-item-open-at-start')!;
      expect(row.textContent).toContain(hint);
      row.click();
      await fixture.whenStable();
      expect(localStorage.getItem(SUB_APP_START_KEY)).toBe(stored);
    }
  });

  it('offers "Try again" when the page does not load', async () => {
    vi.spyOn(SUB_APPS[0], 'load').mockRejectedValueOnce(new Error('offline'));
    await open();
    await shows('sub-app-error');
    find('sub-app-retry')!.click();
    await shows('morning-round-empty');
  });
});
