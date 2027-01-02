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
    http.expectOne(url).flush({ enabled: false, canEdit });
    fixture.detectChanges();
    return { fixture, http };
  }

  it('shows and saves only the automatic acceptance switch', () => {
    const { fixture, http } = setup(true);
    const host: HTMLElement = fixture.nativeElement;
    const toggle = host.querySelector<HTMLInputElement>('input[type=checkbox]')!;
    expect(host.querySelector('input[type=number]')).toBeNull();
    expect(host.textContent).toContain('Accept finished cards automatically');
    expect(host.textContent).toContain('Accepts each card with a passing review and verified integration. Holds and open decisions stay with you.');
    expect(toggle.checked).toBe(false);
    toggle.checked = true;
    toggle.dispatchEvent(new Event('change'));
    const button = host.querySelector('button')!;
    button.click();
    fixture.detectChanges();
    expect(button.disabled).toBe(true);
    expect(button.getAttribute('aria-busy')).toBe('true');
    const request = http.expectOne(url);
    expect(request.request.method).toBe('PUT');
    expect(request.request.body).toEqual({ enabled: true });
    request.flush({ enabled: true, canEdit: true });
    fixture.detectChanges();
    expect(host.textContent).toContain('Acceptance rail settings saved.');
    expect(button.disabled).toBe(false);
    expect(button.getAttribute('aria-busy')).toBeNull();
    http.verify();
  });

  it('restores the save action and retains the draft when the write fails', () => {
    const { fixture, http } = setup(true);
    fixture.componentInstance.draftEnabled.set(true);
    const host: HTMLElement = fixture.nativeElement;
    const save = host.querySelector('button')!;
    save.click();
    http.expectOne(url).flush({}, { status: 500, statusText: 'Write failed' });
    fixture.detectChanges();

    expect(save.disabled).toBe(false);
    expect(host.querySelector('[role=alert]')!.textContent).toContain('could not be saved');
    expect(host.querySelector<HTMLInputElement>('input[type=checkbox]')!.checked).toBe(true);
    save.click();
    const retry = http.expectOne(url);
    expect(retry.request.body).toEqual({ enabled: true });
    retry.flush({ enabled: true, canEdit: true });
    fixture.detectChanges();
    expect(host.querySelector('[role=alert]')).toBeNull();
    http.verify();
  });

  it('ignores a save response from an earlier visit to the same project', () => {
    const { fixture, http } = setup(true);
    fixture.componentInstance.draftEnabled.set(true);
    fixture.componentInstance.save();
    const earlier = http.expectOne(url);

    fixture.componentRef.setInput('projectName', 'Other');
    fixture.detectChanges();
    http.expectOne('/api/projects/Other/acceptance-rail').flush({ enabled: false, canEdit: true });
    fixture.componentRef.setInput('projectName', 'Website');
    fixture.detectChanges();
    http.expectOne(url).flush({ enabled: false, canEdit: true });
    earlier.flush({ enabled: true, canEdit: true });
    fixture.detectChanges();

    const host: HTMLElement = fixture.nativeElement;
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
