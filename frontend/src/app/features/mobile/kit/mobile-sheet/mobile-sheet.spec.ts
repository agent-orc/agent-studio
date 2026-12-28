/* eslint-disable @angular-eslint/component-max-inline-declarations -- test-only host that projects controls into the sheet */
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { ChangeDetectionStrategy, Component, provideZonelessChangeDetection, signal } from '@angular/core';
import { MobileSheetComponent } from './mobile-sheet';

@Component({
  imports: [MobileSheetComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `<app-mobile-sheet label="Menu" [(open)]="open"><button type="button" id="first">First</button><button type="button" id="last">Last</button></app-mobile-sheet>`,
})
class SheetHostComponent {
  readonly open = signal(false);
}

describe('MobileSheetComponent', () => {
  let fixture: ComponentFixture<SheetHostComponent>;
  let root: HTMLElement;

  beforeEach(async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
    fixture = TestBed.createComponent(SheetHostComponent);
    root = fixture.nativeElement as HTMLElement;
    document.body.appendChild(root);
    await fixture.whenStable();
  });

  afterEach(() => {
    root.remove();
    TestBed.resetTestingModule();
    vi.restoreAllMocks();
  });

  async function waitForSheet(expectState: () => void): Promise<void> {
    await vi.waitFor(async () => {
      await fixture.whenStable();
      expectState();
    }, { timeout: 10_000 });
  }

  /** Opens the sheet and waits until it has taken the focus, its last step. */
  async function openSheet(): Promise<void> {
    fixture.componentInstance.open.set(true);
    await waitForSheet(() => {
      expect(root.querySelector('[role="dialog"]')).not.toBeNull();
      expect(document.activeElement?.id).toBe('first');
    });
  }

  it('opens as a dialog with a history entry and focuses its first control', async () => {
    const push = vi.spyOn(window.history, 'pushState');
    await openSheet();
    expect(root.querySelector('[role="dialog"]')?.getAttribute('aria-label')).toBe('Menu');
    expect(push).toHaveBeenCalledOnce();
    expect(document.activeElement?.id).toBe('first');
  });

  it('closes with Escape and drops its history entry', async () => {
    await openSheet();
    const back = vi.spyOn(window.history, 'back').mockImplementation(() => undefined);
    root.querySelector('[role="dialog"]')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await waitForSheet(() => {
      expect(fixture.componentInstance.open()).toBe(false);
      expect(root.querySelector('[role="dialog"]')).toBeNull();
    });
    expect(back).toHaveBeenCalledOnce();
  });

  it('closes with a tap outside', async () => {
    await openSheet();
    vi.spyOn(window.history, 'back').mockImplementation(() => undefined);
    root.querySelector<HTMLButtonElement>('[data-testid="mobile-sheet-backdrop"]')!.click();
    await waitForSheet(() => {
      expect(fixture.componentInstance.open()).toBe(false);
      expect(root.querySelector('[role="dialog"]')).toBeNull();
    });
  });

  it('closes when the browser goes back', async () => {
    await openSheet();
    window.history.replaceState(null, '', window.location.href);
    window.dispatchEvent(new PopStateEvent('popstate'));
    await waitForSheet(() => {
      expect(fixture.componentInstance.open()).toBe(false);
      expect(root.querySelector('[role="dialog"]')).toBeNull();
    });
  });

  it('keeps the focus inside', async () => {
    await openSheet();
    const last = root.querySelector<HTMLButtonElement>('#last')!;
    last.focus();
    const tab = new KeyboardEvent('keydown', { key: 'Tab', bubbles: true, cancelable: true });
    last.dispatchEvent(tab);
    expect(tab.defaultPrevented).toBe(true);
    expect(document.activeElement?.id).toBe('first');
  });

  it('keeps Escape for the sheet that lies on top of it', async () => {
    await openSheet();
    const own = window.history.state as Record<string, unknown>;
    window.history.replaceState({ ...own, mobileSheet: -1 }, '');
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', cancelable: true }));
    expect(fixture.componentInstance.open()).toBe(true);
    window.history.replaceState(own, '');
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', cancelable: true }));
    expect(fixture.componentInstance.open()).toBe(false);
  });
});
