import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { AuthService } from '../../services/auth.service';
import { OwnerStepUpComponent } from './owner-step-up';

describe('OwnerStepUpComponent', () => {
  function render(hasPasskey: boolean) {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    const auth = TestBed.inject(AuthService);
    auth.status.set({ profile: 'networked', authenticated: true, bootstrapRequired: false,
      user: { id: 'owner', username: 'owner', displayName: 'Owner', role: 'owner', projects: [],
        disabled: false, mustChangePassword: false, hasFactor: true, hasPasskey } });
    const fixture = TestBed.createComponent(OwnerStepUpComponent);
    fixture.detectChanges();
    const host: HTMLElement = fixture.nativeElement;
    const buttons = () => Array.from(host.querySelectorAll('button'));
    return { fixture, buttons, host, http: TestBed.inject(HttpTestingController) };
  }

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
    http.expectOne('/api/v1/studio/auth/passkeys/step-up-options').flush({ code: 'invalid-passkey', message: 'Passkey is not registered.' },
      { status: 403, statusText: 'Forbidden' });
    await fixture.whenStable();
    expect(host.querySelector('[role=alert]')?.textContent).toContain('Passkey is not registered.');
    http.verify();
  });

  it.each([
    ['totp-already-used', 'already been used'],
    ['invalid-second-factor', 'code is incorrect'],
  ])('explains %s and leaves the operation unconfirmed', async (error, message) => {
    const { fixture, buttons, host, http } = render(false);
    const verified = vi.fn();
    fixture.componentInstance.verified.subscribe(verified);
    const input = host.querySelector('input')!;
    input.value = ' 123456 ';
    input.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    buttons()[0].click();
    const request = http.expectOne('/api/v1/studio/auth/step-up');
    expect(request.request.body).toEqual({ code: '123456' });
    request.flush({ error }, { status: 401, statusText: 'Unauthorized' });
    await fixture.whenStable();
    expect(host.querySelector('[role=alert]')?.textContent).toContain(message);
    expect(verified).not.toHaveBeenCalled();
    http.verify();
  });
});
