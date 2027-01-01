import { ChangeDetectionStrategy, Component, computed, inject, input, signal } from '@angular/core';
import { DomSanitizer, type SafeResourceUrl } from '@angular/platform-browser';
import { liveRoute, milestoneTime, type MilestoneViewChange } from '../models/milestone';

/**
 * Before and after of one milestone's views (AGT-5026). The before
 * screenshot shows at once; "Load live after" opens the view's Studio route
 * in a frame of the Studio itself (same origin). A view whose screenshots
 * name no route shows its after screenshot instead.
 */
@Component({
  selector: 'app-milestone-ui-change',
  templateUrl: './milestone-ui-change.html',
  styleUrl: './milestone-ui-change.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class MilestoneUiChangeComponent {
  readonly views = input.required<readonly MilestoneViewChange[]>();
  /** Milestone id, for unique element ids. */
  readonly milestoneId = input.required<string>();

  private readonly sanitizer = inject(DomSanitizer);
  private readonly chosen = signal(0);
  protected readonly liveOpen = signal(false);

  protected readonly index = computed(() => Math.min(this.chosen(), Math.max(0, this.views().length - 1)));
  protected readonly view = computed<MilestoneViewChange | null>(() => this.views()[this.index()] ?? null);
  protected readonly route = computed(() => liveRoute(this.view()?.route ?? null));
  /** The Studio itself at the view's hash route; built only from a checked `#/...` route. */
  protected readonly liveUrl = computed<SafeResourceUrl | null>(() => {
    const route = this.route();
    if (!route || !this.liveOpen()) return null;
    const { origin, pathname, search } = window.location;
    return this.sanitizer.bypassSecurityTrustResourceUrl(`${origin}${pathname}${search}${route}`);
  });
  protected readonly time = milestoneTime;

  protected choose(value: string): void {
    this.chosen.set(Number(value) || 0);
    this.liveOpen.set(false);
  }

  protected toggleLive(): void {
    this.liveOpen.update(open => !open);
  }
}
