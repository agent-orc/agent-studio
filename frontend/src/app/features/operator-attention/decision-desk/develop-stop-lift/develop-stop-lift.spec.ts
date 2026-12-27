import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { AuthService } from '../../../../services/auth.service';
import { DevelopStopLiftComponent } from './develop-stop-lift';

describe('DevelopStopLiftComponent', () => {
  const route = { label: 'Lift develop stop: environment fault',
    href: '/api/projects/PROJ-002/develop-check/lift-environment-stop' };

  function render() {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    TestBed.inject(AuthService).status.set({ profile: 'networked', authenticated: true, bootstrapRequired: false,
      user: { id: 'owner', username: 'owner', displayName: 'Owner', role: 'owner', projects: [],
        disabled: false, mustChangePassword: false, hasFactor: true, hasPasskey: false } });
    const fixture = TestBed.createComponent(DevelopStopLiftComponent);
    fixture.componentRef.setInput('route', route);
    fixture.detectChanges();
    const host: HTMLElement = fixture.nativeElement;
    return { fixture, host, http: TestBed.inject(HttpTestingController) };
  }

  it('lifts only after a reason and a verified second factor, then reports the fresh run', async () => {
    const { fixture, host, http } = render();
    const lifted = vi.fn();
    fixture.componentInstance.lifted.subscribe(lifted);
    host.querySelector<HTMLButtonElement>('[data-testid="develop-stop-lift"]')!.click();
    fixture.detectChanges();
    const verify = () => Array.from(host.querySelectorAll('button')).find(button => button.textContent?.trim() === 'Verify and lift')!;
    const code = host.querySelector<HTMLInputElement>('[data-testid="develop-stop-lift-step-up"]')!;
    code.value = '123456';
    code.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    expect(verify().disabled).toBe(true);

    const reason = host.querySelector<HTMLTextAreaElement>('[data-testid="develop-stop-lift-reason"]')!;
    reason.value = 'kori-coding ran without the reference envelope';
    reason.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    verify().click();
    expect(host.querySelector('[data-testid="step-up-action"]')?.textContent).toContain('You confirm: lift the develop stop');
    const factor = http.expectOne('/api/v1/studio/auth/step-up');
    expect(factor.request.body.purpose).toEqual({ action: 'develop-stop.lift', method: 'POST', path: route.href, query: '',
      body: '{"reason":"kori-coding ran without the reference envelope"}' });
    factor.flush({});
    await fixture.whenStable();
    const lift = http.expectOne(route.href);
    expect(lift.request.method).toBe('POST');
    expect(lift.request.body).toEqual({ reason: 'kori-coding ran without the reference envelope' });
    lift.flush({ runId: '213067d643674f17b3703bd4d0d661dc', tipSha: '2bc014b2', resolvedIncidents: ['962d4bf10feb910b'] });
    await fixture.whenStable();
    fixture.detectChanges();
    expect(lifted).toHaveBeenCalledTimes(1);
    expect(host.querySelector('[data-testid="develop-stop-lifted"]')?.textContent)
      .toContain('213067d643674f17b3703bd4d0d661dc');
    http.verify();
  });

  it('shows the refusal and keeps the stop', async () => {
    const { fixture, host, http } = render();
    fixture.componentInstance.open.set(true);
    fixture.componentInstance.reason.set('Envelope unavailable');
    const pending = fixture.componentInstance.lift();
    http.expectOne(route.href).flush({ error: 'develop-not-stopped', message: 'Develop is not stopped.' },
      { status: 409, statusText: 'Conflict' });
    await pending;
    fixture.detectChanges();
    expect(host.querySelector('[role=alert]')?.textContent).toContain('Develop is not stopped.');
    expect(fixture.componentInstance.result()).toBeNull();
    http.verify();
  });
});
