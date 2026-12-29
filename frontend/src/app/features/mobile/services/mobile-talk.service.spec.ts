import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ChatComposerHandoffService } from '../../../services/chat-composer-handoff.service';
import { VoiceConversation } from '../../voice-conversation';
import type { TalkTopic } from '../models/talk-topic';
import { ListenPlayerService } from './listen-player.service';
import { MobileRouteService } from './mobile-route.service';
import { MobileTalkService } from './mobile-talk.service';

const TOPIC: TalkTopic = {
  person: { id: 'prs_rowan', name: 'Rowan', role: 'chief-of-staff', handle: '@rowan', project: 'Web Site' }, place: 'today', title: 'Today', text: 'All runs.',
};
const SETTING = '/api/projects/Web%20Site/voice-conversation';
const AWAY = 'The conversation ended because the screen was locked or another app was open.';

describe('MobileTalkService (AGT-5595)', () => {
  let visibility: DocumentVisibilityState;
  const page = signal<string>('today');
  const phase = signal<'idle' | 'live'>('idle');
  const interrupted = signal(false);
  const ending = signal('');
  const voice = {
    phase, interrupted, ending, problem: signal(''),
    pause: vi.fn(), resume: vi.fn(),
    start: vi.fn(() => phase.set('live')), reset: vi.fn(() => { phase.set('idle'); ending.set(''); }),
    end: vi.fn((reason: string) => { if (phase() !== 'idle') { phase.set('idle'); ending.set(reason); } }),
  };
  const route = { page, open: vi.fn((next: string) => page.set(next)), openStudio: vi.fn() };
  const podcast = { close: vi.fn() };
  let talk: MobileTalkService;
  const show = (state: DocumentVisibilityState) => {
    visibility = state;
    document.dispatchEvent(new Event('visibilitychange'));
    TestBed.tick();
  };
  const start = () => {
    talk.start(TOPIC);
    TestBed.tick();
  };

  beforeEach(() => {
    vi.useFakeTimers();
    vi.clearAllMocks();
    visibility = 'visible';
    vi.spyOn(document, 'visibilityState', 'get').mockImplementation(() => visibility);
    page.set('today');
    phase.set('idle');
    interrupted.set(false);
    TestBed.configureTestingModule({ providers: [
      provideHttpClient(), provideHttpClientTesting(), MobileTalkService,
      { provide: VoiceConversation, useValue: voice }, { provide: MobileRouteService, useValue: route },
      { provide: ListenPlayerService, useValue: podcast },
    ] });
    talk = TestBed.inject(MobileTalkService);
    TestBed.tick();
  });
  afterEach(() => {
    TestBed.resetTestingModule();
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  it('starts inside the tap with the page as context, and ends when the page closes', () => {
    talk.start(TOPIC);
    expect(voice.start).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({ project: 'Web Site', memberId: 'prs_rowan', place: 'today', pageTitle: 'Today' }));
    expect(podcast.close, 'the microphone must not hear the podcast').toHaveBeenCalledOnce();
    TestBed.tick();
    expect([page(), phase(), talk.topic()?.title]).toEqual(['talk', 'live', 'Today']);
    page.set('team');
    TestBed.tick();
    expect([phase(), talk.topic()]).toEqual(['idle', null]);
  });

  it('stops the speech in the moment the page is hidden, and does not start it again by itself', () => {
    start();
    visibility = 'hidden';
    document.dispatchEvent(new Event('visibilitychange'));
    expect(voice.pause, 'before any timer').toHaveBeenCalledOnce();
    vi.advanceTimersByTime(3000);
    show('visible');
    vi.advanceTimersByTime(10_000);
    expect([phase(), voice.resume.mock.calls.length]).toEqual(['live', 0]);
  });

  it('stays open after a short look away and ends after a long one', () => {
    start();
    show('hidden');
    vi.advanceTimersByTime(3000);
    show('visible');
    vi.advanceTimersByTime(10_000);
    expect(phase()).toBe('live');
    show('hidden');
    vi.advanceTimersByTime(5000);
    expect([phase(), talk.ending()]).toEqual(['idle', AWAY]);
  });

  it('names the locked screen when the timers stood still and the connection broke first', () => {
    start();
    show('hidden');
    vi.setSystemTime(Date.now() + 60_000);
    voice.end('Google ended the conversation.');
    show('visible');
    expect(talk.ending()).toBe(AWAY);
    talk.talk();
    expect(talk.ending(), 'a new conversation has its own end').not.toBe(AWAY);
  });

  it('ends for a call, but not for a moment without the microphone or on a hidden page', () => {
    start();
    interrupted.set(true);
    TestBed.tick();
    vi.advanceTimersByTime(1000);
    interrupted.set(false);
    TestBed.tick();
    vi.advanceTimersByTime(5000);
    expect(phase()).toBe('live');
    show('hidden');
    interrupted.set(true);
    TestBed.tick();
    vi.advanceTimersByTime(3000);
    expect(phase()).toBe('live');
    show('visible');
    vi.advanceTimersByTime(2000);
    expect(talk.ending()).toBe('The conversation ended because a call or another app took the microphone.');
  });

  for (const [name, answer, way] of [
    ['on', { enabled: true, keyStored: true, canEdit: true }, 'talk'], ['off', { enabled: false, keyStored: true, canEdit: true }, 'write'],
    ['without a key', { enabled: true, keyStored: false, canEdit: true }, 'write'], ['of another person', { enabled: true, keyStored: true, canEdit: false }, 'write'],
    ['of an older server', [], 'write'],
  ] as const) {
    it(`offers "${way}" while the setting is ${name}`, async () => {
      const http = TestBed.inject(HttpTestingController);
      expect(talk.way('Web Site')).toBeNull();
      const reading = talk.check('Web Site');
      void talk.check('Web Site');
      http.expectOne(SETTING).flush(answer);
      await reading;
      expect(talk.way('Web Site')).toBe(way);
    });
  }

  it('offers writing after a failed read and asks again next time', async () => {
    const http = TestBed.inject(HttpTestingController);
    const reading = talk.check('Web Site');
    http.expectOne(SETTING).flush('', { status: 503, statusText: 'Down' });
    await reading;
    expect(talk.way('Web Site')).toBe('write');
    void talk.check('Web Site');
    http.expectOne(SETTING);
    talk.write(TOPIC.person);
    expect(TestBed.inject(ChatComposerHandoffService).take()).toBe('@rowan ');
    expect(route.openStudio).toHaveBeenCalledWith('#/projects/web-site');
  });
});
