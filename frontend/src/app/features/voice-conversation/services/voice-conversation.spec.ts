import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { RoundPlayerService } from '../../round-player';
import { VoiceAudio, type VoiceAudioEvents } from './voice-audio';
import { VoiceConversation, type VoiceSubject } from './voice-conversation';
import { VoiceLookups } from './voice-lookups';

const SESSION = '/api/projects/Website/morning-round/voice-session';
const SUBJECT: VoiceSubject = { project: 'Website', memberId: 'TMI-4', pageTitle: 'Morning round, Jordan', pageText: () => 'The page.' };
const SETUP = { model: 'models/gemini-live-1' };

class FakeSocket {
  static readonly OPEN = 1;
  static last: FakeSocket;
  static opened = 0;
  readonly sent: Record<string, unknown>[] = [];
  readyState = 1;
  closedWith: number | null = null;
  binaryType = '';
  onopen: () => void = () => undefined;
  onmessage: (event: { data: string }) => void = () => undefined;
  onclose: () => void = () => undefined;

  constructor(readonly url: string) {
    FakeSocket.last = this;
    FakeSocket.opened++;
  }
  send(text: string): void { this.sent.push(JSON.parse(text)); }
  close(code: number): void { this.closedWith = code; }
  says(message: object): void { this.onmessage({ data: JSON.stringify(message) }); }
}

describe('VoiceConversation', () => {
  let http: HttpTestingController;
  let talk: VoiceConversation;
  let speech: (base64: string) => void;
  let events: VoiceAudioEvents;
  let refuse: string | Error | null;
  let playing: boolean;
  const line = { mute: vi.fn(), pause: vi.fn(), play: vi.fn(), clear: vi.fn(), close: vi.fn(), playing: () => playing };
  const flush = () => vi.advanceTimersByTimeAsync(0);

  async function live(): Promise<FakeSocket> {
    void talk.start(SUBJECT);
    await flush();
    http.expectOne(SESSION).flush({ token: 'auth_tokens/once', setup: SETUP, lookupModel: 'claude-sonnet-5-5' });
    await flush();
    FakeSocket.last.onopen();
    FakeSocket.last.says({ setupComplete: {} });
    TestBed.tick();
    return FakeSocket.last;
  }

  beforeEach(() => {
    vi.useFakeTimers();
    vi.stubGlobal('WebSocket', FakeSocket);
    vi.clearAllMocks();
    FakeSocket.opened = 0;
    refuse = null;
    playing = false;
    TestBed.configureTestingModule({ providers: [
      provideHttpClient(), provideHttpClientTesting(), VoiceConversation, VoiceLookups,
      { provide: VoiceAudio, useValue: { open: (send: typeof speech, on: VoiceAudioEvents) => {
        speech = send;
        events = on;
        return refuse ? Promise.reject(refuse instanceof Error ? refuse : new Error(refuse)) : Promise.resolve(line);
      } } },
    ] });
    http = TestBed.inject(HttpTestingController);
    talk = TestBed.inject(VoiceConversation);
  });
  afterEach(() => {
    TestBed.resetTestingModule();
    vi.unstubAllGlobals();
    vi.useRealTimers();
  });

  it('sends the setup first and speech only after Google accepted it', async () => {
    void talk.start(SUBJECT);
    await flush();
    const request = http.expectOne(SESSION);
    expect(request.request.body).toEqual({ instanceId: 'TMI-4', pageText: 'The page.' });
    request.flush({ token: 'auth_tokens/once', setup: SETUP });
    await flush();
    const socket = FakeSocket.last;
    expect(socket.url).toMatch(/^wss:\/\/generativelanguage\.googleapis\.com\/ws\/.*BidiGenerateContentConstrained\?access_token=auth_tokens%2Fonce$/);
    socket.onopen();
    speech('EARLY');
    expect(socket.sent).toEqual([{ setup: SETUP }]);
    expect(talk.phase()).toBe('connecting');
    socket.says({ setupComplete: {} });
    speech('AAA=');
    expect(talk.phase()).toBe('live');
    expect(socket.sent[1]).toEqual({ realtimeInput: { audio: { data: 'AAA=', mimeType: 'audio/pcm;rate=16000' } } });
  });

  it('never sounds together with the player: the later click wins', async () => {
    vi.stubGlobal('Audio', class extends EventTarget {
      play = () => Promise.resolve();
      pause = () => undefined;
    });
    const player = TestBed.inject(RoundPlayerService);
    const play = () => player.playMember(talk, {
      instanceId: 'TMI-4', roleId: 'quality-lead', voice: 'v', rate: 1, fixedParts: null, parts: [{ text: 'Four bugs.', seconds: 5, levels: [50], url: '/sound' }],
    }, 1);
    play();
    TestBed.tick();
    const socket = await live();
    expect(player.playing(talk), 'talking stops the report').toBe(false);
    expect(talk.phase()).toBe('live');
    play();
    TestBed.tick();
    expect(player.playing(talk)).toBe(true);
    expect(talk.phase()).toBe('idle');
    expect(talk.ending()).toBe('The conversation ended because a report is read aloud.');
    expect(socket.closedWith).toBe(1000);
    expect(line.close).toHaveBeenCalledOnce();
  });

  it('asks nobody for a token while the microphone is denied', async () => {
    refuse = 'The microphone is not allowed.';
    await talk.start(SUBJECT);
    expect(talk.problem()).toBe('The microphone is not allowed.');
    expect(talk.phase()).toBe('idle');
    expect(FakeSocket.opened).toBe(0);
    http.verify();
  });

  it('shows the reason the server gives and closes the microphone', async () => {
    void talk.start(SUBJECT);
    await flush();
    http.expectOne(SESSION).flush({ errorCode: 'voice-provider-failed', error: 'Google refused the conversation (HTTP 429).' }, { status: 502, statusText: 'Bad gateway' });
    await flush();
    expect(talk.problem()).toBe('Google refused the conversation (HTTP 429).');
    expect(line.close).toHaveBeenCalledOnce();
    expect(FakeSocket.opened).toBe(0);
  });

  it('writes both sides as one line each, plays the answer and drops it on an interruption', async () => {
    const socket = await live();
    socket.says({ serverContent: { inputTranscription: { text: 'How many ' } } });
    socket.says({ serverContent: { inputTranscription: { text: 'bugs?' } } });
    socket.says({ serverContent: { outputTranscription: { text: 'Four' }, modelTurn: { parts: [{ inlineData: { data: 'AAA=' } }] } } });
    socket.says({ serverContent: { outputTranscription: { text: ' bugs.' }, turnComplete: true } });
    socket.says({ serverContent: { outputTranscription: { text: 'And' } } });
    socket.says({ serverContent: { interrupted: true } });
    socket.says({ serverContent: { outputTranscription: { text: 'Yes.' } } });
    expect(talk.lines().map(row => [row.who, row.text])).toEqual([
      ['owner', 'How many bugs?'], ['member', 'Four bugs.'], ['member', 'And'], ['member', 'Yes.'],
    ]);
    expect(line.play).toHaveBeenCalledExactlyOnceWith('AAA=');
    expect(line.clear).toHaveBeenCalledOnce();
    talk.type('  Thank you  ');
    expect(talk.lines().at(-1)).toMatchObject({ who: 'owner', text: 'Thank you' });
    expect(socket.sent.at(-1)).toEqual({ realtimeInput: { text: 'Thank you' } });
  });

  it('keeps whole characters at the limits of a long lookup and transcript', async () => {
    const socket = await live();
    const prefix = 'a'.repeat(1999);
    const long = prefix + '🙂 more';
    socket.says({ serverContent: { inputTranscription: { text: long } } });
    socket.says({ toolCall: { functionCalls: [{ id: 'c1', name: 'look_up', args: { question: long } }] } });
    const lookup = http.expectOne(request => request.url.endsWith('/lookups'));
    lookup.flush({ error: 'Offline' }, { status: 503, statusText: 'Unavailable' });
    await flush();
    expect(lookup.request.body).toMatchObject({ question: prefix, recent: [{ text: prefix }] });
    expect(talk.lines()[0].text).toBe(long);
  });

  it('closes the microphone after silence even when a disconnected call still awaits a lookup', async () => {
    const first = await live();
    first.says({ toolCall: { functionCalls: [{ id: 'c1', name: 'look_up', args: { question: 'Is it ready?' } }] } });
    const lookup = http.expectOne(request => request.url.endsWith('/lookups'));
    await vi.advanceTimersByTimeAsync(91_000);
    expect(talk.phase(), 'a lookup in this conversation keeps it live').toBe('live');
    first.onclose();
    expect(line.close).toHaveBeenCalledOnce();
    const next = await live();
    await vi.advanceTimersByTimeAsync(91_000);
    expect(talk.ending()).toBe('The conversation ended after 90 seconds of silence.');
    expect(line.close).toHaveBeenCalledTimes(2);
    const restarted = await live();
    lookup.flush({ turnId: 'L1' });
    await flush();
    http.expectOne(request => request.url.endsWith('/L1/events')).flush({ status: 'completed', events: [
      { type: 'turn.finished', seq: 1, lookup: { spoken: 'Yes.', text: 'Ready.', sources: [], mark: 'proven' } },
    ] });
    await flush();
    expect(next.sent).toEqual([{ setup: SETUP }]);
    expect(restarted.sent).toEqual([{ setup: SETUP }]);
    expect(talk.lookups.all()[0].result?.spoken).toBe('Yes.');
  });

  it('gives only the spoken form of a lookup back, when nobody speaks', async () => {
    const socket = await live();
    socket.says({ serverContent: { inputTranscription: { text: 'Is it ready?' } } });
    socket.says({ toolCall: { functionCalls: [{ id: 'c1', name: 'look_up', args: { question: 'Is FIX-1 ready?' } }] } });
    const lookup = http.expectOne('/api/runner/project:Website/orchestrator-chat/lookups');
    expect(lookup.request.body).toMatchObject({
      question: 'Is FIX-1 ready?', recipient: { instanceId: 'TMI-4' }, place: { pageTitle: 'Morning round, Jordan', pageExcerpt: 'The page.' },
      recent: [{ role: 'user', text: 'Is it ready?' }],
    });
    lookup.flush({ turnId: 'L1' });
    await flush();
    const before = socket.sent.length;
    http.expectOne(request => request.url.endsWith('/L1/events')).flush({ status: 'completed', events: [
      { type: 'turn.finished', seq: 1, lookup: { spoken: 'It is ready.', text: 'FULL-ANSWER', sources: ['FIX-1'], mark: 'proven' } },
    ] });
    await flush();
    expect(socket.sent.slice(before)).toEqual([{ toolResponse: { functionResponses: [
      { id: 'c1', name: 'look_up', response: { result: 'It is ready.' }, scheduling: 'WHEN_IDLE' },
    ] } }]);
    expect(talk.lookups.all()[0].result?.text).toBe('FULL-ANSWER');
  });

  it('writes a note and refuses every other call', async () => {
    const socket = await live();
    socket.says({ toolCall: { functionCalls: [
      { id: 'n', name: 'note', args: { kind: 'follow-up', text: 'Ask Sam.' } }, { id: 'x', name: 'approve', args: { card: 'FIX-1' } },
    ] } });
    expect(talk.notes()).toMatchObject([{ kind: 'follow-up', text: 'Ask Sam.' }]);
    expect(socket.sent.slice(1)).toMatchObject([
      { toolResponse: { functionResponses: [{ id: 'n', scheduling: 'SILENT' }] } },
      { toolResponse: { functionResponses: [{ id: 'x', response: { error: 'This call is not possible.' } }] } },
    ]);
    http.verify();
  });

  it('ends after 90 seconds of silence, and speech starts them again', async () => {
    const socket = await live();
    await vi.advanceTimersByTimeAsync(80_000);
    socket.says({ serverContent: { inputTranscription: { text: 'Hello' } } });
    await vi.advanceTimersByTimeAsync(80_000);
    expect(talk.phase()).toBe('live');
    // An answer that still plays is no silence.
    playing = true;
    await vi.advanceTimersByTimeAsync(60_000);
    playing = false;
    await vi.advanceTimersByTimeAsync(88_000);
    expect(talk.phase()).toBe('live');
    await vi.advanceTimersByTimeAsync(3000);
    expect(talk.phase()).toBe('idle');
    expect(talk.ending()).toBe('The conversation ended after 90 seconds of silence.');
    expect(socket.closedWith).toBe(1000);
    expect(line.close).toHaveBeenCalledOnce();
    expect(talk.lines()).toHaveLength(1);
  });

  it('ends after ten minutes, even while somebody speaks', async () => {
    const socket = await live();
    for (let minute = 0; minute < 10; minute++) {
      expect(talk.phase()).toBe('live');
      socket.says({ serverContent: { inputTranscription: { text: 'word ' } } });
      await vi.advanceTimersByTimeAsync(60_000);
    }
    expect(talk.ending()).toBe('The conversation ended after ten minutes.');
  });

  it('gives up when Google does not answer, and tells a lost connection from a refused one', async () => {
    void talk.start(SUBJECT);
    TestBed.tick();
    await flush();
    http.expectOne(SESSION).flush({ token: 't', setup: SETUP });
    await vi.advanceTimersByTimeAsync(16_000);
    expect(talk.problem()).toBe('Google did not answer in time.');
    const socket = await live();
    socket.onclose();
    expect(talk.ending()).toBe('Google ended the conversation.');
  });

  it('keeps nothing of a member after the change to another one', async () => {
    const socket = await live();
    socket.says({ serverContent: { outputTranscription: { text: 'Hello' } } });
    socket.says({ toolCall: { functionCalls: [{ id: 'n', name: 'note', args: { kind: 'remark', text: 'A' } }] } });
    talk.reset();
    expect(socket.closedWith).toBe(1000);
    expect([talk.phase(), talk.lines(), talk.notes(), talk.ending()]).toEqual(['idle', [], [], '']);
    // A message that was already on its way changes nothing.
    socket.says({ serverContent: { outputTranscription: { text: 'late' } } });
    expect(talk.lines()).toEqual([]);
  });

  it('closes a microphone that opens after the person cancelled', async () => {
    const starting = talk.start(SUBJECT);
    talk.end();
    await starting;
    expect(line.close).toHaveBeenCalledOnce();
    http.verify();
  });

  it('sends the place of a phone page and shows a proposal only for a question of that page', async () => {
    void talk.start({ ...SUBJECT, place: 'question', pageTitle: 'When do we move?', questions: [{ id: 'q|1', title: 'When do we move?' }] });
    await flush();
    const request = http.expectOne(SESSION);
    expect(request.request.body).toEqual({ instanceId: 'TMI-4', pageText: 'The page.', place: 'question', pageTitle: 'When do we move?' });
    request.flush({ token: 't', setup: SETUP });
    await flush();
    const socket = FakeSocket.last;
    socket.says({ setupComplete: {} });
    const propose = (id: string, question: unknown, answer: string) =>
      socket.says({ toolCall: { functionCalls: [{ id, name: 'propose_answer', args: { question, answer } }] } });
    propose('a', 1, 'On Friday');
    propose('b', 1, 'On Monday');
    propose('c', 2, 'Yes');
    expect(talk.proposals()).toMatchObject([{ question: { id: 'q|1' }, answer: 'On Monday' }]);
    expect(socket.sent.slice(-3)).toMatchObject([
      { toolResponse: { functionResponses: [{ id: 'a', response: { result: 'The page shows the proposal. Nothing is decided.' } }] } },
      { toolResponse: { functionResponses: [{ id: 'b' }] } },
      { toolResponse: { functionResponses: [{ id: 'c', response: { error: 'This call is not possible.' } }] } },
    ]);
    http.verify();
  });

  it('knows when the member thinks and speaks', async () => {
    const socket = await live();
    socket.says({ serverContent: { inputTranscription: { text: 'Is it ready?' } } });
    expect(talk.thinking(), 'the person may still speak').toBe(false);
    await vi.advanceTimersByTimeAsync(2000);
    expect(talk.thinking()).toBe(true);
    playing = true;
    socket.says({ serverContent: { modelTurn: { parts: [{ inlineData: { data: 'AAA=' } }] } } });
    expect([talk.thinking(), talk.speaking()]).toEqual([false, true]);
    playing = false;
    events.played();
    expect(talk.speaking()).toBe(false);
  });

  it('tells a refused microphone from another failure, and a call from a lost microphone', async () => {
    refuse = new Error('Not allowed.', { cause: new DOMException('No.', 'NotAllowedError') });
    await talk.start(SUBJECT);
    expect(talk.denied()).toBe(true);
    refuse = 'No microphone was found.';
    await talk.start(SUBJECT);
    expect(talk.denied()).toBe(false);
    refuse = null;
    await live();
    events.interrupted(true);
    expect([talk.interrupted(), talk.phase()]).toEqual([true, 'live']);
    events.lost();
    expect(talk.problem()).toBe('The microphone was disconnected.');
  });

  it('sends no speech from a pause until the person goes on', async () => {
    const socket = await live();
    speech('AAA=');
    const before = socket.sent.length;
    talk.pause();
    speech('BBB=');
    expect(socket.sent.slice(before), 'only the end of the speech').toEqual([{ realtimeInput: { audioStreamEnd: true } }]);
    expect(line.pause).toHaveBeenCalledExactlyOnceWith(true);
    talk.resume();
    speech('CCC=');
    expect(line.pause).toHaveBeenLastCalledWith(false);
    expect(socket.sent.at(-1)).toMatchObject({ realtimeInput: { audio: { data: 'CCC=' } } });
  });

  it('stays paused when the microphone opens and Google accepts during the pause', async () => {
    void talk.start(SUBJECT);
    talk.pause();
    await flush();
    expect(line.pause).toHaveBeenCalledExactlyOnceWith(true);
    http.expectOne(SESSION).flush({ token: 't', setup: SETUP });
    await flush();
    FakeSocket.last.says({ setupComplete: {} });
    speech('AAA=');
    expect([talk.phase(), talk.paused(), FakeSocket.last.sent]).toEqual(['live', true, []]);
    talk.end();
    expect(talk.paused()).toBe(false);
  });

  it('ends a paused conversation after 90 seconds, although an answer waits', async () => {
    await live();
    playing = true;
    talk.pause();
    await vi.advanceTimersByTimeAsync(91_000);
    expect(talk.ending()).toBe('The conversation ended after 90 seconds of silence.');
  });

  it('holds the screen from the tap to every end', async () => {
    const release = vi.fn(() => Promise.resolve());
    const request = vi.fn(() => Promise.resolve(Object.assign(new EventTarget(), { release })));
    Object.defineProperty(navigator, 'wakeLock', { configurable: true, value: { request } });
    try {
      void talk.start(SUBJECT);
      expect(request, 'before the microphone and the token').toHaveBeenCalledExactlyOnceWith('screen');
      http.expectNone(SESSION);
      await flush();
      http.expectOne(SESSION).flush({ error: 'No.' }, { status: 502, statusText: 'Bad gateway' });
      await flush();
      expect(release).toHaveBeenCalledTimes(1);
      const socket = await live();
      socket.onclose();
      expect([request.mock.calls.length, release.mock.calls.length]).toEqual([2, 2]);
      await live();
      talk.reset();
      expect(release).toHaveBeenCalledTimes(3);
    } finally {
      Reflect.deleteProperty(navigator, 'wakeLock');
    }
  });
});

describe('VoiceConversation microphone setup', () => {
  afterEach(() => {
    TestBed.resetTestingModule();
    vi.unstubAllGlobals();
  });

  it('releases the microphone on cancel while the worklet is still loading', async () => {
    const stop = vi.fn();
    const close = vi.fn(() => Promise.resolve());
    let finish!: () => void;
    const loading = vi.fn(() => new Promise<void>(resolve => { finish = resolve; }));
    vi.stubGlobal('navigator', { mediaDevices: { getUserMedia: async () => ({ getTracks: () => [{ stop }] }) } });
    vi.stubGlobal('AudioContext', class {
      audioWorklet = { addModule: loading };
      state = 'running';
      close = () => {
        this.state = 'closed';
        return close();
      };
    });
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting(), VoiceConversation, VoiceLookups, VoiceAudio] });
    const conversation = TestBed.inject(VoiceConversation);
    const starting = conversation.start(SUBJECT);
    await Promise.resolve();
    expect(loading).toHaveBeenCalledOnce();
    conversation.end();
    const stopsAtCancel = stop.mock.calls.length;
    finish();
    await starting;
    expect(stopsAtCancel).toBe(1);
    expect(stop).toHaveBeenCalledOnce();
    expect(close).toHaveBeenCalledOnce();
    TestBed.inject(HttpTestingController).verify();
  });
});
