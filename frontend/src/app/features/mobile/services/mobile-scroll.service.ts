import { Injectable, Injector, afterNextRender, inject } from '@angular/core';

/** Keeps the place in the scroll area while fresh data replaces the shown data (AGT-5399). */
@Injectable({ providedIn: 'root' })
export class MobileScrollService {
  private readonly injector = inject(Injector);
  private scroller: HTMLElement | null = null;

  attach(scroller: HTMLElement): void {
    this.scroller = scroller;
  }

  /** Runs `update` and moves the scroll area so the first visible card or row stays where it is. */
  keep(update: () => void): void {
    const scroller = this.scroller;
    const top = scroller?.getBoundingClientRect().top ?? 0;
    const anchor = scroller && scroller.scrollTop > 0
      ? [...scroller.querySelectorAll<HTMLElement>('.m-card, .m-row')].find(element => element.getBoundingClientRect().bottom > top) : null;
    if (!scroller || !anchor) {
      update();
      return;
    }
    const before = anchor.getBoundingClientRect().top;
    // Safari has no scroll anchoring of its own; where it exists it must not correct a second time.
    scroller.style.setProperty('overflow-anchor', 'none');
    update();
    afterNextRender(() => {
      if (anchor.isConnected) scroller.scrollTop += anchor.getBoundingClientRect().top - before;
      requestAnimationFrame(() => scroller.style.removeProperty('overflow-anchor'));
    }, { injector: this.injector });
  }
}
