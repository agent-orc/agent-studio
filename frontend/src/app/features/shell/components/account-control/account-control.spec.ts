import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { of } from 'rxjs';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { SUB_APP_MENU } from '../../../../core/navigation/sub-app-menu.port';
import { AuthService } from '../../../../services/auth.service';
import { AccountControlComponent } from './account-control';

describe('AccountControlComponent', () => {
  afterEach(() => TestBed.resetTestingModule());

  async function setup(networked: boolean, menu: boolean) {
    const status = signal(networked
      ? { profile: 'networked', authenticated: true, user: { displayName: 'Ada Lovelace', username: 'ada' } }
      : { profile: 'local', authenticated: false });
    const auth = {
      status, networkedAuthenticated: signal(networked), logout: vi.fn(() => of(undefined)),
      listSessions: vi.fn(() => of([])),
    };
    const enter = vi.fn();
    await TestBed.configureTestingModule({
      imports: [AccountControlComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
        { provide: AuthService, useValue: auth },
        { provide: SUB_APP_MENU, useValue: { apps: [{ id: 'morning-round', name: 'Morning round', state: 'experiment' }], enter } }],
    }).compileComponents();
    const fixture = TestBed.createComponent(AccountControlComponent);
    fixture.componentRef.setInput('menu', menu);
    fixture.componentRef.setInput('themePreference', 'system');
    fixture.detectChanges();
    await fixture.whenStable();
    return { fixture, host: fixture.nativeElement as HTMLElement, auth, enter };
  }

  const rows = () => Array.from(document.querySelectorAll<HTMLButtonElement>('[role="menuitem"]'));

  it('offers the theme, Sessions and sign-out from the desktop account menu', async () => {
    const { fixture, host, auth, enter } = await setup(true, true);
    const trigger = host.querySelector<HTMLButtonElement>('[data-testid="studio-titlebar-account"]')!;
    expect(host.querySelector('.account-control__initials')?.textContent?.trim()).toBe('AL');
    expect(host.querySelector('.account-control__name')?.textContent?.trim()).toBe('Ada Lovelace');
    expect(host.querySelector('[data-testid="session-manager-toggle"]')).toBeNull();
    const themes: string[] = [];
    fixture.componentInstance.themeChange.subscribe(theme => themes.push(theme));

    trigger.click();
    await fixture.whenStable();
    expect(rows().map(row => row.textContent?.trim())).toEqual(['Light', 'Dark', 'System', 'Morning roundExperiment', 'Sessions', 'Sign out']);
    expect(rows()[2].getAttribute('aria-current')).toBe('true');
    rows()[1].click();
    await fixture.whenStable();
    expect(themes).toEqual(['dark']);

    trigger.click();
    await fixture.whenStable();
    rows()[3].click();
    await fixture.whenStable();
    expect(enter).toHaveBeenCalledWith('morning-round');

    trigger.click();
    await fixture.whenStable();
    rows()[4].click();
    await fixture.whenStable();
    expect(auth.listSessions).toHaveBeenCalled();
    expect(document.querySelector('[data-testid="session-manager-panel"]')).not.toBeNull();
    fixture.destroy();
  });

  it('keeps the theme in the menu without a networked account', async () => {
    const { fixture, host } = await setup(false, true);
    const trigger = host.querySelector<HTMLButtonElement>('[data-testid="studio-titlebar-account"]')!;
    expect(trigger.getAttribute('aria-label')).toBe('Theme and account');
    trigger.click();
    await fixture.whenStable();
    expect(rows().map(row => row.textContent?.trim())).toEqual(['Light', 'Dark', 'System', 'Morning roundExperiment']);
    fixture.destroy();
  });

  it('keeps the separate Sessions button and sign-out menu of the phone header', async () => {
    const { fixture, host } = await setup(true, false);
    expect(host.querySelector('[data-testid="session-manager-toggle"]')?.textContent?.trim()).toBe('Sessions');
    host.querySelector<HTMLButtonElement>('[data-testid="studio-titlebar-account"]')!.click();
    await fixture.whenStable();
    expect(rows().map(row => row.textContent?.trim())).toEqual(['Sign out']);
    fixture.destroy();
  });
});
