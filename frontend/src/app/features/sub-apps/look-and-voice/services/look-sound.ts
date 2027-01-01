import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { DestroyRef, Injectable, computed, inject, signal } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { firstValueFrom } from 'rxjs';
import { playerHost, type SpeechMember } from '../../../round-player';
import type { LookMember } from '../models/look-draft';
import { LookService } from './look.service';

/** `GET /api/workspace/speech`: whether a key is stored, and the money for this month. */
interface SpeechBudget {
  readonly keyStored: boolean;
  readonly monthlyLimitUsd: number;
  readonly usedUsd: number;
}

/** `POST /api/workspace/speech/sample`. */
interface VoiceSample {
  readonly url: string;
  readonly seconds: number;
  readonly text: string;
}

/** Why no voice can be heard; the choice itself never needs a sound. */
export type Silence = 'off' | 'no-key' | 'limit';

/**
 * The sound of the card "Voice and length": the text of today when it is spoken with the chosen voice, else a sample.
 * A sample costs money, so Studio asks for one only after a click and once per voice.
 */
@Injectable()
export class LookSound {
  private readonly http = inject(HttpClient);
  private readonly look = inject(LookService);
  /** The project of the round; null for the team of a workspace, which has none. */
  readonly project = computed(() => {
    const team = this.look.team();
    return team && team.id !== team.workspaceId ? team.name : null;
  });
  private readonly host = playerHost(this, () => this.project());
  private readonly budget = rxResource({ stream: () => this.http.get<SpeechBudget>('/api/workspace/speech') });
  private readonly samples = new Map<string, Promise<VoiceSample>>();
  /** Counts the clicks, so that the late answer to an earlier one stays silent. */
  private clicks = 0;
  private readonly refused = signal<Silence | null>(null);
  private readonly failure = signal<string | null>(null);

  /** The spoken round of today while all of its sound is there. */
  readonly round = this.host.ready;
  readonly preparing = computed(() => {
    const read = this.host.read();
    return typeof read === 'object' && read.state === 'preparing';
  });
  readonly seconds = this.host.player.seconds;
  readonly speaker = this.host.speaker;
  readonly playing = this.host.playing;
  readonly playingVoice = computed(() => this.playing() ? this.speaker()?.member.voice ?? null : null);
  /** The voice whose sample is on its way. */
  readonly loading = signal<string | null>(null);
  readonly problem = computed(() => this.failure() ?? this.host.problem());

  readonly silence = computed<Silence | null>(() => {
    const read = this.host.read();
    const state = typeof read === 'object' ? read.state : null;
    const budget = this.budget.hasValue() ? this.budget.value() : null;
    const refused = this.refused();
    if (state === 'off') return 'off';
    if (state === 'no-key' || refused === 'no-key' || budget?.keyStored === false) return 'no-key';
    if (state === 'limit' || refused === 'limit' || budget && budget.usedUsd >= budget.monthlyLimitUsd) return 'limit';
    return null;
  });
  /** Nothing can be played, or it is not known yet. A failed read lets the click try. */
  readonly muted = computed(() => this.silence() !== null || this.budget.isLoading() || this.project() !== null && this.host.read() === 'loading');

  constructor() {
    inject(DestroyRef).onDestroy(() => this.clicks++);
  }

  stop(): void {
    this.clicks++;
    this.loading.set(null);
    this.failure.set(null);
    this.host.player.release(this);
  }

  /** The text of today, as long as asked. */
  play(member: SpeechMember, parts: number): void {
    this.stop();
    this.host.player.playMember(this, member, parts);
  }

  /** The sample sentence in a voice; a second click ends it, also while it is on its way. */
  async sample(member: LookMember, voice: string): Promise<void> {
    const again = this.loading() === voice || this.playingVoice() === voice;
    this.stop();
    if (again || this.muted()) return;
    const click = this.clicks;
    let request = this.samples.get(voice);
    if (!request) {
      request = this.requestSample(voice);
      this.samples.set(voice, request);
    }
    this.loading.set(voice);
    let sample: VoiceSample;
    try {
      sample = await request;
    } catch (error) {
      if (click === this.clicks) this.refuse(error);
      return;
    } finally {
      if (click === this.clicks) this.loading.set(null);
    }
    if (click !== this.clicks) return;
    const { rate } = this.look.draft()!.members[member.id].speech;
    this.host.player.playMember(this, {
      instanceId: member.id, roleId: member.roleId, voice, rate, fixedParts: null,
      parts: [{ text: sample.text, seconds: sample.seconds, levels: [], url: sample.url }],
    }, 1);
  }

  private async requestSample(voice: string): Promise<VoiceSample> {
    try {
      const sample = await firstValueFrom(this.http.post<VoiceSample>('/api/workspace/speech/sample', { voice }));
      if (typeof sample?.url !== 'string') throw new Error('The answer holds no sound.');
      return sample;
    } catch (error) {
      this.samples.delete(voice);
      throw error;
    }
  }

  setRate(rate: number): void {
    this.host.player.setRate(this, rate);
  }

  /** A saved voice changes the spoken round; the server prepares the sound when it is asked. */
  readAgain(): void {
    if (this.project() !== null) this.host.retry();
  }

  private refuse(error: unknown): void {
    const code = error instanceof HttpErrorResponse ? (error.error as { errorCode?: unknown } | null)?.errorCode : null;
    if (code === 'no-key' || code === 'limit') this.refused.set(code);
    else this.failure.set('There is no sound for this voice now. Try again in a minute.');
  }
}
