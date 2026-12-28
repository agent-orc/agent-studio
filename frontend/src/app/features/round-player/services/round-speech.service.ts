import { HttpClient } from '@angular/common/http';
import { Injectable, inject, signal, type Signal } from '@angular/core';
import { map, type Subscription } from 'rxjs';
import { clearVisibleInterval, setVisibleInterval, type VisibleIntervalHandle } from '../../../utils/visible-interval';
import { readSpeech, type RoundSpeech } from '../models/round-speech';

/** How often the server is asked while it prepares the sound. */
export const PREPARING_CHECK_MS = 10_000;

/** The spoken round of one project, or how its read stands. */
export type SpeechRead = 'loading' | 'failed' | RoundSpeech;

class ProjectSpeech {
  private readonly state = signal<SpeechRead>('loading');
  readonly read = this.state.asReadonly();
  users = 0;
  private request: Subscription | null = null;
  private timer: VisibleIntervalHandle | null = null;

  constructor(private readonly http: HttpClient, private readonly url: string) {}

  load(): void {
    if (this.request) return;
    if (this.state() === 'failed') this.state.set('loading');
    this.request = this.http.get<RoundSpeech>(this.url).pipe(map(readSpeech)).subscribe({
      next: speech => {
        this.request = null;
        this.state.set(speech);
        if (speech.state === 'preparing') this.timer ??= setVisibleInterval(() => this.load(), PREPARING_CHECK_MS);
        else this.stopChecks();
      },
      error: () => {
        this.request = null;
        // One failed check does not end the wait for the sound.
        if (!this.timer) this.state.set('failed');
      },
    });
    // An answer from a cache arrives before `subscribe` returns.
    if (this.request.closed) this.request = null;
  }

  close(): void {
    this.request?.unsubscribe();
    this.request = null;
    this.stopChecks();
  }

  private stopChecks(): void {
    clearVisibleInterval(this.timer);
    this.timer = null;
  }
}

/** Reads the spoken round once per project, however many players show it. */
@Injectable({ providedIn: 'root' })
export class RoundSpeechService {
  private readonly http = inject(HttpClient);
  private readonly projects = new Map<string, ProjectSpeech>();

  /** The spoken round of a project; `release` ends the read when nobody shows it any more. */
  open(project: string): { readonly read: Signal<SpeechRead>; release(): void } {
    let speech = this.projects.get(project);
    if (!speech) {
      speech = new ProjectSpeech(this.http, `/api/projects/${encodeURIComponent(project)}/morning-round/speech`);
      this.projects.set(project, speech);
      speech.load();
    }
    const shown = speech;
    shown.users++;
    return {
      read: shown.read,
      release: () => {
        if (--shown.users > 0) return;
        shown.close();
        this.projects.delete(project);
      },
    };
  }

  retry(project: string): void {
    this.projects.get(project)?.load();
  }
}
