import { NgComponentOutlet, NgTemplateOutlet } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, computed, effect, inject, signal, untracked, viewChild, type Type } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { EmptyStateComponent } from '@studio/ui/components/empty-state/empty-state.component';
import { MenuComponent } from '@studio/ui/components/menu/menu.component';
import type { MenuItem } from '@studio/ui/components/menu/menu.types';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { catchError, of } from 'rxjs';
import { SubAppBar } from '../../services/sub-app-bar';
import { SubAppLeaveGuard } from '../../services/sub-app-leave-guard';
import { SubAppRouteService } from '../../services/sub-app-route.service';
import type { SubAppManifest } from '../../sub-app.registry';

function day(value: string): string {
  return new Date(`${value}T00:00:00Z`).toLocaleDateString('en-GB', { day: 'numeric', month: 'long', year: 'numeric', timeZone: 'UTC' });
}

/**
 * The frame every sub-app gets: its name, the Experiment label and the
 * "Studio" control that leads back and holds "Open at start on this device".
 * The page of the sub-app loads lazily below it and may add its subject and
 * its navigation to the bar (`SubAppBar`), and say what leaving would lose
 * (`SubAppLeaveGuard`).
 */
@Component({
  selector: 'app-sub-app-root',
  imports: [NgComponentOutlet, NgTemplateOutlet, EmptyStateComponent, LoadingSurfaceComponent, MenuComponent, StatusIndicatorComponent, StudioIconComponent],
  providers: [SubAppBar, SubAppLeaveGuard],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './sub-app-root.html',
  styleUrl: './sub-app-root.scss',
})
export class SubAppRootComponent {
  private readonly route = inject(SubAppRouteService);
  private readonly destroyRef = inject(DestroyRef);
  private readonly guard = inject(SubAppLeaveGuard);

  private readonly page = viewChild<ElementRef<HTMLElement>>('page');
  private shownPath: string | null = null;

  protected readonly bar = inject(SubAppBar);
  protected readonly app = this.route.app;
  protected readonly component = signal<Type<unknown> | null>(null);
  protected readonly loadFailed = signal(false);
  protected readonly menuOpen = signal(false);
  private readonly dates = toSignal(inject(HttpClient).get<Record<string, string | null>>('/api/operator/sub-apps/reviews')
    .pipe(catchError(() => of(null))));
  private readonly review = computed(() => {
    const app = this.app();
    if (app?.state !== 'experiment') return null;
    const dates = this.dates();
    const date = dates && Object.hasOwn(dates, app.id) ? dates[app.id] : app.reviewOn;
    return date ? `Review on ${day(date)}` : 'Review answered';
  });
  protected readonly trial = computed(() => {
    const app = this.app();
    return app?.state === 'experiment'
      ? `On trial since ${day(app.since)}. ${this.review()}. Owner: ${app.owner}.` : null;
  });
  protected readonly menuItems = computed<MenuItem[]>(() => {
    const chosen = this.route.opensAtStart();
    // The subject and navigation can take the place of the Experiment label on a phone.
    const review = this.review();
    const items: MenuItem[] = review ? [{ kind: 'header', label: review }] : [];
    items.push({
      kind: 'row', id: 'open-at-start', label: 'Open at start on this device', active: chosen,
      hint: chosen ? `On. ${this.app()?.name} opens first.` : 'Off. Studio opens as usual.',
    });
    return items;
  });

  constructor() {
    effect(() => {
      const app = this.app();
      untracked(() => { if (app) this.load(app); });
    });
    // A followed link inside the sub-app opens its page at the top, and the keyboard goes there too.
    effect(() => {
      const path = this.route.route()?.subPath.join('/') ?? null;
      const before = this.shownPath;
      this.shownPath = path;
      // The first page and the correction of an address are no step of the person.
      if (path === null || before === null || path === before || this.route.addressCorrected()) return;
      const page = untracked(this.page)?.nativeElement;
      if (!page) return;
      page.scrollTop = 0;
      page.focus({ preventScroll: true });
    });
  }

  protected leave(): void {
    this.guard.run(() => this.route.leave());
  }

  protected toggleOpenAtStart(): void {
    this.route.setOpenAtStart(!this.route.opensAtStart());
  }

  protected retry(): void {
    const app = this.app();
    if (app) this.load(app);
  }

  private load(app: SubAppManifest): void {
    this.component.set(null);
    this.loadFailed.set(false);
    // The sub-app may have closed, or another one opened, while the code loaded.
    const current = () => !this.destroyRef.destroyed && this.app() === app;
    app.load().then(
      component => { if (current()) this.component.set(component); },
      () => { if (current()) this.loadFailed.set(true); },
    );
  }
}
