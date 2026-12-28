import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { MorningRoundSpeechSettingsComponent } from './morning-round-speech-settings';

describe('MorningRoundSpeechSettingsComponent', () => {
  const url = '/api/projects/Website/morning-round/speech/setting';
  const budgetUrl = '/api/workspace/speech';
  const budget = { keyStored: true, month: '2026-12', monthlyLimitUsd: 5, usedUsd: 0.42, calculated: true };

  function setup(canEdit = true, amounts = budget) {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(MorningRoundSpeechSettingsComponent);
    fixture.componentRef.setInput('projectName', 'Website');
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne(url).flush({ enabled: false, canEdit });
    if (canEdit) http.expectOne(budgetUrl).flush(amounts);
    fixture.detectChanges();
    const host: HTMLElement = fixture.nativeElement;
    const find = <T extends HTMLElement>(id: string) => host.querySelector<T>(`[data-testid="morning-round-speech-${id}"]`);
    const toggle = (checked: boolean) => {
      const box = find<HTMLInputElement>('toggle')!;
      box.checked = checked;
      box.dispatchEvent(new Event('change'));
      fixture.detectChanges();
    };
    const type = (value: string) => {
      const field = find<HTMLInputElement>('limit')!;
      field.value = value;
      field.dispatchEvent(new Event('input'));
      fixture.detectChanges();
    };
    return { fixture, http, host, find, toggle, type };
  }

  it('is off by default and says where the texts go', () => {
    const { host, find, toggle } = setup();
    expect(find<HTMLInputElement>('toggle')!.checked).toBe(false);
    expect(find<HTMLInputElement>('toggle')!.labels![0].textContent).toBe('Read the morning round aloud');
    expect(host.textContent).toContain('go to Google');
    expect(host.textContent).toContain('In the free tier Google may use the texts');
    expect(find<HTMLButtonElement>('save')!.disabled).toBe(true);
    toggle(true);
    expect(find<HTMLButtonElement>('save')!.disabled).toBe(false);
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
    expect(host.querySelector('[role=alert]')).toBeNull();
    expect(host.querySelector('[role=status]')!.textContent).toBe('Setting saved.');
    expect(find<HTMLButtonElement>('save')!.disabled).toBe(true);
    http.verify();
  });

  it('shows the amount as calculated and saves another limit', () => {
    const { fixture, http, host, find, type } = setup();
    expect(find('used')!.textContent).toBe('Used in December 2026: $0.42 of $5.00, calculated from the list price.');
    expect(find('no-key')).toBeNull();
    expect(find<HTMLButtonElement>('limit-save')!.disabled).toBe(true);
    type('');
    expect(find<HTMLButtonElement>('limit-save')!.disabled).toBe(true);
    type('2000');
    find('limit-save')!.click();
    http.expectOne(`${budgetUrl}/limit`).flush({}, { status: 400, statusText: 'Bad Request' });
    fixture.detectChanges();
    expect(host.querySelector('[role=alert]')!.textContent).toContain('from 0 to 1,000');

    type('12.5');
    find('limit-save')!.click();
    const write = http.expectOne(`${budgetUrl}/limit`);
    expect(write.request.body).toEqual({ monthlyLimitUsd: 12.5 });
    write.flush({ ...budget, monthlyLimitUsd: 12.5 });
    fixture.detectChanges();
    expect(find('used')!.textContent).toContain('of $12.50');
    expect(host.querySelector('[role=status]')!.textContent).toBe('Limit saved.');
  });

  it('names a missing key', () => {
    const { find } = setup(true, { ...budget, keyStored: false });
    expect(find('no-key')!.textContent).toContain('gemini-api-key');
  });

  it('shows only the state to a person who is not the Owner and asks for no budget', () => {
    const { http, find } = setup(false);
    expect(find<HTMLInputElement>('toggle')!.disabled).toBe(true);
    expect(find('save')).toBeNull();
    expect(find('limit')).toBeNull();
    expect(find('refusal')!.textContent).toBe('Only the Owner can change this setting.');
    http.verify();
  });

  it('ignores an answer for the project shown before', () => {
    const { fixture, http, find, toggle } = setup();
    toggle(true);
    find('save')!.click();
    const earlier = http.expectOne(request => request.method === 'PUT');
    fixture.componentRef.setInput('projectName', 'Other');
    fixture.detectChanges();
    http.expectOne('/api/projects/Other/morning-round/speech/setting').flush({ enabled: false, canEdit: true });
    http.expectOne(budgetUrl).flush(budget);
    earlier.flush({ enabled: true, canEdit: true });
    fixture.detectChanges();
    expect(find<HTMLInputElement>('toggle')!.checked).toBe(false);
  });
});
