import { DestroyRef, Injectable, inject, signal } from '@angular/core';
import { ConfirmDialogService } from '@studio/ui/services/confirm-dialog.service';
import { parseSubAppRoute } from '../models/sub-app-route';
import { SubAppRouteService } from './sub-app-route.service';

/**
 * Asks before the person leaves the sub-app while its page would lose
 * something: at "Studio", at a link to another page, at browser Back or a typed
 * address, and when the tab closes. The frame provides one instance per visit;
 * the page says in `loss` what is at stake, null while nothing is.
 */
@Injectable()
export class SubAppLeaveGuard {
  private readonly dialog = inject(ConfirmDialogService);
  private readonly route = inject(SubAppRouteService);
  /** The person agreed, so the steps that follow are not asked about again. */
  private agreed = false;

  readonly loss = signal<{ readonly title: string; readonly message: string } | null>(null);

  constructor() {
    const onClick = (event: MouseEvent) => this.follow(event);
    const onUnload = (event: BeforeUnloadEvent) => { if (this.atStake()) event.preventDefault(); };
    const stopAsking = this.route.askBeforeLeaving(() => this.hold());
    window.addEventListener('beforeunload', onUnload);
    document.addEventListener('click', onClick);
    inject(DestroyRef).onDestroy(() => {
      stopAsking();
      window.removeEventListener('beforeunload', onUnload);
      document.removeEventListener('click', onClick);
    });
  }

  /** Runs `leave` at once, or after the person agreed to the loss. */
  run(leave: () => void): void {
    const loss = this.loss();
    if (!loss || this.agreed) {
      leave();
      return;
    }
    void this.dialog.confirm({ ...loss, kind: 'primary', confirmLabel: 'Leave', cancelLabel: 'Stay' }).then(agreed => {
      if (!agreed) return;
      this.agreed = true;
      leave();
    });
  }

  private atStake(): boolean {
    return this.loss() !== null && !this.agreed && this.route.active();
  }

  /** Back or a typed address: the page stays on top of the new address until the person agreed. */
  private hold(): boolean {
    if (!this.atStake()) return false;
    this.run(() => window.history.back());
    return true;
  }

  private follow(event: MouseEvent): void {
    const link = event.target instanceof Element ? event.target.closest<HTMLAnchorElement>('a[href]') : null;
    if (!link || event.defaultPrevented || event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
    if ((link.target && link.target !== '_self') || !this.atStake() || !this.leaves(link)) return;
    event.preventDefault();
    this.run(() => { window.location.href = link.href; });
  }

  private leaves(target: { readonly origin: string; readonly pathname: string; readonly search: string; readonly hash: string }): boolean {
    const { origin, pathname, search } = window.location;
    if (target.origin !== origin || target.pathname !== pathname || target.search !== search) return true;
    const route = parseSubAppRoute(target.hash);
    return route === null || route === 'unknown' || route.id !== this.route.route()?.id;
  }
}
