import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import type { EpisodeChapter, EpisodeDetail } from '../models/listen';
import { LISTEN_SPEED_KEY, ListenPlayerService } from './listen-player.service';

/** The media element of the browser, without sound. */
class FakeAudio extends EventTarget {
  static last: FakeAudio;
  src = '';
  currentTime = 0;
  duration = 23;
  playbackRate = 1;
  defaultPlaybackRate = 1;
  preservesPitch = false;
  paused = true;
  ended = false;
  error: unknown = null;
  refuse: DOMException | null = null;
  readonly load = vi.fn(() => { this.error = null; });
  constructor() { super(); FakeAudio.last = this; }
  play(): Promise<void> {
    if (this.refuse) return Promise.reject(this.refuse);
    this.paused = this.ended = false;
    this.dispatchEvent(new Event('play'));
    return Promise.resolve();
  }
  pause(): void {
    if (this.paused) return;
    this.paused = true;
    this.dispatchEvent(new Event('pause'));
  }
  removeAttribute(): void { this.src = ''; }
  /** The chapter was heard to its end; the browser pauses first. */
  end(): void {
    this.paused = this.ended = true;
    this.dispatchEvent(new Event('pause'));
    this.dispatchEvent(new Event('ended'));
  }
}

const chapter = (title: string, soundUrl: string | null, occurrenceId: string | null = null): EpisodeChapter => ({
  kind: 'news', title, speaker: { role: 'chief-of-staff', name: 'Noa' }, text: title, seconds: 23, soundUrl, occurrenceId });
const DETAIL: EpisodeDetail = {
  episode: { id: '2026-12-28-update', kind: 'update', date: '2026-12-28', writtenAt: '', seconds: 92, questions: 1, chapters: [], speakers: [], sound: 'ready' },
  chapters: [chapter('One', '/one'), chapter('Only text', null), chapter('Question', '/question', 'card|1'), chapter('Last', '/last')],
};

describe('ListenPlayerService', () => {
  let player: ListenPlayerService;
  let session: { metadata: { title: string; artist: string } | null; playbackState: string; handlers: Record<string, (() => void) | null>; setActionHandler: unknown };
  const title = () => player.current()?.chapter.title ?? null;

  beforeEach(() => {
    localStorage.removeItem(LISTEN_SPEED_KEY);
    vi.stubGlobal('Audio', FakeAudio);
    vi.stubGlobal('MediaMetadata', class { constructor(value: object) { Object.assign(this, value); } });
    session = { metadata: null, playbackState: 'none', handlers: {}, setActionHandler: (action: string, handler: (() => void) | null) => { session.handlers[action] = handler; } };
    Object.defineProperty(navigator, 'mediaSession', { configurable: true, value: session });
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), ListenPlayerService] });
    player = TestBed.inject(ListenPlayerService);
  });

  afterEach(() => {
    TestBed.resetTestingModule();
    vi.unstubAllGlobals();
    Reflect.deleteProperty(navigator, 'mediaSession');
    localStorage.removeItem(LISTEN_SPEED_KEY);
  });

  it('plays the chapters with sound, waits at the question, and closes after the last one', () => {
    player.play(DETAIL);
    expect([title(), player.phase(), FakeAudio.last.src]).toEqual(['One', 'playing', '/one']);
    FakeAudio.last.end();
    expect([title(), player.phase()]).toEqual(['Question', 'playing']);
    FakeAudio.last.end();
    expect([title(), player.phase(), FakeAudio.last.paused]).toEqual(['Question', 'question', true]);
    player.next();
    expect([title(), player.current()!.last]).toEqual(['Last', true]);
    FakeAudio.last.end();
    expect(player.current()).toBeNull();
  });

  it('starts nothing for an episode without sound', () => {
    player.play({ ...DETAIL, chapters: [chapter('Only text', null)] });
    player.play(DETAIL, 1);
    expect(player.current()).toBeNull();
  });

  it('pauses, goes on, and steps 15 seconds back at most to the start', () => {
    player.play(DETAIL);
    FakeAudio.last.currentTime = 20;
    player.toggle();
    expect(player.phase()).toBe('paused');
    player.back();
    expect([player.position(), player.phase()]).toEqual([5, 'paused']);
    player.back();
    expect(player.position()).toBe(0);
    player.toggle();
    expect(player.phase()).toBe('playing');
  });

  it('keeps the speed for the next chapter and the next start', () => {
    player.play(DETAIL);
    player.changeSpeed();
    expect([player.speed(), FakeAudio.last.playbackRate, localStorage.getItem(LISTEN_SPEED_KEY)]).toEqual([1.25, 1.25, '1.25']);
    player.next();
    expect(FakeAudio.last.defaultPlaybackRate).toBe(1.25);
    for (let step = 0; step < 3; step++) player.changeSpeed();
    expect(player.speed()).toBe(1);
  });

  it('is controlled from the lock screen, and gives it back when it closes', () => {
    player.play(DETAIL);
    expect(session.metadata).toMatchObject({ title: 'One', artist: 'Noa' });
    session.handlers['pause']!();
    expect([player.phase(), session.playbackState]).toEqual(['paused', 'paused']);
    session.handlers['play']!();
    expect(player.phase()).toBe('playing');
    session.handlers['nexttrack']!();
    expect(title()).toBe('Question');
    player.close();
    expect([session.metadata, session.playbackState, session.handlers['play']]).toEqual([null, 'none', null]);
  });

  it('says so when the browser refuses the sound or cannot load it', async () => {
    player.play(DETAIL);
    player.toggle();
    FakeAudio.last.refuse = new DOMException('', 'NotAllowedError');
    player.toggle();
    await Promise.resolve();
    expect([player.phase(), player.problem()]).toEqual(['paused', 'The sound did not start. Tap play again.']);
    FakeAudio.last.refuse = null;
    player.toggle();
    expect(player.problem()).toBeNull();
    FakeAudio.last.error = {};
    FakeAudio.last.dispatchEvent(new Event('error'));
    expect(player.problem()).toContain('could not be loaded');
    player.toggle();
    expect(FakeAudio.last.load).toHaveBeenCalledOnce();
  });

  it('ends with the phone view', () => {
    player.play(DETAIL);
    TestBed.resetTestingModule();
    expect(FakeAudio.last.paused).toBe(true);
  });
});
