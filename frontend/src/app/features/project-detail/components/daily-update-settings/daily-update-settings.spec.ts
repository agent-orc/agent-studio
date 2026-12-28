import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { DailyUpdateSettingsComponent } from './daily-update-settings';

describe('DailyUpdateSettingsComponent', () => {
  const url = '/api/projects/Website/daily-update/setting';
  const timeUrl = '/api/operator/daily-update/settings';

  function setup(canEdit = true) {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(DailyUpdateSettingsComponent);
    fixture.componentRef.setInput('projectName', 'Website');
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne(url).flush({ enabled: false, canEdit });
    http.expectOne(timeUrl).flush({ time: '06:45', timeZone: 'Europe/Berlin', canEdit });
    fixture.detectChanges();
    const host: HTMLElement = fixture.nativeElement;
    const find = <T extends HTMLElement>(id: string) => host.querySelector<T>(`[data-testid="daily-update-${id}"]`);
    const set = (id: string, change: (field: HTMLInputElement) => void, event: string) => {
      const field = find<HTMLInputElement>(id)!;
      change(field);
      field.dispatchEvent(new Event(event));
      fixture.detectChanges();
    };
    return { fixture, http, host, find,
      toggle: (checked: boolean) => set('toggle', field => { field.checked = checked; }, 'change'),
      type: (value: string) => set('time', field => { field.value = value; }, 'input') };
  }

  it('is off by default and says where the script goes', () => {
    const { host, find } = setup();
    expect(find<HTMLInputElement>('toggle')!.checked).toBe(false);
    expect(find<HTMLInputElement>('toggle')!.labels![0].textContent).toBe('Daily update to listen to');
    expect(host.textContent).toContain('its script goes to Google');
    expect(host.textContent).toContain('In the free tier Google may use the script');
    expect(find<HTMLButtonElement>('save')!.disabled).toBe(true);
  });

  it('saves the switch and keeps the choice when the write fails', () => {
    const { fixture, http, host, find, toggle } = setup();
    toggle(true);
    find('save')!.click();
    http.expectOne(request => request.method === 'PUT').flush({}, { status: 500, statusText: 'Failed' });
    fixture.detectChanges();
    expect(host.querySelector('[role=alert]')!.textContent).toContain('could not be saved');
    expect(find<HTMLInputElement>('toggle')!.checked).toBe(true);

    find('save')!.click();
    const write = http.expectOne(request => request.method === 'PUT');
    expect([write.request.url, write.request.body]).toEqual([url, { enabled: true }]);
    write.flush({ enabled: true, canEdit: true });
    fixture.detectChanges();
    expect(host.querySelector('[role=status]')!.textContent).toBe('Setting saved.');
    http.verify();
  });

  it('saves another time', () => {
    const { fixture, http, host, find, type } = setup();
    expect(host.textContent).toContain('time zone Europe/Berlin');
    expect(find<HTMLButtonElement>('time-save')!.disabled).toBe(true);
    type('');
    expect(find<HTMLButtonElement>('time-save')!.disabled).toBe(true);
    type('07:15');
    find('time-save')!.click();
    const write = http.expectOne(timeUrl);
    expect(write.request.body).toEqual({ time: '07:15' });
    write.flush({ time: '07:15', timeZone: 'Europe/Berlin', canEdit: true });
    fixture.detectChanges();
    expect(host.querySelector('[role=status]')!.textContent).toBe('Time saved.');
    expect(find<HTMLButtonElement>('time-save')!.disabled).toBe(true);
  });

  it('shows only the state to a person who is not the Owner', () => {
    const { find } = setup(false);
    expect(find<HTMLInputElement>('toggle')!.disabled).toBe(true);
    expect(find<HTMLInputElement>('time')!.disabled).toBe(true);
    expect([find('save'), find('time-save')]).toEqual([null, null]);
    expect(find('refusal')!.textContent).toBe('Only the Owner can change this setting.');
  });

  it('ignores an answer for the project shown before', () => {
    const { fixture, http, find, toggle } = setup();
    toggle(true);
    find('save')!.click();
    const earlier = http.expectOne(request => request.method === 'PUT');
    fixture.componentRef.setInput('projectName', 'Other');
    fixture.detectChanges();
    http.expectOne('/api/projects/Other/daily-update/setting').flush({ enabled: false, canEdit: true });
    earlier.flush({ enabled: true, canEdit: true });
    fixture.detectChanges();
    expect(find<HTMLInputElement>('toggle')!.checked).toBe(false);
  });
});
