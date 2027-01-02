import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { AuthService } from '../../../../services/auth.service';
import { sessionSecurityInterceptor } from '../../../../services/session-security.interceptor';
import { GreenDeployReleaseSettingsComponent } from './green-deploy-release-settings';

describe('GreenDeployReleaseSettingsComponent', () => {
  const url = '/api/projects/Website/green-deploy-release';
  const stepUp = { error: 'step-up-required', message: 'Verify a second factor.' };

  function setup(canEdit = true) {
    TestBed.configureTestingModule({ providers: [provideHttpClient(withInterceptors([sessionSecurityInterceptor])), provideHttpClientTesting()] });
    const verify = vi.spyOn(TestBed.inject(AuthService), 'verifyStepUp').mockResolvedValue(undefined as never);
    const fixture = TestBed.createComponent(GreenDeployReleaseSettingsComponent);
    fixture.componentRef.setInput('projectName', 'Website');
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne(url).flush({ enabled: false, canEdit });
    fixture.detectChanges();
    const host: HTMLElement = fixture.nativeElement;
    const find = <T extends HTMLElement>(id: string) => host.querySelector<T>(`[data-testid="${id}"]`);
    const toggle = (checked: boolean) => {
      const box = find<HTMLInputElement>('green-deploy-release-toggle')!;
      box.checked = checked;
      box.dispatchEvent(new Event('change'));
      fixture.detectChanges();
    };
    return { fixture, http, host, find, toggle, verify };
  }

  it('is off by default and saves only a changed switch', () => {
    const { find, toggle, host } = setup();
    expect(find<HTMLInputElement>('green-deploy-release-toggle')!.checked).toBe(false);
    // The shared settings row names the switch.
    expect(find<HTMLInputElement>('green-deploy-release-toggle')!.labels![0].textContent).toBe('Release finished cards after a green deploy');
    expect(host.querySelectorAll('sui-setting-group > section sui-setting-row')).toHaveLength(2);
    expect(find<HTMLButtonElement>('green-deploy-release-save')!.disabled).toBe(true);
    toggle(true);
    expect(find<HTMLButtonElement>('green-deploy-release-save')!.disabled).toBe(false);
  });

  it('asks for a second factor when the server requires one and repeats the change after it', async () => {
    const { fixture, http, host, find, toggle, verify } = setup();
    toggle(true);
    find('green-deploy-release-save')!.click();
    http.expectOne(request => request.method === 'PUT').flush(stepUp, { status: 403, statusText: 'Forbidden' });
    fixture.detectChanges();
    expect(find('green-deploy-release-save')).toBeNull();
    expect(host.querySelector('[role=alert]')).toBeNull();

    const code = find<HTMLInputElement>('green-deploy-release-code')!;
    code.value = '123456';
    code.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    host.querySelector<HTMLButtonElement>('app-owner-step-up button')!.click();
    await fixture.whenStable();
    expect(verify).toHaveBeenCalledExactlyOnceWith({ code: '123456' }, {
      action: 'project.green-deploy-release.set', method: 'PUT', url, body: { enabled: true },
      sentence: 'You confirm: turn on automatic release after a green deploy for Website.',
    });
    const write = http.expectOne(request => request.method === 'PUT');
    expect(write.request.body).toEqual({ enabled: true });
    write.flush({ enabled: true, canEdit: true });
    fixture.detectChanges();
    expect(host.querySelector('app-owner-step-up')).toBeNull();
    expect(host.querySelector('[role=status]')!.textContent).toBe('Release setting saved.');
    expect(find<HTMLInputElement>('green-deploy-release-toggle')!.checked).toBe(true);
    http.verify();
  });

  it('drops the second factor when the switch returns to the saved value', () => {
    const { fixture, http, host, find, toggle } = setup();
    toggle(true);
    find('green-deploy-release-save')!.click();
    http.expectOne(request => request.method === 'PUT').flush(stepUp, { status: 403, statusText: 'Forbidden' });
    fixture.detectChanges();
    expect(host.querySelector('app-owner-step-up')).not.toBeNull();
    toggle(false);
    expect(host.querySelector('app-owner-step-up')).toBeNull();
    expect(find<HTMLButtonElement>('green-deploy-release-save')!.disabled).toBe(true);
    http.verify();
  });

  it('shows a failed write and keeps the choice for another try', () => {
    const { fixture, http, host, find, toggle } = setup();
    toggle(true);
    find('green-deploy-release-save')!.click();
    http.expectOne(request => request.method === 'PUT').flush({}, { status: 500, statusText: 'Failed' });
    fixture.detectChanges();
    expect(host.querySelector('[role=alert]')!.textContent).toContain('could not be saved');
    expect(find<HTMLInputElement>('green-deploy-release-toggle')!.checked).toBe(true);
    expect(find<HTMLButtonElement>('green-deploy-release-save')!.disabled).toBe(false);
    // Back at the saved value the failure no longer describes anything.
    toggle(false);
    expect(host.querySelector('[role=alert]')).toBeNull();
  });

  it('shows the state without a control to a person who is not the Owner', () => {
    const { find } = setup(false);
    expect(find<HTMLInputElement>('green-deploy-release-toggle')!.disabled).toBe(true);
    expect(find('green-deploy-release-save')).toBeNull();
    expect(find('green-deploy-release-refusal')!.textContent).toContain('Only the Owner');
  });

  it('ignores an answer for the project shown before', () => {
    const { fixture, http, find, toggle, host } = setup();
    toggle(true);
    find('green-deploy-release-save')!.click();
    const earlier = http.expectOne(request => request.method === 'PUT');
    fixture.componentRef.setInput('projectName', 'Other');
    fixture.detectChanges();
    http.expectOne('/api/projects/Other/green-deploy-release').flush({ enabled: false, canEdit: true });
    earlier.flush({ enabled: true, canEdit: true });
    fixture.detectChanges();
    expect(find<HTMLInputElement>('green-deploy-release-toggle')!.checked).toBe(false);
    expect(host.querySelector('[role=status]')).toBeNull();
  });
});
