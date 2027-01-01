import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { RoundPlayerService } from '../../../round-player';
import { LookSound } from './look-sound';
import { LookService } from './look.service';

const member = { id: 'one', name: 'Casey', roleId: 'quality-lead', role: 'Quality lead', place: 0 };
const sample = { url: '/sample.wav', seconds: 2, text: 'Good morning.' };
const endpoint = '/api/workspace/speech/sample';

describe('LookSound', () => {
  let sound: LookSound;
  let http: HttpTestingController;
  const playMember = vi.fn();

  beforeEach(async () => {
    playMember.mockClear();
    TestBed.configureTestingModule({ providers: [
      provideHttpClient(), provideHttpClientTesting(), LookSound,
      { provide: LookService, useValue: {
        team: signal(null), draft: signal({ members: { one: { speech: { rate: 1 } } } }),
      } },
      { provide: RoundPlayerService, useValue: {
        playMember, release: vi.fn(), playing: () => false, problem: () => null,
      } },
    ] });
    sound = TestBed.inject(LookSound);
    http = TestBed.inject(HttpTestingController);
    TestBed.tick();
    http.expectOne('/api/workspace/speech').flush({ keyStored: true, monthlyLimitUsd: 10, usedUsd: 0 });
    await Promise.resolve();
  });

  it('requests a pending voice only once when switching back and plays only the last choice', async () => {
    const first = sound.sample(member, 'Kore');
    const other = sound.sample(member, 'Puck');
    const last = sound.sample(member, 'Kore');
    const requests = http.match(endpoint);
    expect(requests.map(request => request.request.body.voice)).toEqual(['Kore', 'Puck']);
    requests[0].flush(sample);
    await Promise.all([first, last]);
    requests[1].flush({ ...sample, url: '/other.wav' });
    await other;
    expect(playMember).toHaveBeenCalledTimes(1);
    expect(playMember).toHaveBeenCalledWith(sound, expect.objectContaining({ voice: 'Kore' }), 1);
    expect(sound.loading()).toBeNull();
    http.verify();
  });

  it('lets a failed sound load be retried and reuses the successful response', async () => {
    const failed = sound.sample(member, 'Kore');
    http.expectOne(endpoint).flush(null, { status: 502, statusText: 'Bad Gateway' });
    await failed;
    expect(sound.problem()).toContain('Try again');
    expect(sound.loading()).toBeNull();
    expect(playMember).not.toHaveBeenCalled();
    const retry = sound.sample(member, 'Kore');
    http.expectOne(endpoint).flush(sample);
    await retry;
    await sound.sample(member, 'Kore');
    expect(sound.problem()).toBeNull();
    expect(playMember).toHaveBeenCalledTimes(2);
    http.verify();
  });
});
