import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { RoundPlayerComponent } from './round-player';

const member = (instanceId: string, roleId: string) => ({
  instanceId, roleId, voice: 'v', rate: 1, fixedParts: 1, parts: [{ text: `Text of ${instanceId}.`, seconds: 5, levels: [], url: '/s' }],
});

describe('RoundPlayerComponent', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('shows the picture of each member, and the drawing of the role without one', () => {
    vi.stubGlobal('Audio', class extends EventTarget { play = () => Promise.resolve(); pause = () => undefined; });
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(RoundPlayerComponent);
    fixture.componentRef.setInput('project', 'P');
    fixture.componentRef.setInput('portraits', { a: '/picture-of-a' });
    fixture.detectChanges();
    TestBed.inject(HttpTestingController).expectOne('/api/projects/P/morning-round/speech')
      .flush({ state: 'ready', members: [member('a', 'chief-of-staff'), member('b', 'quality-lead')] });
    fixture.detectChanges();
    const find = (id: string) => (fixture.nativeElement as HTMLElement).querySelector<HTMLElement>(`[data-testid="${id}"]`)!;
    find('round-play').click();
    fixture.detectChanges();
    expect(find('round-speaker-face').getAttribute('src')).toBe('/picture-of-a');
    find('round-next').click();
    fixture.detectChanges();
    expect(find('round-speaker-face').getAttribute('src')).toBe('assets/portraits/quality-lead.svg');
    fixture.destroy();
  });
});
