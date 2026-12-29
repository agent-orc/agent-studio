import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import type { VoiceConversationState } from '../../../../models/voice-conversation.model';
import { VoiceConversationSettingsComponent } from './voice-conversation-settings';

describe('VoiceConversationSettingsComponent', () => {
  const url = '/api/projects/Website/voice-conversation';

  function setup(state: Partial<VoiceConversationState> = {}) {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(VoiceConversationSettingsComponent);
    fixture.componentRef.setInput('projectName', 'Website');
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne(url).flush({ enabled: false, keyStored: true, canEdit: true, ...state });
    fixture.detectChanges();
    const host: HTMLElement = fixture.nativeElement;
    const find = <T extends HTMLElement>(id: string) => host.querySelector<T>(`[data-testid="voice-conversation-${id}"]`);
    const toggle = (checked: boolean) => {
      const box = find<HTMLInputElement>('toggle')!;
      box.checked = checked;
      box.dispatchEvent(new Event('change'));
      fixture.detectChanges();
    };
    return { fixture, http, host, find, toggle };
  }

  it('is off by default, says what goes to Google and saves a changed switch', () => {
    const { fixture, http, host, find, toggle } = setup();
    expect(find<HTMLInputElement>('toggle')!.checked).toBe(false);
    expect(host.textContent).toContain('Speech, the text of the round and the spoken form of looked-up answers go to Google.');
    expect(host.textContent).toContain('In Google\'s free tier Google may use them to improve its products.');
    expect(find<HTMLButtonElement>('save')!.disabled).toBe(true);
    toggle(true);
    find('save')!.click();
    const write = http.expectOne(request => request.method === 'PUT' && request.url === url);
    expect(write.request.body).toEqual({ enabled: true });
    write.flush({ enabled: true, keyStored: false, canEdit: true });
    fixture.detectChanges();
    expect(host.querySelector('[role=status]')!.textContent).toBe('Voice setting saved.');
    expect(find('no-key')!.textContent).toContain('Store it in Settings, on the card Google Gemini.');
    expect(find('no-key')!.querySelector('a')!.getAttribute('href')).toBe('#/workspace/settings/gemini');
    http.verify();
  });

  it('shows a failed write and keeps the choice for another try', () => {
    const { fixture, http, host, find, toggle } = setup();
    toggle(true);
    find('save')!.click();
    http.expectOne(request => request.method === 'PUT').flush({}, { status: 500, statusText: 'Failed' });
    fixture.detectChanges();
    expect(host.querySelector('[role=alert]')!.textContent).toContain('could not be saved');
    expect(find<HTMLButtonElement>('save')!.disabled).toBe(false);
  });

  it('shows the state without a control to a person who is not the Owner', () => {
    const { find } = setup({ enabled: true, keyStored: false, canEdit: false });
    expect(find<HTMLInputElement>('toggle')!.disabled).toBe(true);
    expect(find('save')).toBeNull();
    expect(find('refusal')!.textContent).toBe('Only the Owner can change this setting.');
    expect(find('no-key')!.textContent).toContain('The Owner can store it in Settings, on the card Google Gemini.');
    expect(find('no-key')!.querySelector('a')).toBeNull();
  });

  it('ignores an answer for the project shown before', () => {
    const { fixture, http, find, toggle, host } = setup();
    toggle(true);
    find('save')!.click();
    const earlier = http.expectOne(request => request.method === 'PUT');
    fixture.componentRef.setInput('projectName', 'Other');
    fixture.detectChanges();
    http.expectOne('/api/projects/Other/voice-conversation').flush({ enabled: false, keyStored: true, canEdit: true });
    earlier.flush({ enabled: true, keyStored: true, canEdit: true });
    fixture.detectChanges();
    expect(find<HTMLInputElement>('toggle')!.checked).toBe(false);
    expect(host.querySelector('[role=status]')).toBeNull();
  });
});
