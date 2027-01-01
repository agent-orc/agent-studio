import { DestroyRef, Injectable, computed, inject, signal } from '@angular/core';
import { MEMBER_PAUSE, PART_PAUSE, fitRound, memberSeconds, partRange, partSeconds, planSeconds } from '../models/round-fit';
import type { SpeechMember, SpeechPart } from '../models/round-speech';

/** The time the person has for the round, remembered on this device. */
export const ROUND_TIME_KEY = 'atp.studio.round-player.seconds';
const DEFAULT_SECONDS = 75;
const REFUSED = 'The sound did not start. Click play again.';
const BROKEN = 'The sound could not be loaded. Click play again.';

/** One round, or one member, from the click on play until stop. */
interface Run {
  /** The player on the page that started it. */
  readonly owner: object;
  readonly fitsToTime: boolean;
  readonly members: readonly SpeechMember[];
  /** Number of parts per member. */
  readonly plan: readonly number[];
  readonly member: number;
  readonly part: number;
  /** The person chose the length of the current member; the slider leaves it alone. */
  readonly held: boolean;
  readonly phase: 'pause' | 'speaking' | 'ended';
}

/** The plan with another number of parts for the current member. */
function planned(run: Run, parts: number): number[] {
  return run.plan.map((count, index) => index === run.member ? parts : count);
}

function readSeconds(): number {
  try {
    const stored = Number(localStorage.getItem(ROUND_TIME_KEY));
    return stored > 0 ? stored : DEFAULT_SECONDS;
  } catch { return DEFAULT_SECONDS; }
}

/** Holds the one sound of the page, so that a second player always replaces the first. */
@Injectable({ providedIn: 'root' })
export class RoundPlayerService {
  private audio: HTMLAudioElement | null = null;
  private pause: ReturnType<typeof setTimeout> | undefined;
  private frame = 0;
  /** Counts the parts started, so that a late answer of an earlier one is ignored. */
  private turn = 0;
  private readonly run = signal<Run | null>(null);
  private readonly failure = signal<{ readonly owner: object; readonly text: string } | null>(null);
  private readonly chosenSeconds = signal(readSeconds());

  readonly seconds = this.chosenSeconds.asReadonly();
  /** How much of the current part is spoken, from 0 to 1. */
  private readonly place = signal(0);

  /** Who speaks, or spoke last when the round has ended. */
  readonly speaker = computed(() => {
    const run = this.run();
    if (!run) return null;
    const member = run.members[run.member];
    return {
      member, part: run.part, place: this.place(), speaking: run.phase === 'speaking', ended: run.phase === 'ended',
      canShorten: run.phase !== 'ended' && run.part + 1 < run.plan[run.member],
      canExtend: run.plan[run.member] < member.parts.length,
    };
  });

  /** Seconds spoken and seconds planned of the current run. */
  readonly clock = computed(() => {
    const run = this.run();
    if (!run) return null;
    const total = planSeconds(run.members, run.plan);
    if (run.phase === 'ended') return { elapsed: total, total };
    const before = run.members.slice(0, run.member).reduce((sum, member, index) => sum + memberSeconds(member, run.plan[index]) + MEMBER_PAUSE, 0);
    return { elapsed: before + this.spoken(run), total };
  });

  /** Progress from 0 to 1 per member instance; empty while nothing plays. */
  readonly progress = computed<ReadonlyMap<string, number>>(() => {
    const run = this.run();
    return new Map(run?.members.map((member, index) => [member.instanceId,
      index < run.member || run.phase === 'ended' ? 1
        : index > run.member ? 0 : Math.min(1, this.spoken(run) / memberSeconds(member, run.plan[index]))]));
  });

  constructor() {
    const stop = () => this.stop();
    // The browser may keep a closed page in memory, with its sound.
    window.addEventListener('pagehide', stop);
    inject(DestroyRef).onDestroy(() => {
      window.removeEventListener('pagehide', stop);
      stop();
    });
  }

  /** True from the click on play until the end, also in the pauses. */
  playing(owner: object): boolean {
    return this.owns(owner) && this.run()?.phase !== 'ended';
  }

  owns(owner: object): boolean {
    return this.run()?.owner === owner;
  }

  problem(owner: object): string | null {
    const failure = this.failure();
    return failure?.owner === owner ? failure.text : null;
  }

  /** Call it from a click; browsers refuse sound without one. Whatever played before stops. */
  playRound(owner: object, members: readonly SpeechMember[]): void {
    this.start(owner, members, fitRound(members, this.seconds()), true);
  }

  playMember(owner: object, member: SpeechMember, parts: number): void {
    this.start(owner, [member], [parts], false);
  }

  /** Another speed for what plays, from the next word on. */
  setRate(owner: object, rate: number): void {
    const run = this.run();
    if (!run || run.owner !== owner || !this.audio) return;
    this.run.set({ ...run, members: run.members.map(member => ({ ...member, rate })) });
    this.audio.defaultPlaybackRate = this.audio.playbackRate = rate;
  }

  stop(): void {
    this.halt();
    this.run.set(null);
    this.place.set(0);
  }

  /** The player leaves the page. */
  release(owner: object): void {
    if (this.owns(owner)) this.stop();
    if (this.failure()?.owner === owner) this.failure.set(null);
  }

  /** Goes on with the next member; after the last one the round ends. */
  next(): void {
    const run = this.run();
    if (!run || run.phase === 'ended') return;
    // The plan keeps what was heard of the member.
    const plan = planned(run, run.part + 1);
    if (run.member + 1 < run.members.length) this.speak({ ...run, plan, member: run.member + 1, part: 0, held: false }, 0);
    else this.end({ ...run, plan });
  }

  shorter(): void {
    const run = this.run();
    if (run && this.speaker()?.canShorten) this.run.set({ ...run, plan: planned(run, run.part + 1), held: true });
  }

  /** Adds one part to the current member; after the end it is spoken at once. */
  more(): void {
    const run = this.run();
    if (!run || !this.speaker()?.canExtend) return;
    const longer = { ...run, plan: planned(run, run.plan[run.member] + 1), held: true };
    if (run.phase === 'ended') this.speak({ ...longer, part: run.part + 1 }, 0);
    else this.run.set(longer);
  }

  /** Remembers the time, and fits what is still to come of a playing round. */
  setSeconds(seconds: number): void {
    this.chosenSeconds.set(seconds);
    try { localStorage.setItem(ROUND_TIME_KEY, String(seconds)); } catch { /* Storage blocked: the time holds until the page closes. */ }
    const run = this.run();
    if (!run?.fitsToTime || run.phase === 'ended') return;
    const plan = fitRound(run.members, seconds, run.members.map((member, index) => {
      const range = partRange(member);
      if (index > run.member) return range;
      const count = run.plan[index];
      const settled = index < run.member || run.held || member.fixedParts !== null;
      return settled ? { min: count, max: count } : { min: run.part + 1, max: range.max };
    }));
    this.run.set({ ...run, plan });
  }

  /** Seconds the current member has spoken. */
  private spoken(run: Run): number {
    const member = run.members[run.member];
    return memberSeconds(member, run.part) + (run.part ? PART_PAUSE : 0) + this.place() * partSeconds(member, run.part);
  }

  private start(owner: object, members: readonly SpeechMember[], plan: readonly number[], fitsToTime: boolean): void {
    this.failure.set(null);
    this.speak({ owner, fitsToTime, members, plan, member: 0, part: 0, held: false, phase: 'pause' }, 0);
  }

  /** Loads the part of `run` and starts it after the silence before it. */
  private speak(run: Run, silence: number): void {
    this.halt();
    this.place.set(0);
    this.run.set({ ...run, phase: 'pause' });
    const member = run.members[run.member];
    const audio = this.audio ??= this.createAudio();
    audio.src = member.parts[run.part].url;
    // Loading resets the speed to the default one.
    audio.defaultPlaybackRate = audio.playbackRate = member.rate;
    audio.preservesPitch = true;
    if (silence) this.pause = setTimeout(() => this.sound(audio), silence * 1000);
    else this.sound(audio);
  }

  private sound(audio: HTMLAudioElement): void {
    const turn = this.turn;
    this.run.update(run => run && { ...run, phase: 'speaking' });
    audio.play().catch((error: unknown) => {
      if (turn === this.turn) this.fail(error instanceof DOMException && error.name === 'NotAllowedError' ? REFUSED : BROKEN);
    });
    this.follow(audio);
  }

  /** Follows the sound once per frame while it plays. */
  private follow(audio: HTMLAudioElement): void {
    this.frame = requestAnimationFrame(() => {
      const part = this.currentPart();
      if (!part) return;
      const length = Number.isFinite(audio.duration) && audio.duration > 0 ? audio.duration : part.seconds;
      this.place.set(length > 0 ? Math.min(1, audio.currentTime / length) : 0);
      this.follow(audio);
    });
  }

  private currentPart(): SpeechPart | null {
    const run = this.run();
    return run && run.members[run.member].parts[run.part];
  }

  private createAudio(): HTMLAudioElement {
    const audio = new Audio();
    audio.addEventListener('ended', () => this.advance());
    audio.addEventListener('error', () => { if (this.run()?.phase === 'speaking') this.fail(BROKEN); });
    // A media key or the system paused the sound; the page must not show it as playing.
    audio.addEventListener('pause', () => {
      if (audio.paused && !audio.ended && this.run()?.phase === 'speaking') this.stop();
    });
    return audio;
  }

  private advance(): void {
    const run = this.run();
    if (run?.phase !== 'speaking') return;
    if (run.part + 1 < run.plan[run.member]) this.speak({ ...run, part: run.part + 1 }, PART_PAUSE);
    else if (run.member + 1 < run.members.length) this.speak({ ...run, member: run.member + 1, part: 0, held: false }, MEMBER_PAUSE);
    else this.end(run);
  }

  private end(run: Run): void {
    this.halt();
    this.place.set(1);
    this.run.set({ ...run, phase: 'ended' });
  }

  private fail(text: string): void {
    const owner = this.run()?.owner;
    this.stop();
    if (owner) this.failure.set({ owner, text });
  }

  private halt(): void {
    this.turn++;
    clearTimeout(this.pause);
    cancelAnimationFrame(this.frame);
    this.audio?.pause();
  }
}
