import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { RoundPlayerService } from '../../services/round-player.service';
import { MemberPlayerComponent } from './member-player';

const URL = '/api/projects/P/morning-round/speech';
const member = (instanceId: string, roleId: string) => ({
  instanceId, roleId, voice: 'v', rate: 1, fixedParts: 1, parts: [{ text: `Text of ${instanceId}.`, seconds: 5, levels: [], url: '/s' }],
});

describe('MemberPlayerComponent', () => {
  let http: HttpTestingController;
  let fixture: ComponentFixture<MemberPlayerComponent>;
  const find = (id: string) => (fixture.nativeElement as HTMLElement).querySelector<HTMLElement>(`[data-testid="${id}"]`);

  beforeEach(() => {
    vi.stubGlobal('Audio', class extends EventTarget { play = () => Promise.resolve(); pause = () => undefined; });
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    http = TestBed.inject(HttpTestingController);
    fixture = TestBed.createComponent(MemberPlayerComponent);
    fixture.componentRef.setInput('project', 'P');
    fixture.componentRef.setInput('instanceId', 'a');
    fixture.componentRef.setInput('name', 'Rowan');
    fixture.detectChanges();
  });
  afterEach(() => { fixture.destroy(); vi.unstubAllGlobals(); });

  function answer(state = 'ready'): void {
    http.expectOne(URL).flush({ state, members: [member('a', 'chief-of-staff'), member('b', 'quality-lead')] });
    fixture.detectChanges();
  }

  it('stops when the page goes on to another member, or closes', () => {
    answer();
    const player = TestBed.inject(RoundPlayerService);
    find('member-play')!.click();
    fixture.detectChanges();
    expect(find('round-speaker-name')?.textContent).toBe('Rowan');
    fixture.componentRef.setInput('instanceId', 'b');
    fixture.componentRef.setInput('name', 'Jordan');
    fixture.detectChanges();
    expect(player.speaker()).toBeNull();
    expect(find('member-play')?.textContent).toContain('Play Jordan');
    find('member-play')!.click();
    expect(player.speaker()?.member.instanceId).toBe('b');
    fixture.destroy();
    expect(player.speaker()).toBeNull();
  });

  it('shows the picture of the member, and the drawing of the role without one', () => {
    fixture.componentRef.setInput('portrait', '/api/workspaces/w/portraits/p');
    answer();
    find('member-play')!.click();
    fixture.detectChanges();
    const face = () => find('round-speaker-face') as HTMLImageElement;
    expect(face().getAttribute('src')).toBe('/api/workspaces/w/portraits/p');
    expect(face().alt).toBe('Picture of Rowan');
    face().dispatchEvent(new Event('error'));
    fixture.detectChanges();
    expect(face().getAttribute('src'), 'a picture that does not load').toBe('assets/portraits/chief-of-staff.svg');
    fixture.componentRef.setInput('portrait', null);
    fixture.detectChanges();
    expect(face().getAttribute('src')).toBe('assets/portraits/chief-of-staff.svg');
  });

  it('starts once on its own when a click opened it', () => {
    fixture.componentRef.setInput('autostart', true);
    answer();
    expect(find('member-stop')).not.toBeNull();
    find('member-stop')!.click();
    fixture.detectChanges();
    expect(find('member-play')).not.toBeNull();
  });

  it('shows only the text of its member while nothing can be played', () => {
    answer('limit');
    expect(find('round-notice-limit')).not.toBeNull();
    expect(find('round-text-a')?.textContent).toContain('Text of a.');
    expect(find('round-text-b')).toBeNull();
  });

  it('says that there is nothing to play for a member outside the round', () => {
    fixture.componentRef.setInput('instanceId', 'c');
    answer();
    expect(find('round-notice-none')).not.toBeNull();
    expect(find('member-play')).toBeNull();
  });

  it('reads again after a failed read', () => {
    http.expectOne(URL).flush('', { status: 404, statusText: 'Not found' });
    fixture.detectChanges();
    find('round-notice-retry')!.click();
    answer();
    expect(find('member-play')).not.toBeNull();
  });
});
