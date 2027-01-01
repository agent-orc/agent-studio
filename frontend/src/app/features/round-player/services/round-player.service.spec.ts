import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { SpeechMember } from '../models/round-speech';
import { ROUND_TIME_KEY, RoundPlayerService } from './round-player.service';

/** The parts of an audio element the player uses, with the events in the hands of the test. */
class FakeAudio extends EventTarget {
  static last: FakeAudio;
  static created = 0;
  src = ''; paused = true; ended = false; currentTime = 0; duration = NaN;
  playbackRate = 1; defaultPlaybackRate = 1; preservesPitch = false;
  play = vi.fn(() => { this.paused = false; return Promise.resolve(); });
  pause = vi.fn(() => { this.paused = true; });
  constructor() { super(); FakeAudio.last = this; FakeAudio.created++; }
  finish(): void { this.paused = true; this.dispatchEvent(new Event('ended')); }
}

const member = (id: string, over: Partial<SpeechMember> = {}): SpeechMember => ({
  instanceId: id, roleId: id, voice: 'v', rate: 1, fixedParts: null,
  parts: [1, 2, 3, 4].map(part => ({ text: `${id} ${part}`, seconds: 5, levels: [50], url: `/${id}/${part}` })), ...over,
});
const ROUND = [member('a'), member('b', { rate: 1.3 }), member('c')];

describe('RoundPlayerService', () => {
  const owner = {};
  let stored: string | null;
  let player: RoundPlayerService;
  const where = () => {
    const speaker = player.speaker();
    return speaker && `${speaker.member.instanceId}${speaker.part + 1}${speaker.ended ? ' ended' : speaker.speaking ? '' : ' pause'}`;
  };

  beforeEach(() => {
    vi.useFakeTimers();
    vi.stubGlobal('Audio', FakeAudio);
    FakeAudio.created = 0;
    stored = localStorage.getItem(ROUND_TIME_KEY);
    // One part each: 14.25 to 16.4 s.
    localStorage.setItem(ROUND_TIME_KEY, '10');
    player = TestBed.inject(RoundPlayerService);
  });
  afterEach(() => {
    TestBed.resetTestingModule();
    if (stored === null) localStorage.removeItem(ROUND_TIME_KEY); else localStorage.setItem(ROUND_TIME_KEY, stored);
    vi.unstubAllGlobals();
    vi.useRealTimers();
  });

  it('changes the speed of what plays, and of nothing another player started', () => {
    player.playMember(owner, ROUND[0], 2);
    player.setRate({}, 0.9);
    expect(FakeAudio.last.playbackRate).toBe(1);
    player.setRate(owner, 1.3);
    expect(FakeAudio.last).toMatchObject({ playbackRate: 1.3, defaultPlaybackRate: 1.3, src: '/a/1' });
    expect(player.speaker()?.member.rate).toBe(1.3);
    expect(player.clock()?.total).toBeCloseTo(10 / 1.3 + 0.35);
    FakeAudio.last.finish();
    vi.advanceTimersByTime(350);
    expect(FakeAudio.last).toMatchObject({ playbackRate: 1.3, src: '/a/2' });
  });

  it('plays members and parts in order with the pauses between them', () => {
    player.playMember(owner, ROUND[0], 2);
    expect(where()).toBe('a1');
    FakeAudio.last.finish();
    expect(where()).toBe('a2 pause');
    vi.advanceTimersByTime(349);
    expect(FakeAudio.last.play).toHaveBeenCalledTimes(1);
    vi.advanceTimersByTime(1);
    expect(where()).toBe('a2');

    player.playRound(owner, ROUND);
    FakeAudio.last.finish();
    vi.advanceTimersByTime(699);
    expect(where()).toBe('b1 pause');
    vi.advanceTimersByTime(1);
    expect(where()).toBe('b1');
    expect(FakeAudio.last).toMatchObject({ src: '/b/1', playbackRate: 1.3, preservesPitch: true });
    expect([...player.progress().values()]).toEqual([1, 0, 0]);
    FakeAudio.last.finish(); vi.advanceTimersByTime(700);
    FakeAudio.last.finish();
    expect(where()).toBe('c1 ended');
    expect([...player.progress().values()]).toEqual([1, 1, 1]);
    expect(player.playing(owner)).toBe(false);
  });

  it('follows the sound by its real length', () => {
    player.playMember(owner, ROUND[0], 2);
    Object.assign(FakeAudio.last, { duration: 2, currentTime: 1 });
    vi.advanceTimersByTime(40);
    expect(player.speaker()?.place).toBe(0.5);
    // Half of the first of two parts of 5 s with a pause of 0.35 s.
    expect(player.progress().get('a')).toBeCloseTo(2.5 / 10.35);
    expect(player.clock()).toEqual({ elapsed: 2.5, total: 10.35 });
  });

  it('ends after the current part, or adds one, also after the end', () => {
    player.playMember(owner, ROUND[0], 3);
    player.shorter();
    expect(player.speaker()?.canShorten).toBe(false);
    FakeAudio.last.finish();
    expect(where()).toBe('a1 ended');
    player.more();
    expect(where()).toBe('a2');
    player.more();
    FakeAudio.last.finish(); vi.advanceTimersByTime(350);
    expect(where()).toBe('a3');
    player.more();
    expect(player.speaker()?.canExtend).toBe(false);
    player.more();
    FakeAudio.last.finish(); vi.advanceTimersByTime(350);
    FakeAudio.last.finish();
    expect(where()).toBe('a4 ended');
  });

  it('goes to the next member, and after the last one the round ends', () => {
    player.playRound(owner, ROUND);
    player.next();
    expect(where()).toBe('b1');
    player.next(); player.next();
    expect(where()).toBe('c1 ended');
    expect(FakeAudio.last.paused).toBe(true);
  });

  it('fits what is still to come when the time changes, and leaves a chosen length alone', () => {
    player.playRound(owner, ROUND);
    player.next();
    player.setSeconds(600);
    expect(player.clock()?.total, 'a stays at one part, b and c get four').toBeCloseTo(5 + 20 / 1.3 + 1.05 + 21.05 + 1.4);
    player.shorter();
    player.setSeconds(595);
    expect(player.clock()?.total).toBeCloseTo(5 + 5 / 1.3 + 21.05 + 1.4);
    player.setSeconds(10);
    expect(player.clock()?.total).toBeCloseTo(5 + 5 / 1.3 + 5 + 1.4);
    expect(localStorage.getItem(ROUND_TIME_KEY)).toBe('10');
    expect(where()).toBe('b1');
  });

  it('never cuts a part that is being spoken', () => {
    player.setSeconds(600);
    player.playRound(owner, ROUND);
    FakeAudio.last.finish(); vi.advanceTimersByTime(350);
    player.setSeconds(10);
    expect(where()).toBe('a2');
    FakeAudio.last.finish(); vi.advanceTimersByTime(700);
    expect(where()).toBe('b1');
  });

  it('has one sound: a second player takes over, and only the owner stops it by leaving', () => {
    const other = {};
    player.playRound(owner, ROUND);
    player.playMember(other, ROUND[2], 1);
    expect([player.playing(owner), player.playing(other), FakeAudio.created]).toEqual([false, true, 1]);
    player.release(owner);
    expect(where()).toBe('c1');
    player.release(other);
    expect([where(), FakeAudio.last.paused]).toEqual([null, true]);
  });

  it('drops the pending part when stopped in a pause and restarted immediately', () => {
    player.playMember(owner, ROUND[0], 2);
    FakeAudio.last.finish();
    player.stop();
    player.playMember(owner, ROUND[1], 1);
    vi.advanceTimersByTime(1000);
    expect(where()).toBe('b1');
    expect(FakeAudio.last.play).toHaveBeenCalledTimes(2);
  });

  it('stops on connection loss mid-part and lets the next click restart', () => {
    player.playRound(owner, ROUND);
    vi.advanceTimersByTime(100);
    FakeAudio.last.dispatchEvent(new Event('error'));
    expect(player.playing(owner)).toBe(false);
    expect(player.problem(owner)).toBe('The sound could not be loaded. Click play again.');
    player.playRound(owner, ROUND);
    expect([where(), player.problem(owner)]).toEqual(['a1', null]);
  });

  it('stops when the document closes, in a pause as well', () => {
    player.playMember(owner, ROUND[0], 2);
    FakeAudio.last.finish();
    window.dispatchEvent(new Event('pagehide'));
    vi.advanceTimersByTime(1000);
    expect([where(), FakeAudio.last.play.mock.calls.length]).toEqual([null, 1]);
  });

  it('stops when the system pauses the sound', () => {
    player.playRound(owner, ROUND);
    FakeAudio.last.paused = true;
    FakeAudio.last.dispatchEvent(new Event('pause'));
    expect(where()).toBeNull();
  });

  it('says when the browser refuses the sound, and forgets it with the next click', async () => {
    player.playMember({}, ROUND[0], 1);
    FakeAudio.last.play.mockImplementationOnce(() => Promise.reject(new DOMException('', 'NotAllowedError')));
    player.playRound(owner, ROUND);
    await vi.advanceTimersByTimeAsync(0);
    expect(player.problem(owner)).toBe('The sound did not start. Click play again.');
    expect(player.problem({})).toBeNull();
    expect(where()).toBeNull();
    player.playRound(owner, ROUND);
    expect(player.problem(owner)).toBeNull();
  });

  it('says when a sound cannot be loaded, and ignores the late answer of a stopped one', async () => {
    player.playRound(owner, ROUND);
    FakeAudio.last.dispatchEvent(new Event('error'));
    expect(player.problem(owner)).toBe('The sound could not be loaded. Click play again.');
    FakeAudio.last.play.mockImplementationOnce(() => Promise.reject(new DOMException('', 'AbortError')));
    player.playRound(owner, ROUND);
    player.stop();
    await vi.advanceTimersByTimeAsync(0);
    expect(player.problem(owner)).toBeNull();
  });
});
