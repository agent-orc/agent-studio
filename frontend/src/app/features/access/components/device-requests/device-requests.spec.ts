import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { vi } from 'vitest';
import { STEP_UP_ACTIONS } from '../../../../models/step-up.model';
import { AuthService, AuthSessionState } from '../../../../services/auth.service';
import { ConfirmingDevicesService, type DeviceRequest } from '../../services/confirming-devices.service';
import { DeviceRequestsComponent } from './device-requests';

const first: DeviceRequest = {
  id: 'a'.repeat(32), method: 'POST', path: '/api/auth/api-tokens', query: '?project=alpha',
  action: STEP_UP_ACTIONS.apiTokenCreate, body: '{ "name": "First", "role": "viewer", "projects": ["alpha"] }',
  expiresAt: '2027-01-03T11:00:00Z',
};
const second = { ...first, id: 'b'.repeat(32), body: '{"name":"Second"}' };
const overview = (...requests: DeviceRequest[]) => ({ requests, hasSecurityKey: false, devices: [] });
const url = '/api/auth/confirming-devices';

describe('DeviceRequestsComponent', () => {
  function render(hasSecurityKey = false) {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting(), ConfirmingDevicesService],
    });
    TestBed.inject(AuthSessionState).status.set({
      profile: 'networked', bootstrapRequired: false, authenticated: true,
      user: { id: 'one', username: 'owner', displayName: 'Owner', role: 'owner', projects: [],
        disabled: false, mustChangePassword: false, hasPasskey: hasSecurityKey },
    });
    const fixture = TestBed.createComponent(DeviceRequestsComponent);
    const devices = TestBed.inject(ConfirmingDevicesService);
    const http = TestBed.inject(HttpTestingController);
    const root: HTMLElement = fixture.nativeElement;
    const rows = () => root.querySelectorAll<HTMLElement>('[data-testid="device-request"]');
    devices.overview.set({ ...overview(first, second), hasSecurityKey });
    fixture.detectChanges();
    rows()[0].querySelector('button')!.click();
    fixture.detectChanges();
    const verify = async () => {
      const input = root.querySelector('input')!;
      input.value = '123456';
      input.dispatchEvent(new Event('input'));
      fixture.detectChanges();
      root.querySelector<HTMLButtonElement>('app-owner-step-up button')!.click();
      const request = http.expectOne('/api/v1/studio/auth/step-up');
      expect(request.request.body.purpose).toEqual({ action: first.action, method: first.method,
        path: first.path, query: first.query, body: first.body, confirmationId: first.id });
      request.flush(null);
      await fixture.whenStable();
      fixture.detectChanges();
      return http.expectOne(first.path + first.query);
    };
    return { fixture, devices, http, root, rows, verify };
  }

  it('offers the key again when a refresh drops the selected remote request', () => {
    const { fixture, devices, root, rows, http } = render(true);
    expect(rows()[0].querySelector('input')).toBeNull();
    expect(rows()[0].textContent).toContain('Confirm with security key');
    devices.overview.set({ ...overview(), hasSecurityKey: true });
    fixture.detectChanges();
    expect(fixture.componentInstance.selected()).toBeNull();
    expect(root.textContent).toContain('View requests with a security key');
    http.verify();
  });

  it('shows pending feedback, allows retry after cancellation and reads only after proof', async () => {
    const { fixture, devices, root, http } = render(true);
    devices.overview.set({ ...overview(), hasSecurityKey: true });
    fixture.detectChanges();
    const button = root.querySelector<HTMLButtonElement>('button')!;
    const proof = vi.spyOn(TestBed.inject(AuthService), 'verifyStepUp')
      .mockRejectedValueOnce(new DOMException('Cancelled', 'NotAllowedError'))
      .mockResolvedValueOnce();
    button.click();
    fixture.detectChanges();
    expect(button.getAttribute('aria-busy')).toBe('true');
    expect(button.disabled).toBe(true);
    await vi.waitFor(() => expect(fixture.componentInstance.busy()).toBe(false));
    fixture.detectChanges();
    expect(root.querySelector('[role=alert]')?.textContent).toContain('Security key verification was cancelled');
    http.expectNone(url + '/requests');
    const retry = fixture.componentInstance.viewWithKey();
    await Promise.resolve();
    expect(proof).toHaveBeenLastCalledWith({ passkey: true }, expect.objectContaining({
      action: STEP_UP_ACTIONS.deviceRequests, url: url + '/requests', method: 'POST', body: {},
    }));
    const list = http.expectOne({ method: 'POST', url: url + '/requests' });
    expect(list.request.body).toEqual({});
    list.flush({ ...overview(), hasSecurityKey: true });
    await retry;
    fixture.detectChanges();
    expect(root.querySelector('[role=status]')?.textContent).toContain('No waiting requests.');
    expect(root.querySelector('[role=alert]')).toBeNull();
    expect(button.disabled).toBe(false);
    http.verify();
  });

  it('keeps the form with its row and sends the exact verified bytes once', async () => {
    const { fixture, devices, http, root, rows, verify } = render();
    const row = rows()[0];
    devices.overview.set(overview({ ...second }, { ...first }));
    fixture.detectChanges();
    expect(rows()[1]).toBe(row);
    expect(row.querySelector('input')).toBeTruthy();
    const action = await verify();
    expect(action.request.method).toBe(first.method);
    expect(action.request.body).toBe(first.body);
    expect(action.request.headers.get('Content-Type')).toBe('application/json');
    expect(row.querySelector('[aria-busy="true"]')).toBeTruthy();
    await fixture.componentInstance.confirm();
    action.flush({ name: 'First' });
    await fixture.whenStable();
    http.expectOne(url).flush(overview(second));
    await fixture.whenStable();
    fixture.detectChanges();
    expect(rows().length).toBe(1);
    expect(root.querySelector('[role=status]')?.textContent).toContain('First');
    expect(rows()[0].querySelector('button')!.disabled).toBe(true);
    root.querySelector<HTMLButtonElement>('[role=status] button')!.click();
    fixture.detectChanges();
    expect(rows()[0].querySelector('button')!.disabled).toBe(false);
    http.verify();
  });

  it('reports a refused confirmation and drops an expired selection on reload', async () => {
    const { fixture, http, root, verify } = render();
    const action = await verify();
    action.flush({ error: 'confirmation-ended' }, { status: 409, statusText: 'Conflict' });
    await fixture.whenStable();
    http.expectOne(url).flush(overview(second));
    await fixture.whenStable();
    fixture.detectChanges();
    expect(root.querySelector('[role=alert]')).toBeTruthy();
    expect(fixture.componentInstance.target()).toBeNull();
    await fixture.componentInstance.confirm();
    http.verify();
  });

  it('ignores a slow overview that still includes a spent request', async () => {
    const { devices, http } = render();
    const old = devices.load();
    const slow = http.expectOne(url);
    const current = devices.load();
    http.expectOne(url).flush(overview());
    await current;
    slow.flush(overview(first));
    await old;
    expect(devices.requests()).toEqual([]);
    http.verify();
  });
});
