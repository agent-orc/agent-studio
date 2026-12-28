/* eslint-disable @angular-eslint/component-max-inline-declarations -- test-only block behind the port */
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ChangeDetectionStrategy, Component, input, provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { ROUND_OVERVIEW } from '../../../../core/navigation/round-overview.port';
import { AuthSessionState, type AuthStatus } from '../../../../services/auth.service';
import { ProjectMorningRoundComponent } from './project-morning-round';

@Component({ selector: 'app-block', template: 'Round of {{ projectName() }}', changeDetection: ChangeDetectionStrategy.OnPush })
class BlockComponent {
  readonly projectName = input('');
  readonly refreshGeneration = input(0);
}

describe('ProjectMorningRoundComponent', () => {
  const load = vi.fn(() => Promise.resolve(BlockComponent));
  let http: HttpTestingController;

  beforeEach(() => {
    load.mockClear();
    TestBed.configureTestingModule({ providers: [
      provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), { provide: ROUND_OVERVIEW, useValue: load },
    ] });
    http = TestBed.inject(HttpTestingController);
  });

  async function open(role: string) {
    TestBed.inject(AuthSessionState).status.set({ profile: 'networked', authenticated: true, bootstrapRequired: false, user: { role } } as AuthStatus);
    const fixture = TestBed.createComponent(ProjectMorningRoundComponent);
    fixture.componentRef.setInput('projectName', 'My project');
    await fixture.whenStable().catch(() => undefined);
    return fixture;
  }

  it('asks and loads nothing for a person who is not the Owner', async () => {
    await open('operator');
    http.expectNone(() => true);
    expect(load).not.toHaveBeenCalled();
  });

  it.each([
    ['a stored round', { date: '2026-12-28' }, null, true],
    ['a round that is switched on', { date: null }, { enabled: true }, true],
    ['no round that is switched off', { date: null }, { enabled: false }, false],
    ['routes that fail', null, null, false],
  ])('for %s', async (_, day, settings, shown) => {
    const opened = open('owner');
    const answer = async (url: string, body: object | null) => {
      const read = await vi.waitFor(() => http.expectOne(url));
      if (body) read.flush(body); else read.flush('', { status: 500, statusText: 'Error' });
    };
    await answer('/api/projects/My%20project/morning-round', day);
    if (!day?.date) await answer('/api/projects/My%20project/morning-round/settings', settings);
    const fixture = await opened;
    await fixture.whenStable();
    expect(fixture.nativeElement.textContent.trim()).toBe(shown ? 'Round of My project' : '');
    expect(load).toHaveBeenCalledTimes(shown ? 1 : 0);
  });
});
