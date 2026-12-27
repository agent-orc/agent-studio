import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { AcceptanceRailSettingsComponent } from './acceptance-rail-settings';

describe('AcceptanceRailSettingsComponent', () => {
  const url = '/api/projects/Website/acceptance-rail';

  function setup(canEdit: boolean) {
    TestBed.configureTestingModule({
      imports: [AcceptanceRailSettingsComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    const fixture = TestBed.createComponent(AcceptanceRailSettingsComponent);
    fixture.componentRef.setInput('projectName', 'Website');
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne(url).flush({ enabled: false, dailyCap: 10, canEdit });
    fixture.detectChanges();
    return { fixture, http };
  }

  it('saves the switch and cap together', () => {
    const { fixture, http } = setup(true);
    const host: HTMLElement = fixture.nativeElement;
    const toggle = host.querySelector<HTMLInputElement>('input[type=checkbox]')!;
    const cap = host.querySelector<HTMLInputElement>('input[type=number]')!;
    expect(toggle.checked).toBe(false);
    expect(cap.value).toBe('10');
    toggle.checked = true;
    toggle.dispatchEvent(new Event('change'));
    cap.value = '5';
    cap.dispatchEvent(new Event('input'));
    const button = host.querySelector('button')!;
    button.click();
    fixture.detectChanges();
    expect(button.disabled).toBe(true);
    expect(button.getAttribute('aria-busy')).toBe('true');
    const request = http.expectOne(url);
    expect(request.request.method).toBe('PUT');
    expect(request.request.body).toEqual({ enabled: true, dailyCap: 5 });
    request.flush({ enabled: true, dailyCap: 5, canEdit: true });
    fixture.detectChanges();
    expect(host.textContent).toContain('Acceptance rail settings saved.');
    expect(button.disabled).toBe(false);
    expect(button.getAttribute('aria-busy')).toBeNull();
    http.verify();
  });

  it('shows an error and keeps the existing setting for an invalid cap', () => {
    const { fixture, http } = setup(true);
    const host: HTMLElement = fixture.nativeElement;
    const cap = host.querySelector<HTMLInputElement>('input[type=number]')!;
    cap.value = '0';
    cap.dispatchEvent(new Event('input'));
    host.querySelector('button')!.click();
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[role=alert]').textContent).toContain('positive whole number');
    http.expectNone(url);
    expect(fixture.componentInstance.settings()?.enabled).toBe(false);
    http.verify();
  });

  it('restores the save action and retains the draft when the write fails', () => {
    const { fixture, http } = setup(true);
    fixture.componentInstance.draftEnabled.set(true);
    fixture.componentInstance.draftDailyCap.set('5');
    const host: HTMLElement = fixture.nativeElement;
    const save = host.querySelector('button')!;
    save.click();
    http.expectOne(url).flush({}, { status: 500, statusText: 'Write failed' });
    fixture.detectChanges();

    expect(save.disabled).toBe(false);
    expect(host.querySelector('[role=alert]')!.textContent).toContain('could not be saved');
    expect(host.querySelector<HTMLInputElement>('input[type=number]')!.value).toBe('5');
    expect(host.querySelector<HTMLInputElement>('input[type=checkbox]')!.checked).toBe(true);
    save.click();
    const retry = http.expectOne(url);
    expect(retry.request.body).toEqual({ enabled: true, dailyCap: 5 });
    retry.flush({ enabled: true, dailyCap: 5, canEdit: true });
    fixture.detectChanges();
    expect(host.querySelector('[role=alert]')).toBeNull();
    http.verify();
  });

  it('ignores a save response from an earlier visit to the same project', () => {
    const { fixture, http } = setup(true);
    fixture.componentInstance.draftEnabled.set(true);
    fixture.componentInstance.draftDailyCap.set('5');
    fixture.componentInstance.save();
    const earlier = http.expectOne(url);

    fixture.componentRef.setInput('projectName', 'Other');
    fixture.detectChanges();
    http.expectOne('/api/projects/Other/acceptance-rail').flush({ enabled: false, dailyCap: 20, canEdit: true });
    fixture.componentRef.setInput('projectName', 'Website');
    fixture.detectChanges();
    http.expectOne(url).flush({ enabled: false, dailyCap: 15, canEdit: true });
    earlier.flush({ enabled: true, dailyCap: 5, canEdit: true });
    fixture.detectChanges();

    const host: HTMLElement = fixture.nativeElement;
    expect(host.querySelector<HTMLInputElement>('input[type=number]')!.value).toBe('15');
    expect(host.querySelector<HTMLInputElement>('input[type=checkbox]')!.checked).toBe(false);
    expect(host.querySelector('[role=status]')).toBeNull();
    http.verify();
  });

  it('keeps the settings owner-only', () => {
    const { fixture, http } = setup(false);
    expect(fixture.nativeElement.querySelector('section')).not.toBeNull();
    expect(fixture.nativeElement.querySelector('input').disabled).toBe(true);
    expect(fixture.nativeElement.textContent).toContain('You need permission');
    fixture.componentInstance.save();
    http.expectNone(url);
    http.verify();
  });
});
