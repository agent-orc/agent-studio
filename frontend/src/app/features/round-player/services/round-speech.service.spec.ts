import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { PREPARING_CHECK_MS, RoundSpeechService } from './round-speech.service';

const URL = '/api/projects/My%20Project/morning-round/speech';
const member = (roleId: string, over = {}) => ({
  instanceId: roleId, roleId, voice: 'v', rate: 1, fixedParts: null, parts: [{ text: 'T.', seconds: 1, levels: [], url: '/s' }], ...over,
});

describe('RoundSpeechService', () => {
  let http: HttpTestingController;
  let speeches: RoundSpeechService;

  beforeEach(() => {
    vi.useFakeTimers();
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    http = TestBed.inject(HttpTestingController);
    speeches = TestBed.inject(RoundSpeechService);
  });
  afterEach(() => { http.verify(); vi.useRealTimers(); });

  it('reads once for all players of a project and puts the members in the order of the round', () => {
    const first = speeches.open('My Project');
    const second = speeches.open('My Project');
    http.expectOne(URL).flush({ state: 'ready', members: [
      member('someone-else'), member('cost-controller', { rate: 0 }), member('quality-lead', { parts: [] }), member('chief-of-staff', { rate: 1.3 }),
    ] });
    const read = second.read();
    expect(typeof read === 'object' && read.members.map(row => [row.roleId, row.rate]))
      .toEqual([['chief-of-staff', 1.3], ['cost-controller', 1], ['someone-else', 1]]);
    first.release();
    expect(second.read()).toBe(read);
    second.release();
    speeches.open('My Project');
    http.expectOne(URL);
  });

  it('checks every ten seconds while the sound is prepared, also after a failed check', () => {
    const speech = speeches.open('My Project');
    http.expectOne(URL).flush({ state: 'preparing', members: [] });
    vi.advanceTimersByTime(PREPARING_CHECK_MS - 1);
    http.expectNone(URL);
    vi.advanceTimersByTime(1);
    http.expectOne(URL).flush('', { status: 500, statusText: 'Error' });
    expect(speech.read()).toMatchObject({ state: 'preparing' });
    vi.advanceTimersByTime(PREPARING_CHECK_MS);
    http.expectOne(URL).flush({ state: 'ready', members: [member('quality-lead')] });
    expect(speech.read()).toMatchObject({ state: 'ready' });
    vi.advanceTimersByTime(PREPARING_CHECK_MS * 3);
    http.expectNone(URL);
  });

  it('ends the checks when the player leaves', () => {
    const speech = speeches.open('My Project');
    http.expectOne(URL).flush({ state: 'preparing', members: [] });
    speech.release();
    vi.advanceTimersByTime(PREPARING_CHECK_MS * 3);
    http.expectNone(URL);
  });

  it('takes an answer of another shape as a failed read, and reads again on request', () => {
    const speech = speeches.open('My Project');
    http.expectOne(URL).flush([]);
    expect(speech.read()).toBe('failed');
    speeches.retry('My Project');
    expect(speech.read()).toBe('loading');
    http.expectOne(URL).flush({ state: 'ready', members: [] });
    expect(speech.read()).toEqual({ state: 'none', members: [] });
  });
});
