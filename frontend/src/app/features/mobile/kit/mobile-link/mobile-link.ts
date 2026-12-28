import { Directive, computed, inject, input, output } from '@angular/core';
import { mobileRoutePath, type MobilePageId } from '../../models/mobile-route';
import { MobileRouteService } from '../../services/mobile-route.service';

/**
 * A link to a page of the phone view, `<a appMobileLink="team" [subPath]="['member', id]">`.
 * It has a real address; a plain tap goes through the phone route, so the
 * in-app back button knows where the page was opened.
 */
@Directive({
  selector: 'a[appMobileLink]',
  host: { '[attr.href]': 'href()', '(click)': 'open($event)' },
})
export class MobileLinkDirective {
  private readonly route = inject(MobileRouteService);
  readonly page = input.required<MobilePageId>({ alias: 'appMobileLink' });
  readonly subPath = input<readonly string[]>([]);
  /** A plain tap, before the page opens, so its owner can prepare it. */
  readonly opening = output<void>();
  protected readonly href = computed(() => '#' + mobileRoutePath({ page: this.page(), subPath: this.subPath() }));

  protected open(event: MouseEvent): void {
    if (event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
    event.preventDefault();
    this.opening.emit();
    this.route.open(this.page(), this.subPath());
  }
}
