import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { ROUND_ROLES } from '../../models/round-role';
import type { RoundMember } from '../../models/round-seat';
import { RoundTalkComponent } from './round-talk';

const PROJECT = { id: 'P-1', name: 'Website', shortCode: 'WEB', workspaceId: 'ws', workspaceName: 'W', segment: 'website' };
const member = (id: string, name: string): RoundMember => ({ id, name, line: null, portraitUrl: null, report: { state: 'loading' } });

describe('RoundTalkComponent', () => {
  async function setup(answer: object | null) {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(RoundTalkComponent);
    const show = (person: RoundMember) => {
      fixture.componentRef.setInput('seat', { role: ROUND_ROLES[3], figure: { state: 'loading' }, member: { state: 'ready', value: person } });
      fixture.componentRef.setInput('member', person);
      fixture.componentRef.setInput('project', PROJECT);
      fixture.componentRef.setInput('text', null);
    };
    show(member('TMI-4', 'Jordan'));
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/Website/voice-conversation').flush(answer);
    await fixture.whenStable();
    const host: HTMLElement = fixture.nativeElement;
    return { fixture, http, host, show, find: (id: string) => host.querySelector(`[data-testid="morning-round-${id}"]`) };
  }

  for (const [name, answer] of [
    ['off', { enabled: false, keyStored: true, canEdit: true }], ['of somebody else', { enabled: true, keyStored: true, canEdit: false }],
    ['unknown to the server', []], ['empty', null],
  ] as const) {
    it(`renders nothing while the setting is ${name}`, async () => {
      expect((await setup(answer)).host.children).toHaveLength(0);
    });
  }

  it('names the place of a missing key instead of the button', async () => {
    const { find, host } = await setup({ enabled: true, keyStored: false, canEdit: true });
    expect(find('voice-no-key')!.textContent).toContain('Store it in Settings, on the card Google Gemini.');
    expect(host.querySelector('a')!.getAttribute('href')).toBe('#/workspace/settings/gemini');
    expect(find('talk')).toBeNull();
  });

  it('reads the setting once for all members of a project and offers the member shown', async () => {
    const { fixture, http, find, show } = await setup({ enabled: true, keyStored: true, canEdit: true });
    expect(find('talk')!.textContent).toBe('Talk with Jordan');
    show(member('TMI-5', 'Riley'));
    await fixture.whenStable();
    expect(find('talk')!.textContent).toBe('Talk with Riley');
    http.verify();
  });
});
