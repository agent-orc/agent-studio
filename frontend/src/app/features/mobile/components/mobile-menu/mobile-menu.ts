import { ChangeDetectionStrategy, Component, computed, inject, model, signal, viewChild } from '@angular/core';
import { SegmentedControlComponent, type SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { AuthService, AuthSessionState } from '../../../../services/auth.service';
import { SUB_APPS, SubAppRouteService } from '../../../sub-apps';
import { MOBILE_THEME } from '../../models/mobile-theme';
import { MobileSheetComponent } from '../../../../components/mobile-sheet/mobile-sheet';
import { LoopViewService, type LoopView } from '../../services/loop-view.service';
import { MobileConnectionService } from '../../services/mobile-connection.service';
import { MobileInstallService } from '../../services/mobile-install.service';
import { MobileMessagesService } from '../../services/mobile-messages.service';
import { MobileRouteService } from '../../services/mobile-route.service';
import { HomeScreenStepsComponent } from '../home-screen-steps/home-screen-steps';
import { MobileMessagesComponent } from '../mobile-messages/mobile-messages';
import { SpeechCostsComponent } from '../speech-costs/speech-costs';

type ThemeChoice = 'light' | 'dark' | 'system';

const THEME_OPTIONS: readonly SegmentedOption<ThemeChoice>[] = [
  { value: 'light', label: 'Light', testid: 'mobile-theme-light' },
  { value: 'dark', label: 'Dark', testid: 'mobile-theme-dark' },
  { value: 'system', label: 'System', testid: 'mobile-theme-system' },
];

const STAGE_OPTIONS: readonly SegmentedOption<LoopView>[] = [
  { value: 'ring', label: 'Ring', testid: 'mobile-stages-ring' },
  { value: 'line', label: 'Line with names', testid: 'mobile-stages-line' },
];

/** The phone view's menu: "Add to home screen" on the first visits, the push messages, the costs of the daily update, the sub-apps, open the full Studio, the theme choice, how the stages of a project look, and sign out. */
@Component({
  selector: 'app-mobile-menu',
  imports: [HomeScreenStepsComponent, MobileMessagesComponent, MobileSheetComponent, SegmentedControlComponent, SpeechCostsComponent, StatusIndicatorComponent],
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
  private readonly messages = inject(MobileMessagesService);
  private readonly sheet = viewChild.required(MobileSheetComponent);

  protected readonly install = inject(MobileInstallService);
  protected readonly offline = inject(MobileConnectionService).offline;
  protected readonly messagesOpen = signal(false);
  /** Empty until the server answered. */
  protected readonly messagesState = computed(() => {
    const state = this.messages.state();
    return state === null ? '' : state === 'on' ? 'On' : state === 'blocked' ? 'Blocked' : 'Off';
  });
  protected readonly signingOut = signal(false);
  protected readonly signOutFailed = signal(false);
  protected readonly subApps = SUB_APPS.filter(app => app.phone);
  protected readonly stages = inject(LoopViewService);
  protected readonly stageOptions = STAGE_OPTIONS;
  protected readonly themeOptions = THEME_OPTIONS;
  protected readonly themePreference = this.theme.preference;
  /** The costs are for the Owner, and are read when the menu opens. */
  protected readonly owner = inject(AuthSessionState).owner;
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
        void this.messages.restore();
      },
    });
  }
}
