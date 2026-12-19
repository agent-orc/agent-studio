import {
  ApplicationRef, ComponentRef, Directive, ElementRef, EnvironmentInjector, Injector, OnDestroy,
  createComponent, effect, inject, input, signal,
} from '@angular/core';
import { ModalStackService } from '@studio/ui/services/modal-stack.service';
import {
  OverlayPortalService, type ConnectedOverlayPositionRef, type OverlayPortalRef,
} from '@studio/ui/services/overlay-portal.service';
import { HoverInspectorPopoverComponent } from './components/hover-inspector-popover/hover-inspector-popover.component';
import { hoverInspectorKey, type HoverInspectorTarget } from './hover-inspector.model';

let nextPanelId = 0;

/** True while some part of the anchor is inside the viewport and every clipping ancestor. */
function anchorVisible(anchor: HTMLElement): boolean {
  if (!anchor.isConnected) return false;
  const rect = anchor.getBoundingClientRect();
  if (rect.width <= 0 && rect.height <= 0) return false;
  const outside = (box: { top: number; left: number; bottom: number; right: number }) =>
    rect.bottom <= box.top || rect.top >= box.bottom || rect.right <= box.left || rect.left >= box.right;
  if (outside({ top: 0, left: 0, bottom: window.innerHeight, right: window.innerWidth })) return false;
  for (let node = anchor.parentElement; node && node !== document.body; node = node.parentElement) {
    const style = getComputedStyle(node);
    if (/(auto|scroll|hidden|clip)/.test(`${style.overflowX} ${style.overflowY}`) && outside(node.getBoundingClientRect())) return false;
  }
  return true;
}

/**
 * Attaches the hover inspector to a chip (AGT-5028): pointing at the chip or
 * focusing it opens a fixed-position popover with the token, cost or
 * decision breakdown; leaving, Escape, an outside click or scrolling the chip
 * out of view closes it. Escape returns focus to the chip. A scroll that keeps
 * the chip visible (focus scrolling it into its lane) only moves the popover.
 *
 * The popover is created on first open and portaled into the body overlay
 * root, so a card's `overflow: hidden` or paint containment cannot clip it.
 * Placement goes through `OverlayPortalService`, which flips and clamps the
 * panel inside the viewport. One inspector is open at a time.
 *
 * Usage: `<button [appHoverInspector]="{ kind: 'decision', id: 'DEC-AGT-12' }">`.
 */
@Directive({
  selector: '[appHoverInspector]',
  standalone: true,
  host: {
    '[attr.aria-haspopup]': "target() ? 'dialog' : null",
    '[attr.aria-expanded]': 'target() ? isOpen() : null',
    '[attr.aria-controls]': 'isOpen() ? panelId : null',
    '(mouseenter)': 'onPointerEnter()',
    '(mouseleave)': 'onPointerLeave()',
    '(focusin)': 'onFocusIn()',
    '(focusout)': 'onFocusOut($event)',
  },
})
export class HoverInspectorDirective implements OnDestroy {
  /** Hover intent: passing over a chip on the way elsewhere stays quiet. */
  static readonly OPEN_DELAY_MS = 250;
  /** Grace period so the pointer can cross from the chip into the popover. */
  static readonly CLOSE_DELAY_MS = 150;
  static readonly GAP = 8;
  static readonly VIEWPORT_PADDING = 8;

  private static active: HoverInspectorDirective | null = null;

  readonly target = input<HoverInspectorTarget | null>(null, { alias: 'appHoverInspector' });

  readonly panelId = `hover-inspector-${++nextPanelId}`;
  readonly isOpen = signal(false);

  private readonly host: HTMLElement = inject(ElementRef<HTMLElement>).nativeElement;
  private readonly appRef = inject(ApplicationRef);
  private readonly environmentInjector = inject(EnvironmentInjector);
  private readonly injector = inject(Injector);
  private readonly overlayPortal = inject(OverlayPortalService);
  private readonly modalStack = inject(ModalStackService);

  private panel: ComponentRef<HoverInspectorPopoverComponent> | null = null;
  private portal: OverlayPortalRef | null = null;
  private position: ConnectedOverlayPositionRef | null = null;
  private listeners: AbortController | null = null;
  private releaseEscape: (() => void) | null = null;
  private openTimer: ReturnType<typeof setTimeout> | null = null;
  private closeTimer: ReturnType<typeof setTimeout> | null = null;
  private openKey: string | null = null;
  /** Set after Escape moved focus back to the chip, so that focus does not reopen it. */
  private suppressFocusOpen = false;

  /** A changed or removed target closes the popover; it never shows another chip's data. */
  private readonly closeOnTargetChange = effect(() => {
    const target = this.target();
    if (this.openKey !== null && (!target || hoverInspectorKey(target) !== this.openKey)) this.close();
  });

  ngOnDestroy(): void {
    this.close();
  }

  onPointerEnter(): void {
    this.cancelClose();
    if (this.isOpen() || !this.target()) return;
    this.cancelOpen();
    this.openTimer = setTimeout(() => {
      this.openTimer = null;
      this.open();
    }, HoverInspectorDirective.OPEN_DELAY_MS);
  }

  onPointerLeave(): void {
    this.suppressFocusOpen = false;
    this.cancelOpen();
    this.scheduleClose();
  }

  onFocusIn(): void {
    if (this.suppressFocusOpen) return;
    this.open();
  }

  onFocusOut(event: FocusEvent): void {
    this.suppressFocusOpen = false;
    const next = event.relatedTarget;
    if (next instanceof Node && (this.host.contains(next) || this.panelElement()?.contains(next))) return;
    this.cancelOpen();
    this.scheduleClose();
  }

  /** Opens the popover now; a no-op without a target or when already open. */
  open(): void {
    this.cancelOpen();
    this.cancelClose();
    const target = this.target();
    if (!target || this.isOpen()) return;
    HoverInspectorDirective.active?.close();
    HoverInspectorDirective.active = this;

    const panel = createComponent(HoverInspectorPopoverComponent, {
      environmentInjector: this.environmentInjector,
      elementInjector: this.injector,
    });
    panel.setInput('target', target);
    const element = panel.location.nativeElement as HTMLElement;
    element.id = this.panelId;
    this.appRef.attachView(panel.hostView);
    this.portal = this.overlayPortal.attachPanel(element);
    panel.changeDetectorRef.detectChanges();
    this.panel = panel;
    this.openKey = hoverInspectorKey(target);
    this.isOpen.set(true);

    this.position = this.overlayPortal.watchConnectedPosition(this.host, element, {
      preferredPlacement: 'below',
      alignment: 'start',
      gap: HoverInspectorDirective.GAP,
      viewportPadding: HoverInspectorDirective.VIEWPORT_PADDING,
    });
    this.bindDismissal(element);
  }

  /** Closes the popover; with `restoreFocus` the chip gets focus back. */
  close(options: { restoreFocus?: boolean } = {}): void {
    this.cancelOpen();
    this.cancelClose();
    if (HoverInspectorDirective.active === this) HoverInspectorDirective.active = null;
    if (!this.panel) return;
    const element = this.panel.location.nativeElement as HTMLElement;
    const focusInPanel = element.contains(document.activeElement);
    this.position?.dispose();
    this.position = null;
    this.listeners?.abort();
    this.listeners = null;
    this.releaseEscape?.();
    this.releaseEscape = null;
    this.portal?.dispose();
    this.portal = null;
    this.appRef.detachView(this.panel.hostView);
    this.panel.destroy();
    element.remove();
    this.panel = null;
    this.openKey = null;
    this.isOpen.set(false);
    if ((options.restoreFocus || focusInPanel) && this.host.isConnected) {
      // Focus returns to the chip without opening the popover again.
      this.suppressFocusOpen = true;
      this.host.focus({ preventScroll: true });
    }
  }

  private panelElement(): HTMLElement | null {
    return this.panel ? this.panel.location.nativeElement as HTMLElement : null;
  }

  private bindDismissal(element: HTMLElement): void {
    const listeners = new AbortController();
    this.listeners = listeners;
    const signal = listeners.signal;
    element.addEventListener('mouseenter', () => this.cancelClose(), { signal });
    element.addEventListener('mouseleave', () => this.scheduleClose(), { signal });
    element.addEventListener('focusin', () => this.cancelClose(), { signal });
    element.addEventListener('focusout', (event: FocusEvent) => {
      const next = event.relatedTarget;
      if (next instanceof Node && (element.contains(next) || this.host.contains(next))) return;
      this.scheduleClose();
    }, { signal });
    document.addEventListener('pointerdown', (event: Event) => {
      if (!(event.target instanceof Node)) return;
      if (this.host.contains(event.target) || element.contains(event.target)) return;
      this.close();
    }, { capture: true, signal });
    // Scrolling the page or a container of the chip (a board lane) closes the
    // popover once the chip left the visible area; while the chip stays in
    // view the position watcher moves the popover along.
    document.addEventListener('scroll', (event: Event) => {
      const scrolled = event.target;
      if (!(scrolled instanceof Node) || element.contains(scrolled)) return;
      if ((scrolled === document || scrolled.contains(this.host)) && !anchorVisible(this.host)) this.close();
    }, { capture: true, passive: true, signal });

    this.releaseEscape = this.modalStack.push('hover-inspector', () => {
      this.close({ restoreFocus: true });
      return true;
    });
  }

  private scheduleClose(): void {
    if (!this.isOpen()) return;
    this.cancelClose();
    this.closeTimer = setTimeout(() => {
      this.closeTimer = null;
      this.close();
    }, HoverInspectorDirective.CLOSE_DELAY_MS);
  }

  private cancelOpen(): void {
    if (this.openTimer !== null) clearTimeout(this.openTimer);
    this.openTimer = null;
  }

  private cancelClose(): void {
    if (this.closeTimer !== null) clearTimeout(this.closeTimer);
    this.closeTimer = null;
  }
}
