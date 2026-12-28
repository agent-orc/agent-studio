/* eslint-disable @angular-eslint/component-max-inline-declarations -- test-only host that projects controls into the sheet */
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { ChangeDetectionStrategy, Component, provideZonelessChangeDetection, signal } from '@angular/core';
import { By } from '@angular/platform-browser';
import { MobileSheetComponent } from './mobile-sheet';

@Component({
  imports: [MobileSheetComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `<app-mobile-sheet label="Menu" [swipe]="swipe()" [(open)]="open"><button type="button" id="first">First</button><button type="button" id="last">Last</button></app-mobile-sheet>`,
})
class SheetHostComponent {
  readonly open = signal(false);
  readonly swipe = signal(true);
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

  function touch(type: string, clientY: number): void {
    const event = new Event(type, { bubbles: true, cancelable: true });
    Object.defineProperty(event, 'touches', { value: [{ clientY }] });
    root.querySelector('[role="dialog"]')!.dispatchEvent(event);
  }

  function pull(from: number, to: number): void {
    touch('touchstart', from);
    touch('touchmove', to);
    touch('touchend', to);
  }

  it('closes with a long pull down, not with a short one or where swiping is off', async () => {
    await openSheet();
    vi.spyOn(window.history, 'back').mockImplementation(() => undefined);
    pull(100, 150);
    pull(200, 60);
    fixture.componentInstance.swipe.set(false);
    await fixture.whenStable();
    pull(100, 300);
    expect(fixture.componentInstance.open()).toBe(true);
    fixture.componentInstance.swipe.set(true);
    await fixture.whenStable();
    pull(100, 300);
    expect(fixture.componentInstance.open()).toBe(false);
  });

  it('runs the next step only after its history entry is gone', async () => {
    await openSheet();
    const sheet = fixture.debugElement.query(By.directive(MobileSheetComponent)).componentInstance as MobileSheetComponent;
    const next = vi.fn();
    vi.spyOn(window.history, 'back').mockImplementation(() => undefined);
    sheet.closeThen(next);
    expect(fixture.componentInstance.open()).toBe(false);
    expect(next).not.toHaveBeenCalled();
    window.dispatchEvent(new PopStateEvent('popstate'));
    expect(next).toHaveBeenCalledOnce();
  });

  it('keeps scroll keys from the page behind it and leaves their scrolling to the browser', async () => {
    await openSheet();
    const behind = vi.fn();
    document.addEventListener('keydown', behind);
    const press = (key: string) => {
      const event = new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true });
      root.querySelector('#first')!.dispatchEvent(event);
      return event.defaultPrevented;
    };
    const prevented = ['ArrowUp', 'ArrowDown', 'PageUp', 'PageDown', 'Home', 'End'].map(press);
    expect(prevented).not.toContain(true);
    expect(behind).not.toHaveBeenCalled();
    press('a');
    expect(behind).toHaveBeenCalledOnce();
    document.removeEventListener('keydown', behind);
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
