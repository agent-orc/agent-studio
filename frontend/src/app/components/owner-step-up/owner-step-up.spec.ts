import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { STEP_UP_ACTIONS, type StepUpTarget } from '../../models/step-up.model';
import { AuthService, AuthSessionState } from '../../services/auth.service';
import { OwnerStepUpComponent } from './owner-step-up';

const target: StepUpTarget = {
  action: STEP_UP_ACTIONS.teamGrantsRenew, method: 'POST', url: '/api/workspaces/one/team-members/renew-grants?dry=1', body: { days: 7 },
  sentence: 'You confirm: renew the team grants of Workspace One.',
};
const purpose = { action: 'team-grants.renew', method: 'POST', path: '/api/workspaces/one/team-members/renew-grants', query: '?dry=1', body: '{"days":7}' };

describe('OwnerStepUpComponent', () => {
  function render(hasPasskey: boolean, action: StepUpTarget | null = target) {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    const auth = TestBed.inject(AuthService);
    auth.status.set({ profile: 'networked', authenticated: true, bootstrapRequired: false,
      user: { id: 'owner', username: 'owner', displayName: 'Owner', role: 'owner', projects: [],
        disabled: false, mustChangePassword: false, hasFactor: true, hasPasskey } });
    const fixture = TestBed.createComponent(OwnerStepUpComponent);
    fixture.componentRef.setInput('purpose', action);
    fixture.detectChanges();
    const host: HTMLElement = fixture.nativeElement;
    const buttons = () => Array.from(host.querySelectorAll('button'));
    const enter = (code: string) => {
      const input = host.querySelector('input')!;
      input.value = code;
      input.dispatchEvent(new Event('input'));
      fixture.detectChanges();
    };
    return { fixture, buttons, host, enter, http: TestBed.inject(HttpTestingController) };
  }

  it('names the action in one sentence above the code field and the passkey button', () => {
    const { host, buttons } = render(true);
    const sentence = host.querySelector('[data-testid="step-up-action"]')!;
    expect(sentence.textContent?.trim()).toBe('You confirm: renew the team grants of Workspace One.');
    for (const control of [host.querySelector('input')!, ...buttons()])
      expect(sentence.compareDocumentPosition(control) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  });

  it('confirms nothing while the page has no complete action', () => {
    const { host, buttons, enter, http } = render(true, null);
    enter('123456');
    expect(host.querySelector('[data-testid="step-up-action"]')?.textContent).toContain('Complete the entries first.');
    expect(buttons().every(button => button.disabled)).toBe(true);
    http.verify();
  });

  it('asks again when the content changes, or when another dialog verified after it', async () => {
    const { fixture, host, buttons, enter, http } = render(false);
    const verify = async () => {
      enter('123456');
      buttons()[0].click();
      http.expectOne('/api/v1/studio/auth/step-up').flush({});
      await fixture.whenStable();
      fixture.detectChanges();
    };
    const accepted = () => host.querySelector('[role=status]')?.textContent?.trim();
    await verify();
    expect(accepted()).toBe('Verification completed.');
    fixture.componentRef.setInput('purpose', { ...target, body: { days: 30 } });
    fixture.detectChanges();
    expect(accepted()).toBeUndefined();

    await verify();
    expect(accepted()).toBe('Verification completed.');
    TestBed.inject(AuthSessionState).stepUpHolder.set({});
    fixture.detectChanges();
    expect(accepted()).toBeUndefined();
  });

  it.each([false, true])('offers a passkey only when registered (%s) and never starts one on empty input', hasPasskey => {
    const { host, buttons, http } = render(hasPasskey);
    expect(buttons().some(button => button.textContent?.trim() === 'Use passkey')).toBe(hasPasskey);
    expect(buttons()[0].disabled).toBe(true);
    host.querySelector('input')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter' }));
    http.verify();
  });

  it('requests passkey options only after explicit selection and reports an unavailable passkey', async () => {
    const { fixture, buttons, host, http } = render(true);
    buttons()[1].click();
    const options = http.expectOne('/api/v1/studio/auth/passkeys/step-up-options');
    expect(options.request.body).toEqual({ purpose });
    options.flush({ code: 'invalid-passkey', message: 'Passkey is not registered.' },
      { status: 403, statusText: 'Forbidden' });
    await fixture.whenStable();
    expect(host.querySelector('[role=alert]')?.textContent).toContain('Passkey is not registered.');
    http.verify();
  });

  it.each([
    ['totp-already-used', 'already been used'],
    ['invalid-second-factor', 'code is incorrect'],
  ])('explains %s and leaves the operation unconfirmed', async (error, message) => {
    const { fixture, buttons, host, enter, http } = render(false);
    const verified = vi.fn();
    fixture.componentInstance.verified.subscribe(verified);
    enter(' 123456 ');
    buttons()[0].click();
    const request = http.expectOne('/api/v1/studio/auth/step-up');
    expect(request.request.body).toEqual({ code: '123456', purpose });
    request.flush({ error }, { status: 401, statusText: 'Unauthorized' });
    await fixture.whenStable();
    expect(host.querySelector('[role=alert]')?.textContent).toContain(message);
    expect(verified).not.toHaveBeenCalled();
    http.verify();
  });
});
