import { Directive, ElementRef, OnDestroy, effect, inject, input } from '@angular/core';

/**
 * AGT-3580 - a remedy link opens the project setting that owns the fix. The
 * Settings rail renders its cards lazily, so this watches the panel until the
 * field marked `data-setting-key="<key>"` exists, then scrolls it into view,
 * marks it `aria-current="location"`, and moves focus there. Cards above the
 * field that finish loading later push it away, so it is brought back until the
 * person scrolls, clicks or types.
 * Same shape as `PipelineStepFocusDirective` for pipeline rows.
 */
@Directive({
  selector: '[appSettingFocus]',
  standalone: true,
  host: {
    '(wheel)': 'takeOver()',
    '(touchmove)': 'takeOver()',
    '(pointerdown)': 'takeOver()',
    '(keydown)': 'takeOver()',
  },
})
export class SettingFocusDirective implements OnDestroy {
  readonly focusSettingKey = input<string | undefined>();

  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly observer = new MutationObserver(() => this.focusMatchingSetting());
  private focused: HTMLElement | null = null;
  private focusedKey: string | undefined;
  private following = false;

  constructor() {
    this.observer.observe(this.host.nativeElement, {
      childList: true, subtree: true, attributes: true, attributeFilter: ['disabled'],
    });
    effect(() => {
      this.focusSettingKey();
      queueMicrotask(() => this.focusMatchingSetting());
    });
  }

  ngOnDestroy(): void {
    this.observer.disconnect();
  }

  protected takeOver(): void {
    this.following = false;
  }

  private focusMatchingSetting(): void {
    const key = this.focusSettingKey();
    if (!key) {
      this.clear();
      return;
    }
    if (key === this.focusedKey && this.focused?.isConnected) {
      // The field was still disabled when the link landed on its row.
      if (document.activeElement === this.focused) this.controlOf(this.focused)?.focus({ preventScroll: true });
      if (this.following) this.focused.scrollIntoView?.({ block: 'center' });
      return;
    }
    // A row can answer for several keys, and a notice without content is hidden.
    const target = Array.from(this.host.nativeElement.querySelectorAll<HTMLElement>('[data-setting-key]'))
      .find(element => element.dataset['settingKey']!.split(' ').includes(key) && (element.checkVisibility?.() ?? true));
    if (!target) return;

    this.clear();
    this.focused = target;
    this.focusedKey = key;
    target.setAttribute('aria-current', 'location');
    this.following = true;
    target.scrollIntoView?.({ block: 'center' });
    // A text field or select takes focus; a choice of buttons does not, since
    // focusing one option reads as a preselection. The field itself takes it.
    const control = this.controlOf(target);
    if (!control && !target.hasAttribute('tabindex')) target.tabIndex = -1;
    (control ?? target).focus({ preventScroll: true });
  }

  /** The first field a person can reach now: not disabled and not inside a closed disclosure. */
  private controlOf(target: HTMLElement): HTMLElement | null {
    return Array.from(target.querySelectorAll<HTMLElement>('input, select, textarea'))
      .find(control => !control.matches(':disabled') && !control.closest('details:not([open])')) ?? null;
  }

  private clear(): void {
    this.focused?.removeAttribute('aria-current');
    this.focused = null;
    this.focusedKey = undefined;
  }
}
