import { NgComponentOutlet } from '@angular/common';
import {
  ChangeDetectionStrategy, Component, DestroyRef, ElementRef, Injector, ViewEncapsulation, afterNextRender, computed, effect, inject, signal,
  untracked, viewChild, type Type,
} from '@angular/core';
import { CountBadgeComponent } from '@studio/ui/components/count-badge/count-badge.component';
import { MOBILE_PAGES, type MobilePage } from '../../mobile-pages';
import { MOBILE_MENU, type MobileMenu } from '../../kit/mobile-menu';
import { MobileStateComponent } from '../../kit/mobile-state/mobile-state';
import { MOBILE_DEFAULT_PAGE, isSubPath, mobileRoutePath, type MobilePageId } from '../../models/mobile-route';
import { ListenPlayerService } from '../../services/listen-player.service';
import { MobileBadgesService } from '../../services/mobile-badges.service';
import { DECIDE_LIST_HOST, DecideListService, DecideQuestionService } from '../../../decide';
import { VoiceAudio, VoiceConversation, VoiceLookups } from '../../../voice-conversation';
import { DecideOutboxService } from '../../services/decide-outbox.service';
import { MobileConnectionService } from '../../services/mobile-connection.service';
import { MobileDecideListHost } from '../../services/mobile-decide-list-host';
import { MobileInstallService } from '../../services/mobile-install.service';
import { MobileMessagesService } from '../../services/mobile-messages.service';
import { MobileRouteService } from '../../services/mobile-route.service';
import { MobileScrollService } from '../../services/mobile-scroll.service';
import { MobileTalkService } from '../../services/mobile-talk.service';
import { MobileUpdateService } from '../../services/mobile-update.service';
import { MobileMenuComponent } from '../mobile-menu/mobile-menu';
import { MobilePlayerComponent } from '../mobile-player/mobile-player';
import { MobileStateLineComponent } from '../mobile-state-line/mobile-state-line';

/**
 * The phone view (`#/m/<page>`): one scrolling page and the navigation bar at
 * the bottom. Each page loads lazily; the scroll position of every address is
 * kept while the person switches pages. Sub-pages hide the navigation bar.
 * The phone view provides its own services, so what one person loaded is gone
 * from memory when the view closes at a sign-out (AGT-5399).
 */
@Component({
  selector: 'app-mobile-root',
  imports: [NgComponentOutlet, CountBadgeComponent, MobileMenuComponent, MobilePlayerComponent, MobileStateComponent, MobileStateLineComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  encapsulation: ViewEncapsulation.None,
  templateUrl: './mobile-root.html',
  styleUrl: './mobile-root.scss',
  providers: [
    { provide: MOBILE_MENU, useExisting: MobileRootComponent },
    { provide: DECIDE_LIST_HOST, useClass: MobileDecideListHost },
    MobileBadgesService, MobileConnectionService, MobileMessagesService, MobileUpdateService, DecideListService, DecideQuestionService, DecideOutboxService,
    ListenPlayerService, MobileTalkService, VoiceAudio, VoiceConversation, VoiceLookups,
  ],
})
export class MobileRootComponent implements MobileMenu {
  private readonly route = inject(MobileRouteService);
  private readonly injector = inject(Injector);
  private readonly destroyRef = inject(DestroyRef);
  private readonly scroller = viewChild.required<ElementRef<HTMLElement>>('scroller');

  protected readonly pages = MOBILE_PAGES.filter(page => page.tab);
  protected readonly updates = inject(MobileUpdateService);
  protected readonly badges = inject(MobileBadgesService).counts;
  protected readonly activePage = computed(() => this.route.page() ?? MOBILE_DEFAULT_PAGE);
  protected readonly subPage = computed(() => {
    const route = this.route.route();
    return !!route && isSubPath(route) || !this.pages.some(page => page.id === this.activePage());
  });
  protected readonly component = signal<Type<unknown> | null>(null);
  protected readonly loadFailed = signal(false);
  readonly menuOpen = signal(false);

  private readonly loaded = new Map<MobilePageId, Type<unknown>>();
  private readonly positions = new Map<string, number>();
  /** Address whose scroll position the scroll area shows; null while a page switch restores it. */
  private shownPath: string | null = null;

  constructor() {
    // The Decide tab shows its count on every page.
    void inject(DecideListService).load();
    inject(MobileInstallService).countVisit();
    const scroll = inject(MobileScrollService);
    afterNextRender(() => {
      const scroller = this.scroller().nativeElement;
      scroll.attach(scroller);
      this.destroyRef.onDestroy(() => scroll.detach(scroller));
    });
    effect(() => {
      const page = this.activePage();
      this.route.route();
      untracked(() => this.show(page));
    });
  }

  open(): void {
    this.menuOpen.set(true);
  }

  protected path(page: MobilePage): string {
    return '#' + mobileRoutePath({ page: page.id, subPath: [] });
  }

  protected select(event: MouseEvent, page: MobilePage): void {
    if (event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
    event.preventDefault();
    if (page.id === this.activePage() && this.route.subPath().length === 0) {
      this.scroller().nativeElement.scrollTo({ top: 0 });
      return;
    }
    this.route.open(page.id);
  }

  protected retry(): void {
    this.loadFailed.set(false);
    this.show(this.activePage());
  }

  protected onScroll(): void {
    if (this.shownPath !== null) this.positions.set(this.shownPath, this.scroller().nativeElement.scrollTop);
  }

  private show(page: MobilePageId): void {
    this.shownPath = null;
    const cached = this.loaded.get(page);
    if (cached) {
      this.component.set(cached);
      this.restore();
      return;
    }
    const entry = MOBILE_PAGES.find(candidate => candidate.id === page);
    if (!entry) return;
    this.component.set(null);
    entry.load().then(component => {
      this.loaded.set(page, component);
      // The phone view may have closed, or another page opened, while the code loaded.
      if (this.destroyRef.destroyed || this.activePage() !== page) return;
      this.component.set(component);
      this.restore();
    }, () => {
      if (!this.destroyRef.destroyed && this.activePage() === page) this.loadFailed.set(true);
    });
  }

  /** Restore the scroll position of the open address once its page has rendered. */
  private restore(): void {
    afterNextRender(() => {
      const route = this.route.route();
      const path = route ? mobileRoutePath(route) : null;
      const top = path ? this.positions.get(path) ?? 0 : 0;
      this.scroller().nativeElement.scrollTop = top;
      this.shownPath = path;
    }, { injector: this.injector });
  }
}
