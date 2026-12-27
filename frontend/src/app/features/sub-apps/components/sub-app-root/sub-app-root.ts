import { NgComponentOutlet } from '@angular/common';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, effect, inject, signal, untracked, type Type } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { EmptyStateComponent } from '@studio/ui/components/empty-state/empty-state.component';
import { MenuComponent } from '@studio/ui/components/menu/menu.component';
import type { MenuItem } from '@studio/ui/components/menu/menu.types';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { SubAppRouteService } from '../../services/sub-app-route.service';
import type { SubAppManifest } from '../../sub-app.registry';

function day(value: string): string {
  return new Date(`${value}T00:00:00Z`).toLocaleDateString('en-GB', { day: 'numeric', month: 'long', year: 'numeric', timeZone: 'UTC' });
}

/**
 * The frame every sub-app gets: its name, the Experiment label and the
 * "Studio" control that leads back and holds "Open at start on this device".
 * The page of the sub-app loads lazily below it.
 */
@Component({
  selector: 'app-sub-app-root',
  imports: [NgComponentOutlet, EmptyStateComponent, LoadingSurfaceComponent, MenuComponent, StatusIndicatorComponent, StudioIconComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './sub-app-root.html',
  styleUrl: './sub-app-root.scss',
})
export class SubAppRootComponent {
  private readonly route = inject(SubAppRouteService);
  private readonly destroyRef = inject(DestroyRef);

  protected readonly app = this.route.app;
  protected readonly component = signal<Type<unknown> | null>(null);
  protected readonly loadFailed = signal(false);
  protected readonly menuOpen = signal(false);
  protected readonly trial = computed(() => {
    const app = this.app();
    return app?.state === 'experiment'
      ? `On trial since ${day(app.since)}. Review on ${day(app.reviewOn)}. Owner: ${app.owner}.` : null;
  });
  protected readonly menuItems = computed<MenuItem[]>(() => {
    const chosen = this.route.opensAtStart();
    return [{
      kind: 'row', id: 'open-at-start', label: 'Open at start on this device', active: chosen,
      hint: chosen ? `On. ${this.app()?.name} opens first.` : 'Off. Studio opens as usual.',
    }];
  });

  constructor() {
    effect(() => {
      const app = this.app();
      untracked(() => { if (app) this.load(app); });
    });
  }

  protected leave(): void {
    this.route.leave();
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
