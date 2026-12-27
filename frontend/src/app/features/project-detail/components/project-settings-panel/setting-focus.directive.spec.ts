/* eslint-disable @angular-eslint/component-max-inline-declarations -- test-only host for the directive */
import { ChangeDetectionStrategy, Component, provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import { SettingFocusDirective } from './setting-focus.directive';

@Component({
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [SettingFocusDirective],
  template: `<section appSettingFocus [focusSettingKey]="key()">
    @if (loaded()) { <div data-setting-key="integration-branch"><input data-testid="branch" /></div> }
    <div data-setting-key="repository-visibility"><button type="button">Private</button></div>
    <div data-setting-key="repository-path server-checkout"><input data-testid="path" [disabled]="busy()" /></div>
    <div data-setting-key="verify-definition"><button type="button">Preview</button>
      <details><summary>Override</summary><textarea></textarea></details></div>
  </section>`,
})
class HostComponent {
  readonly key = signal<string | undefined>(undefined);
  readonly loaded = signal(false);
  readonly busy = signal(false);
}

describe('SettingFocusDirective', () => {
  it('focuses the named setting once its card renders, and moves with the key', async () => {
    await TestBed.configureTestingModule({
      imports: [HostComponent],
      providers: [provideZonelessChangeDetection()],
    }).compileComponents();
    const fixture = TestBed.createComponent(HostComponent);
    document.body.appendChild(fixture.nativeElement);
    fixture.componentInstance.key.set('integration-branch');
    fixture.detectChanges();
    await Promise.resolve();
    const root = fixture.nativeElement as HTMLElement;
    expect(root.querySelector('[aria-current]')).toBeNull();

    fixture.componentInstance.loaded.set(true);
    fixture.detectChanges();
    await new Promise(resolve => setTimeout(resolve));
    const branch = root.querySelector('[data-setting-key="integration-branch"]')!;
    expect(branch.getAttribute('aria-current')).toBe('location');
    expect(document.activeElement).toBe(root.querySelector('[data-testid="branch"]'));

    fixture.componentInstance.key.set('repository-visibility');
    fixture.detectChanges();
    await new Promise(resolve => setTimeout(resolve));
    expect(branch.hasAttribute('aria-current')).toBe(false);
    const visibility = root.querySelector<HTMLElement>('[data-setting-key="repository-visibility"]')!;
    expect(visibility.getAttribute('aria-current')).toBe('location');
    expect(document.activeElement).toBe(visibility);
    fixture.destroy();
  });

  it('finds a row that answers for several keys and focuses its field once it is enabled', async () => {
    await TestBed.configureTestingModule({
      imports: [HostComponent],
      providers: [provideZonelessChangeDetection()],
    }).compileComponents();
    const fixture = TestBed.createComponent(HostComponent);
    document.body.appendChild(fixture.nativeElement);
    fixture.componentInstance.busy.set(true);
    fixture.componentInstance.key.set('server-checkout');
    fixture.detectChanges();
    await new Promise(resolve => setTimeout(resolve));
    const row = (fixture.nativeElement as HTMLElement).querySelector('[data-setting-key~="server-checkout"]')!;
    expect(document.activeElement).toBe(row);

    fixture.componentInstance.busy.set(false);
    fixture.detectChanges();
    await new Promise(resolve => setTimeout(resolve));
    expect(document.activeElement).toBe(row.querySelector('input'));

    // A card above that loads later pushes the row away; it follows until the person acts.
    const scrolled = vi.fn();
    (row as HTMLElement).scrollIntoView = scrolled;
    fixture.componentInstance.loaded.set(true);
    fixture.detectChanges();
    await new Promise(resolve => setTimeout(resolve));
    expect(scrolled).toHaveBeenCalled();
    row.dispatchEvent(new Event('wheel', { bubbles: true }));
    scrolled.mockClear();
    fixture.componentInstance.loaded.set(false);
    fixture.detectChanges();
    await new Promise(resolve => setTimeout(resolve));
    expect(scrolled).not.toHaveBeenCalled();
    fixture.destroy();
  });

  it('focuses the row when its only field is inside a closed disclosure', async () => {
    await TestBed.configureTestingModule({
      imports: [HostComponent],
      providers: [provideZonelessChangeDetection()],
    }).compileComponents();
    const fixture = TestBed.createComponent(HostComponent);
    document.body.appendChild(fixture.nativeElement);
    fixture.componentInstance.key.set('verify-definition');
    fixture.detectChanges();
    await new Promise(resolve => setTimeout(resolve));
    expect(document.activeElement)
      .toBe((fixture.nativeElement as HTMLElement).querySelector('[data-setting-key="verify-definition"]'));
    fixture.destroy();
  });
});
