import { ChangeDetectionStrategy, Component, computed, inject, model, signal, viewChild } from '@angular/core';
import { SegmentedControlComponent, type SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { AuthService } from '../../../../services/auth.service';
import { SUB_APPS, SubAppRouteService } from '../../../sub-apps';
import { MOBILE_THEME } from '../../models/mobile-theme';
import { MobileSheetComponent } from '../../../../components/mobile-sheet/mobile-sheet';
import { MobileConnectionService } from '../../services/mobile-connection.service';
import { MobileInstallService } from '../../services/mobile-install.service';
import { MobileRouteService } from '../../services/mobile-route.service';

type ThemeChoice = 'light' | 'dark' | 'system';

const THEME_OPTIONS: readonly SegmentedOption<ThemeChoice>[] = [
  { value: 'light', label: 'Light', testid: 'mobile-theme-light' },
  { value: 'dark', label: 'Dark', testid: 'mobile-theme-dark' },
  { value: 'system', label: 'System', testid: 'mobile-theme-system' },
];

/** The phone view's menu: "Add to home screen" on the first visits, the sub-apps, open the full Studio, the theme choice and sign out. */
@Component({
  selector: 'app-mobile-menu',
  imports: [MobileSheetComponent, SegmentedControlComponent, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './mobile-menu.html',
  styleUrl: './mobile-menu.scss',
})
export class MobileMenuComponent {
  readonly open = model(false);

  private readonly route = inject(MobileRouteService);
  private readonly subAppRoute = inject(SubAppRouteService);
  private readonly theme = inject(MOBILE_THEME);
  private readonly auth = inject(AuthService);
  private readonly sheet = viewChild.required(MobileSheetComponent);

  protected readonly install = inject(MobileInstallService);
  protected readonly offline = inject(MobileConnectionService).offline;
  protected readonly signingOut = signal(false);
  protected readonly signOutFailed = signal(false);
  protected readonly subApps = SUB_APPS.filter(app => app.phone);
  protected readonly themeOptions = THEME_OPTIONS;
  protected readonly themePreference = this.theme.preference;
  /** Sign out exists for a networked session, as in the desktop account menu. */
  protected readonly signedIn = this.auth.networkedAuthenticated;
  protected readonly account = computed(() => {
    const user = this.auth.status()?.user;
    return user?.displayName || user?.username || null;
  });

  setTheme(choice: ThemeChoice): void {
    this.theme.set(choice);
  }

  openSubApp(id: string): void {
    this.subAppRoute.enter(id, this.sheet().release());
  }

  openFullStudio(): void {
    this.route.leave(this.sheet().release());
  }

  signOut(): void {
    this.signingOut.set(true);
    this.signOutFailed.set(false);
    // The sign-in page replaces the phone view, and this sheet with it.
    this.auth.logout().subscribe({
      error: () => {
        this.signingOut.set(false);
        this.signOutFailed.set(true);
      },
    });
  }
}
