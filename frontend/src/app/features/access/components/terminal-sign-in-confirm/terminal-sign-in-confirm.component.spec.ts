import { studioHint } from '../../../../../testing/studio-hint';
import { provideHttpClient } from '@angular/common/http';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { TerminalSignInConfirmation, TerminalSignInLookup } from '../../models/terminal-sign-in.model';
import { TerminalSignInRouteService } from '../../services/terminal-sign-in-route.service';
import { TerminalSignInService, type TerminalSignInChoice } from '../../services/terminal-sign-in.service';
import { TerminalSignInConfirmComponent } from './terminal-sign-in-confirm.component';

function lookup(overrides: Partial<TerminalSignInLookup> = {}): TerminalSignInLookup {
  return {
    signInId: 'sign-in-1', userCode: 'WDJB-MJHT', state: 'pending', deviceLabel: 'opsagent@workstation',
    keyThumbprint: 'NzbLsXh8uDCcd-6MNwXF4W_7noWXFZAfHkxZsRGC9Xs', knownForAgentIds: [], requestedAgent: 'ops console',
    requestedAgentId: 'opa_ops', requestedClasses: [
      { id: 'cards.accept-override', title: 'Accept with override', mode: 'batch' },
      { id: 'project.testing', title: 'Set the testing strategy', mode: 'direct-action' },
    ],
    requestedAddress: '198.51.100.7', browserAddress: '203.0.113.20', addressMatches: false,
    createdAt: new Date(Date.now() - 60_000).toISOString(), expiresAt: new Date(Date.now() + 600_000).toISOString(), lifetimeHours: [1, 2, 3, 4, 5, 6, 7, 8],
    defaultLifetimeHours: 8, agents: [{ id: 'opa_ops', name: 'ops console' }, { id: 'opa_night', name: 'night shift' }],
    ...overrides,
  };
}

function fakeSignIn(found: TerminalSignInLookup | null = lookup()) {
  const service = {
    lookup: signal<TerminalSignInLookup | null>(null),
    confirmed: signal<TerminalSignInConfirmation | null>(null),
    denied: signal(false),
    busy: signal(false),
    error: signal<string | null>(null),
    errorCode: signal<string | null>(null),
    reset: vi.fn(() => { service.lookup.set(null); service.confirmed.set(null); service.denied.set(false); service.error.set(null); }),
    find: vi.fn(async () => {
      if (!found) { service.error.set('No terminal sign-in has this code.'); service.errorCode.set('signin-code-unknown'); return null; }
      service.lookup.set(found);
      return found;
    }),
    confirm: vi.fn(async (choice: TerminalSignInChoice) => {
      const done = { signInId: 'sign-in-1', operatorAgentId: choice.operatorAgentId, sessionId: 'ses_1',
        actor: `operator-agent:${choice.operatorAgentId}/session:ses_1`, expiresAt: '2026-11-23T17:00:00Z', classes: choice.classes };
      service.confirmed.set(done);
      return done;
    }),
    confirmRequest: TerminalSignInService.prototype.confirmRequest,
    deny: vi.fn(async (...code: [string]) => { void code; service.denied.set(true); return true; }),
  };
  return service;
}

describe('TerminalSignInConfirmComponent', () => {
  let service: ReturnType<typeof fakeSignIn>;
  let route: { request: ReturnType<typeof signal>; close: ReturnType<typeof vi.fn> };
  let fixture: ComponentFixture<TerminalSignInConfirmComponent>;
  let element: HTMLElement;

  async function render(linkCode: string | null, found: TerminalSignInLookup | null = lookup()): Promise<void> {
    service = fakeSignIn(found);
    route = { request: signal({ code: linkCode }), close: vi.fn() };
    await TestBed.configureTestingModule({
      imports: [TerminalSignInConfirmComponent],
      providers: [
        provideZonelessChangeDetection(), provideHttpClient(),
        { provide: TerminalSignInService, useValue: service },
        { provide: TerminalSignInRouteService, useValue: route },
      ],
    }).compileComponents();
    fixture = TestBed.createComponent(TerminalSignInConfirmComponent);
    fixture.componentRef.setInput('linkCode', linkCode);
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
    element = fixture.nativeElement as HTMLElement;
  }

  beforeEach(() => TestBed.resetTestingModule());

  const byTestId = <T extends HTMLElement = HTMLElement>(id: string) => element.querySelector(`[data-testid="${id}"]`) as T | null;
  const click = async (id: string) => {
    byTestId(id)!.click();
    await fixture.whenStable();
    fixture.detectChanges();
  };

  it('shows the link code, the device, the unknown key, the address mismatch and requires the tick', async () => {
    await render('WDJBMJHT');
    expect(service.find).toHaveBeenCalledWith('WDJBMJHT');
    expect(byTestId('terminal-sign-in-code')?.textContent).toBe('WDJB-MJHT');
    expect(byTestId('terminal-sign-in-device')?.textContent).toBe('opsagent@workstation');
    expect(byTestId('terminal-sign-in-binding')?.textContent).toBe('Memory key');
    expect(byTestId('terminal-sign-in-known')?.textContent).toContain('Unknown device');
    expect(byTestId('terminal-sign-in-address')?.textContent).toBe('198.51.100.7');
    expect(byTestId('terminal-sign-in-address-match')?.textContent).toContain('Other network than this browser');
    expect(byTestId('terminal-sign-in-warning')).not.toBeNull();
    expect(studioHint(byTestId('terminal-sign-in-thumbprint'))).toBe(lookup().keyThumbprint);
    expect(byTestId<HTMLSelectElement>('terminal-sign-in-agent')!.value).toBe('opa_ops');
    expect(byTestId<HTMLSelectElement>('terminal-sign-in-lifetime')!.value).toBe('8');
    expect(byTestId<HTMLButtonElement>('terminal-sign-in-confirm')!.disabled).toBe(true);

    const tick = byTestId<HTMLInputElement>('terminal-sign-in-code-match')!;
    tick.checked = true;
    tick.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    expect(byTestId<HTMLButtonElement>('terminal-sign-in-confirm')!.disabled).toBe(false);
  });

  it('confirms with the kept classes, the selected lifetime, never adding a class', async () => {
    await render('WDJBMJHT');
    const tick = byTestId<HTMLInputElement>('terminal-sign-in-code-match')!;
    tick.checked = true;
    tick.dispatchEvent(new Event('change'));
    const testing = byTestId<HTMLInputElement>('terminal-sign-in-class-project.testing')!;
    testing.checked = false;
    testing.dispatchEvent(new Event('change'));
    const lifetime = byTestId<HTMLSelectElement>('terminal-sign-in-lifetime')!;
    lifetime.value = '2';
    lifetime.dispatchEvent(new Event('change'));
    fixture.detectChanges();

    expect(byTestId('step-up-action')?.textContent?.trim())
      .toBe('You confirm: sign in opsagent@workstation as ops console, lifetime 2 hours, with Accept with override.');
    await click('terminal-sign-in-confirm');
    expect(service.confirm).toHaveBeenCalledWith(
      { code: 'WDJBMJHT', operatorAgentId: 'opa_ops', classes: ['cards.accept-override'], lifetimeHours: 2 });
    expect(byTestId('terminal-sign-in-confirmed')?.textContent).toContain('operator-agent:opa_ops/session:ses_1');
  });

  it('shows a known device on the same network quietly', async () => {
    await render(null, lookup({ knownForAgentIds: ['opa_ops'], addressMatches: true, requestedClasses: [] }));
    expect(byTestId('terminal-sign-in-facts')).toBeNull();
    const input = byTestId<HTMLInputElement>('terminal-sign-in-code-input')!;
    input.value = 'wdjb-mjht';
    input.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    await click('terminal-sign-in-lookup');
    expect(service.find).toHaveBeenCalledWith('WDJBMJHT');
    expect(byTestId('terminal-sign-in-known')?.textContent).toContain('Known device');
    expect(byTestId('terminal-sign-in-warning')).toBeNull();
    expect(byTestId('terminal-sign-in-classes')?.textContent).toContain('requested no action classes');
    expect(byTestId<HTMLButtonElement>('terminal-sign-in-confirm')!.disabled).toBe(false);

    await click('terminal-sign-in-confirm');
    expect(service.confirm).toHaveBeenCalledOnce();
  });

  it('shows the refusal of an unknown code and offers code entry after a link', async () => {
    await render('WDJBMJHT', null);
    expect(byTestId('terminal-sign-in-error')?.textContent).toContain('No terminal sign-in has this code.');
    expect(byTestId('terminal-sign-in-error')?.getAttribute('data-code')).toBe('signin-code-unknown');
    await click('terminal-sign-in-enter-code');
    expect(byTestId('terminal-sign-in-code-input')).not.toBeNull();
  });

  const reason = () => byTestId('terminal-sign-in-confirm-reason')?.textContent?.trim() ?? null;
  const confirmDisabled = () => byTestId<HTMLButtonElement>('terminal-sign-in-confirm')!.disabled;
  const tickCode = () => {
    const tick = byTestId<HTMLInputElement>('terminal-sign-in-code-match')!;
    tick.checked = true;
    tick.dispatchEvent(new Event('change'));
    fixture.detectChanges();
  };

  it('explains an empty operator agent list instead of offering an empty select', async () => {
    await render('WDJBMJHT', lookup({ agents: [], requestedAgent: null, requestedAgentId: null }));
    expect(byTestId('terminal-sign-in-no-agents')?.textContent).toContain('No operator agent is available. Create one first.');
    expect(byTestId('terminal-sign-in-agent')).toBeNull();
    expect(byTestId('terminal-sign-in-factor')).toBeNull();
    expect(byTestId('terminal-sign-in-confirm')).toBeNull();
    expect(element.textContent).not.toContain('Verification completed.');
    expect(byTestId('terminal-sign-in-deny')).not.toBeNull();
    expect(byTestId('terminal-sign-in-close')).not.toBeNull();

    const section = document.createElement('section');
    section.id = 'access-operators';
    section.scrollIntoView = vi.fn();
    document.body.appendChild(section);
    window.location.hash = '#/terminal-sign-in?code=WDJBMJHT';
    await click('terminal-sign-in-create-agent');
    expect(window.location.hash).toBe('#/workspace/settings/access');
    expect(section.scrollIntoView).toHaveBeenCalled();
    section.remove();
    expect(route.request()).toBeNull();
    expect(service.reset).toHaveBeenCalled();
  });

  it('names the step that keeps Confirm grey in each state', async () => {
    await render('WDJBMJHT', lookup({ requestedAgentId: null }));
    expect(confirmDisabled()).toBe(true);
    expect(reason()).toBe('Choose an operator agent.');

    const agent = byTestId<HTMLSelectElement>('terminal-sign-in-agent')!;
    agent.value = 'opa_night';
    agent.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    expect(confirmDisabled()).toBe(true);
    expect(reason()).toContain('Compare the code with your terminal');

    tickCode();
    expect(confirmDisabled()).toBe(false);
    expect(reason()).toBeNull();
    expect(fixture.componentInstance.factorAcceptedText()).toBe('Second factor verified - now choose Confirm sign-in.');

    service.busy.set(true);
    fixture.detectChanges();
    expect(confirmDisabled()).toBe(true);
    expect(reason()).toBe('Waiting for Studio to answer.');
  });

  it('names an expired code as the reason and keeps Confirm grey', async () => {
    await render('WDJBMJHT', lookup({ expiresAt: new Date(Date.now() - 1_000).toISOString() }));
    tickCode();
    expect(confirmDisabled()).toBe(true);
    expect(reason()).toContain('The code has expired.');
    expect(fixture.componentInstance.factorAcceptedText()).toBe(`Second factor verified. Still open: ${reason()}`);
  });

  it('denies without a second factor and closes back to the board', async () => {
    await render('WDJBMJHT');
    await click('terminal-sign-in-deny');
    expect(service.deny).toHaveBeenCalledWith('WDJBMJHT');
    expect(byTestId('terminal-sign-in-denied')).not.toBeNull();
    await click('terminal-sign-in-done');
    expect(route.close).toHaveBeenCalled();
  });
});
