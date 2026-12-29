import { DestroyRef, Injectable, computed, inject, signal } from '@angular/core';
import { episodeTitle, nextSpoken, speakerName, type EpisodeDetail } from '../models/listen';

/** The speed of the voice, remembered on this device. */
export const LISTEN_SPEED_KEY = 'atp.studio.listen.speed';
const SPEEDS: readonly number[] = [1, 1.25, 1.5, 2];
const BACK_SECONDS = 15;
const REFUSED = 'The sound did not start. Tap play again.';
const BROKEN = 'The sound could not be loaded. Tap play again.';
const MEDIA_ACTIONS = ['play', 'pause', 'seekbackward', 'nexttrack'] as const;

/** `question`: the chapter has ended with its question, and the episode waits for the person. */
type Phase = 'playing' | 'paused' | 'question';

interface Run {
  readonly detail: EpisodeDetail;
  readonly chapter: number;
  readonly phase: Phase;
}

function readSpeed(): number {
  try {
    const stored = Number(localStorage.getItem(LISTEN_SPEED_KEY));
    return SPEEDS.includes(stored) ? stored : 1;
  } catch { return 1; }
}

/**
 * Plays one episode while the person changes pages. The phone view provides it,
 * so the sound ends with the view. It starts only on a tap, also on the lock screen.
 */
@Injectable()
export class ListenPlayerService {
  private audio: HTMLAudioElement | null = null;
  private readonly run = signal<Run | null>(null);
  private readonly speedState = signal(readSpeed());
  private readonly problemState = signal<string | null>(null);
  /** Counts the chapters started, so a late answer of an earlier one is ignored. */
  private turn = 0;

  readonly speed = this.speedState.asReadonly();
  readonly problem = this.problemState.asReadonly();
  /** Seconds of the current chapter that were heard. */
  readonly position = signal(0);
  readonly phase = computed(() => this.run()?.phase ?? null);
  readonly current = computed(() => {
    const run = this.run();
    if (!run) return null;
    return { episode: run.detail.episode, index: run.chapter, chapter: run.detail.chapters[run.chapter],
      last: nextSpoken(run.detail.chapters, run.chapter + 1) === null };
  });

  constructor() {
    const stop = () => this.close();
    // The browser may keep a closed page in memory, with its sound.
    window.addEventListener('pagehide', stop);
    inject(DestroyRef).onDestroy(() => {
      window.removeEventListener('pagehide', stop);
      stop();
    });
  }

  /** Call it from a tap; browsers refuse sound without one. Without a chapter it starts with the first that has sound. */
  play(detail: EpisodeDetail, chapter = nextSpoken(detail.chapters, 0)): void {
    if (chapter === null || detail.chapters[chapter]?.soundUrl == null) return;
    this.start({ detail, chapter, phase: 'playing' });
  }

  /** Whether the bar shows this episode, or this chapter of it. */
  plays(id: string, chapter?: number): boolean {
    const current = this.current();
    return current?.episode.id === id && (chapter === undefined || current.index === chapter);
  }

  toggle(): void {
    if (this.phase() === 'playing') this.audio?.pause();
    else this.resume();
  }

  /** Fifteen seconds back, at most to the start of the chapter. At a question it is heard again from there. */
  back(): void {
    const audio = this.audio;
    if (!audio || !this.run()) return;
    audio.currentTime = Math.max(0, audio.currentTime - BACK_SECONDS);
    this.position.set(audio.currentTime);
    if (this.phase() === 'question') this.sound();
  }

  /** The next chapter with sound; after the last one the player closes. */
  next(): void {
    const run = this.run();
    if (!run) return;
    const chapter = nextSpoken(run.detail.chapters, run.chapter + 1);
    if (chapter === null) this.close();
    else this.start({ detail: run.detail, chapter, phase: 'playing' });
  }

  changeSpeed(): void {
    const speed = SPEEDS[(SPEEDS.indexOf(this.speed()) + 1) % SPEEDS.length];
    this.speedState.set(speed);
    try { localStorage.setItem(LISTEN_SPEED_KEY, String(speed)); } catch { /* Storage blocked: the speed holds until the page closes. */ }
    if (this.audio) this.audio.playbackRate = speed;
    this.describePosition();
  }

  close(): void {
    this.turn++;
    this.run.set(null);
    this.position.set(0);
    this.problemState.set(null);
    this.audio?.pause();
    this.audio?.removeAttribute('src');
    const session = navigator.mediaSession;
    if (!session) return;
    session.metadata = null;
    session.playbackState = 'none';
    for (const action of MEDIA_ACTIONS) session.setActionHandler(action, null);
  }

  /** Play on the lock screen: at a question it goes on without an answer, like "Later". */
  private resume(): void {
    if (this.phase() === 'question') this.next();
    else if (this.phase() === 'paused') this.sound();
  }

  private start(run: Run): void {
    const audio = this.audio ??= this.createAudio();
    this.run.set(run);
    this.position.set(0);
    audio.src = run.detail.chapters[run.chapter].soundUrl!;
    // Loading resets the speed to the default one.
    audio.defaultPlaybackRate = audio.playbackRate = this.speed();
    audio.preservesPitch = true;
    this.describe(run);
    this.sound();
  }

  private sound(): void {
    const audio = this.audio!;
    const turn = ++this.turn;
    this.problemState.set(null);
    this.enter('playing');
    // After an error only loading again helps; it keeps the address.
    if (audio.error) audio.load();
    audio.play().catch((error: unknown) => {
      // A pause or another chapter ends the start of this one; that is no problem.
      if (turn !== this.turn || (error instanceof DOMException && error.name === 'AbortError')) return;
      this.fail(error instanceof DOMException && error.name === 'NotAllowedError' ? REFUSED : BROKEN);
    });
  }

  private createAudio(): HTMLAudioElement {
    const audio = new Audio();
    audio.addEventListener('timeupdate', () => { if (this.run()) this.position.set(audio.currentTime); });
    audio.addEventListener('loadedmetadata', () => this.describePosition());
    audio.addEventListener('ended', () => {
      const chapter = this.current()?.chapter;
      if (!chapter) return;
      if (chapter.occurrenceId) this.enter('question');
      else this.next();
    });
    audio.addEventListener('error', () => { if (this.phase() === 'playing') this.fail(BROKEN); });
    // Also a call or a headphone that is unplugged pauses the sound.
    audio.addEventListener('pause', () => { if (audio.paused && !audio.ended && this.phase() === 'playing') this.enter('paused'); });
    audio.addEventListener('play', () => { if (this.phase() === 'paused') this.enter('playing'); });
    return audio;
  }

  private fail(text: string): void {
    this.enter('paused');
    this.problemState.set(text);
  }

  private enter(phase: Phase): void {
    this.run.update(run => run && { ...run, phase });
    if (navigator.mediaSession && this.run()) navigator.mediaSession.playbackState = phase === 'playing' ? 'playing' : 'paused';
  }

  /** What the lock screen shows, and its buttons. */
  private describe(run: Run): void {
    const session = navigator.mediaSession;
    if (!session) return;
    const chapter = run.detail.chapters[run.chapter];
    const portrait = new URL(`assets/portraits/${encodeURIComponent(chapter.speaker.role)}.svg`, document.baseURI).href;
    session.metadata = new MediaMetadata({
      title: chapter.title, artist: speakerName(chapter.speaker), album: episodeTitle(run.detail.episode),
      artwork: [{ src: portrait, type: 'image/svg+xml', sizes: 'any' }],
    });
    session.setActionHandler('play', () => this.resume());
    session.setActionHandler('pause', () => this.audio?.pause());
    session.setActionHandler('seekbackward', () => this.back());
    session.setActionHandler('nexttrack', () => this.next());
  }

  private describePosition(): void {
    const audio = this.audio;
    if (!audio || !this.run() || !navigator.mediaSession?.setPositionState || !Number.isFinite(audio.duration)) return;
    navigator.mediaSession.setPositionState({ duration: audio.duration, playbackRate: audio.playbackRate, position: Math.min(audio.currentTime, audio.duration) });
  }
}
