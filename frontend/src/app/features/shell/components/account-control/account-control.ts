import { ChangeDetectionStrategy, Component, computed, inject, input, output, signal, viewChild } from '@angular/core';
import { MenuComponent } from '@studio/ui/components/menu/menu.component';
import type { MenuItem, MenuItemClickEvent } from '@studio/ui/components/menu/menu.types';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { AuthService } from '../../../../services/auth.service';
import { SUB_APP_MENU } from '../../../../core/navigation/sub-app-menu.port';
import { SessionManagerComponent } from '../../../access/lazy';

export type AccountThemePreference = 'light' | 'dark' | 'system';

const SIGN_OUT: MenuItem = { kind: 'row', id: 'sign-out', label: 'Sign out' };
const SUB_APP_ROW = 'sub-app-';
const THEMES: readonly { id: AccountThemePreference; label: string }[] = [
  { id: 'light', label: 'Light' }, { id: 'dark', label: 'Dark' }, { id: 'system', label: 'System' },
];

/**
 * The signed-in account control. On the desktop header (`menu`) it is one
 * menu for the theme, the sub-apps (AGT-5495), Sessions and sign-out (AGT-5402); the trigger shows the
 * initials and, from 1440 px, the name. Without a networked account the menu
 * keeps the theme and the sub-apps. The phone More panel keeps the separate Sessions button.
 */
@Component({
  selector: 'app-account-control',
  standalone: true,
  imports: [MenuComponent, SessionManagerComponent, StudioIconComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './account-control.html',
  styleUrl: './account-control.scss',
})
export class AccountControlComponent {
  readonly auth = inject(AuthService);
  private readonly subApps = inject(SUB_APP_MENU);
  readonly menu = input(false);
  readonly themePreference = input<AccountThemePreference>('light');
  readonly themeChange = output<AccountThemePreference>();
  readonly open = signal(false);
  // A string query: a class reference would pull the deferred session manager into the initial bundle.
  private readonly sessions = viewChild<{ toggle(): Promise<void> }>('sessions');
  readonly recovery = computed(() => this.auth.status()?.recoveryEnrollmentAllowed === true);
  readonly name = computed(() => {
    const user = this.auth.status()?.user;
    return user?.displayName || user?.username || '';
  });
  readonly initials = computed(() => this.name().split(/[\s._@-]+/).filter(Boolean).slice(0, 2)
    .map(part => part[0].toUpperCase()).join(''));
  readonly items = computed<MenuItem[]>(() => {
    if (!this.menu()) return [SIGN_OUT];
    const preference = this.themePreference();
    const rows: MenuItem[] = [{ kind: 'header', label: 'Theme' },
      ...THEMES.map(theme => ({ kind: 'row' as const, id: 'theme-' + theme.id, label: theme.label, active: theme.id === preference })),
      { kind: 'separator' },
      ...this.subApps.apps.map(app => ({ kind: 'row' as const, id: SUB_APP_ROW + app.id, label: app.name, hint: app.state === 'experiment' ? 'Experiment' : undefined }))];
    if (this.auth.networkedAuthenticated()) {
      rows.push({ kind: 'separator' },
        { kind: 'row', id: 'sessions', label: this.recovery() ? 'Register a new authenticator' : 'Sessions' }, SIGN_OUT);
    }
    return rows;
  });

  select(event: MenuItemClickEvent): void {
    this.open.set(false);
    const theme = THEMES.find(entry => 'theme-' + entry.id === event.id);
    if (theme) this.themeChange.emit(theme.id);
    else if (event.id.startsWith(SUB_APP_ROW)) this.subApps.enter(event.id.slice(SUB_APP_ROW.length));
    else if (event.id === 'sessions') void this.sessions()?.toggle();
    else if (event.id === 'sign-out') this.auth.logout().subscribe();
  }
}
