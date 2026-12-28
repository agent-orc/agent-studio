import { HttpClient } from '@angular/common/http';
import { DestroyRef, Injectable, computed, effect, inject, signal, untracked } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { RoundPlayerService } from '../../../round-player';
import {
  VOICE_SERVICE, readMessage, setupMessage, speechMessage, toolAnswer, typedMessage, type ToolCall,
} from '../models/voice-wire';
import { VoiceAudio, type VoiceAudioLine } from './voice-audio';
import { VoiceLookups, refusalOf } from './voice-lookups';

const SILENCE_MS = 90_000;
const LONGEST_MS = 10 * 60_000;
const CONNECT_MS = 15_000;
/** Limits of a lookup request. */
const MAX_TEXT = 2000;
const MAX_EXCERPT = 4000;
const MAX_RECENT = 8;

export interface VoiceLine {
  readonly key: number;
  readonly who: 'owner' | 'member';
  readonly text: string;
}

export interface VoiceNote {
  readonly key: number;
  readonly kind: string;
  readonly text: string;
}

/** The person the Owner talks with and the page they talk about. */
export interface VoiceSubject {
  readonly project: string;
  readonly memberId: string;
  readonly pageTitle: string;
  /** The text of the page at the moment of the call. */
  readonly pageText: () => string;
}

/** The answer of `POST /api/projects/{project}/morning-round/voice-session`. */
interface VoiceSession {
  readonly token: string;
  readonly setup: object;
  readonly lookupModel?: string | null;
}

/**
 * One conversation with a member. Speech goes from this browser to Google and back; the page holds a token that
 * works once, never the key. The model can look something up and write a note. Nothing here starts or changes work.
 */
@Injectable()
export class VoiceConversation {
  private readonly http = inject(HttpClient);
  private readonly audio = inject(VoiceAudio);
  private readonly player = inject(RoundPlayerService);
  readonly lookups = inject(VoiceLookups);

  readonly phase = signal<'idle' | 'connecting' | 'live'>('idle');
  /** Why the last conversation ended, when a limit or Google ended it. */
  readonly ending = signal('');
  readonly problem = signal('');
  readonly muted = signal(false);
  readonly lines = signal<readonly VoiceLine[]>([]);
  readonly notes = signal<readonly VoiceNote[]>([]);
  readonly now = signal(Date.now());
  private readonly startedAt = signal(0);
  readonly elapsedMs = computed(() => Math.max(0, this.now() - this.startedAt()));

  /** Counts up with every start and end, so a late answer of an earlier conversation is recognised. */
  private run = 0;
  private lastKey = 0;
  private lastSign = 0;
  private subject: VoiceSubject | null = null;
  private socket: WebSocket | null = null;
  private line: VoiceAudioLine | null = null;
  /** The lines that still grow, one per speaker. */
  private readonly open = new Map<VoiceLine['who'], number>();

  constructor() {
    const busy = computed(() => this.phase() !== 'idle' || this.lookups.running());
    effect(onCleanup => {
      if (!busy()) return;
      const timer = setInterval(() => this.tick(), 1000);
      onCleanup(() => clearInterval(timer));
    });
    // Studio has one sound at a time, and the microphone must not hear a report.
    const reportPlays = computed(() => this.player.speaker()?.ended === false);
    effect(() => {
      if (reportPlays()) untracked(() => this.end('The conversation ended because a report is read aloud.'));
    });
    inject(DestroyRef).onDestroy(() => this.end());
  }

  async start(subject: VoiceSubject): Promise<void> {
    if (this.phase() !== 'idle') return;
    this.player.stop();
    const run = ++this.run;
    this.subject = subject;
    this.ending.set('');
    this.problem.set('');
    this.muted.set(false);
    this.mark();
    this.startedAt.set(this.now());
    this.phase.set('connecting');
    try {
      const line = await this.audio.open(speech => this.speak(run, speech), () => this.end('', 'The microphone was disconnected.'));
      if (run !== this.run) return line.close();
      this.line = line;
      // The wait for the person's permission does not count.
      this.startedAt.set(Date.now());
      const session = await firstValueFrom(this.http.post<VoiceSession>(
        `/api/projects/${encodeURIComponent(subject.project)}/morning-round/voice-session`,
        { instanceId: subject.memberId, pageText: subject.pageText() }));
      if (run === this.run) this.connect(run, session);
    } catch (failure) {
      if (run !== this.run) return;
      const fallback = failure instanceof Error && !this.line ? failure.message : 'The conversation could not be started.';
      this.end('', refusalOf(failure, fallback));
    }
  }

  /** Ends the conversation. Transcript, notes and lookups stay on the page. */
  end(ending = '', problem = ''): void {
    if (this.phase() === 'idle') return;
    this.run++;
    this.socket?.close(1000);
    this.line?.close();
    this.socket = null;
    this.line = null;
    this.open.clear();
    this.ending.set(ending);
    this.problem.set(problem);
    this.phase.set('idle');
  }

  /** Another member or project: nothing of the conversation before stays. */
  reset(): void {
    this.end();
    this.ending.set('');
    this.problem.set('');
    this.lines.set([]);
    this.notes.set([]);
    this.lookups.clear();
  }

  toggleMute(): void {
    this.muted.update(muted => !muted);
    this.line?.mute(this.muted());
  }

  type(text: string): void {
    if (this.phase() !== 'live' || !text.trim()) return;
    this.mark();
    this.open.clear();
    this.lines.update(lines => [...lines, { key: ++this.lastKey, who: 'owner', text: text.trim() }]);
    this.socket?.send(typedMessage(text.trim()));
  }

  private connect(run: number, session: VoiceSession): void {
    const socket = new WebSocket(`${VOICE_SERVICE}?access_token=${encodeURIComponent(session.token)}`);
    this.socket = socket;
    socket.binaryType = 'arraybuffer';
    socket.onopen = () => socket.send(setupMessage(session.setup));
    socket.onmessage = event => {
      if (run === this.run) this.receive(run, event.data as string | ArrayBuffer, session.lookupModel ?? null);
    };
    socket.onclose = () => {
      if (run !== this.run) return;
      if (this.phase() === 'live') this.end('Google ended the conversation.');
      else this.end('', 'The connection to Google failed.');
    };
  }

  private receive(run: number, data: string | ArrayBuffer, model: string | null): void {
    const event = readMessage(data);
    if (!event) return;
    if (event.ready) {
      this.mark();
      this.startedAt.set(this.now());
      this.phase.set('live');
    }
    // An interruption comes first: the parts behind it belong to the next answer.
    if (event.interrupted) {
      this.line?.clear();
      this.open.delete('member');
    }
    if (event.heard) this.write('owner', event.heard);
    if (event.said) this.write('member', event.said);
    for (const speech of event.speech) this.line?.play(speech);
    if (event.heard || event.said || event.speech.length) this.mark();
    if (event.turnComplete) this.open.clear();
    for (const call of event.calls) void this.answer(run, call, model);
  }

  private async answer(run: number, call: ToolCall, model: string | null): Promise<void> {
    const text = (name: string) => String(call.args[name] ?? '').trim().slice(0, MAX_TEXT);
    if (call.name === 'note' && text('text')) {
      this.notes.update(notes => [...notes, { key: ++this.lastKey, kind: text('kind') || 'remark', text: text('text') }]);
      this.socket?.send(toolAnswer(call, { result: 'Written into the list.' }, 'SILENT'));
      return;
    }
    if (call.name !== 'look_up' || !text('question')) {
      this.socket?.send(toolAnswer(call, { error: 'This call is not possible.' }, 'SILENT'));
      return;
    }
    const subject = this.subject!;
    const lookup = await this.lookups.run(subject.project, {
      question: text('question'),
      recipient: { instanceId: subject.memberId },
      place: { pageRef: window.location.hash.slice(0, 500), pageTitle: subject.pageTitle.slice(0, 300), pageExcerpt: subject.pageText().slice(0, MAX_EXCERPT) },
      recent: this.lines().slice(-MAX_RECENT)
        .map(line => ({ role: line.who === 'owner' ? 'user' as const : 'orchestrator' as const, text: line.text.trim().slice(0, MAX_TEXT) }))
        .filter(line => line.text),
    }, model);
    if (run !== this.run || !lookup) return;
    this.mark();
    // Only the sentence for the voice goes to Google; text and sources stay on the page.
    if (lookup.result) this.socket?.send(toolAnswer(call, { result: lookup.result.spoken }, 'WHEN_IDLE'));
    else if (lookup.state === 'stopped') this.socket?.send(toolAnswer(call, { error: 'The Owner stopped the lookup.' }, 'SILENT'));
    else this.socket?.send(toolAnswer(call, { error: 'The lookup failed. There is no result.' }, 'WHEN_IDLE'));
  }

  private speak(run: number, speech: string): void {
    // Google takes speech only after it has accepted the setup.
    if (run === this.run && this.phase() === 'live' && this.socket?.readyState === WebSocket.OPEN) this.socket.send(speechMessage(speech));
  }

  /** Adds words to the line a speaker is on, or starts one. */
  private write(who: VoiceLine['who'], text: string): void {
    const key = this.open.get(who);
    if (key !== undefined) {
      this.lines.update(lines => lines.map(line => line.key === key ? { ...line, text: line.text + text } : line));
      return;
    }
    this.open.set(who, ++this.lastKey);
    this.lines.update(lines => [...lines, { key: this.lastKey, who, text }]);
  }

  private mark(): void {
    this.now.set(Date.now());
    this.lastSign = this.now();
  }

  private tick(): void {
    this.now.set(Date.now());
    if (this.phase() === 'connecting') {
      // Before that the browser asks the person for the microphone, which may take a while.
      if (this.line && this.elapsedMs() >= CONNECT_MS) this.end('', 'Google did not answer in time.');
      return;
    }
    if (this.phase() !== 'live') return;
    if (this.lookups.running() || this.line?.playing()) this.lastSign = this.now();
    if (this.elapsedMs() >= LONGEST_MS) this.end('The conversation ended after ten minutes.');
    else if (this.now() - this.lastSign >= SILENCE_MS) this.end('The conversation ended after 90 seconds of silence.');
  }
}
