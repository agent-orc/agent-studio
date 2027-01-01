import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { DecideListService, DecideQuestionService, type DecideItem, type DecideQuestion } from '../../decide';
import { DecideQuestionComponent } from '../pages/decide/decide-question/decide-question';
import { DecideOutboxService } from './decide-outbox.service';
import { FakeDeviceCopy } from './device-copy.fake';
import { DeviceCopyStore } from './device-copy.store';
import { MobileUpdateService } from './mobile-update.service';

const URL = '/api/operator/attention/brief';
const item: DecideItem = {
  occurrenceId: 'q1', subjectKind: 'record', subjectKey: 'hire', group: 'questions', title: 'Hire?', shortText: '', waitingSince: '2026-12-27T10:00:00Z',
};
const question = { item, kind: 'hire', title: 'Hire?', options: [] } as unknown as DecideQuestion;
const reply = { optionIds: ['approve'], instruction: '' };

describe('DecideOutboxService', () => {
  let copy: FakeDeviceCopy;
  beforeEach(() => { copy = new FakeDeviceCopy(); });
  afterEach(() => { vi.restoreAllMocks(); TestBed.resetTestingModule(); });

  /** Starts the app; the copy stays when the module is reset, as on a device. */
  function start() {
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ providers: [
      provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), { provide: DeviceCopyStore, useValue: copy },
    ] });
    const http = TestBed.inject(HttpTestingController);
    const list = TestBed.inject(DecideListService);
    const load = async (items: DecideItem[], unread = 0) => {
      const read = list.load();
      http.expectOne(URL).flush({ items, unread });
      await read;
      TestBed.tick();
    };
    return { http, list, load, outbox: TestBed.inject(DecideOutboxService), questions: TestBed.inject(DecideQuestionService) };
  }

  it('keeps an answer that was not sent across a restart and repeats it with the same key', async () => {
    const first = start();
    await first.load([item]);
    const send = vi.spyOn(first.questions, 'send').mockResolvedValue({ kind: 'failed', message: 'There is no connection.' });
    await first.outbox.send(question, reply);
    expect(first.outbox.find('q1')).toMatchObject({ message: 'There is no connection.', repeatable: true });
    expect(first.list.items()).toHaveLength(1);
    const key = send.mock.calls[0][2];

    const second = start();
    await vi.waitFor(() => expect(second.outbox.unsent()).toHaveLength(1));
    const again = vi.spyOn(second.questions, 'send').mockResolvedValue({ kind: 'sent' });
    await second.outbox.retry(second.outbox.unsent()[0]);
    expect(again).toHaveBeenCalledExactlyOnceWith(question, reply, key);
    expect(second.outbox.unsent()).toEqual([]);
    await vi.waitFor(() => expect(copy.entries.get('unsent')?.value).toEqual([]));
  });

  it('stores the answer before it is sent, so an app that closes meanwhile still shows it', async () => {
    const first = start();
    vi.spyOn(first.questions, 'send').mockReturnValue(new Promise(() => undefined));
    void first.outbox.send(question, reply);
    await vi.waitFor(() => expect(copy.entries.get('unsent')?.value).toHaveLength(1));
    expect(first.outbox.unsent(), 'on its way, not failed').toEqual([]);
    const second = start();
    await vi.waitFor(() => expect(second.outbox.unsent()[0]?.message).toBe('The app closed before your answer was confirmed.'));
  });

  it('drops an answer once the complete list of the server does not have the question any more', async () => {
    await copy.write('unsent', [{ question, reply, key: 'k', message: 'x', repeatable: true }]);
    await copy.write('attention', { items: [], unread: 0 });
    const { outbox, list, http, load } = start();
    const offline = list.load();
    http.expectOne(URL).error(new ProgressEvent('error'), { status: 0 });
    await offline;
    TestBed.tick();
    expect(outbox.unsent(), 'the copy decides nothing').toHaveLength(1);
    await load([], 1);
    expect(outbox.unsent(), 'documents are unread').toHaveLength(1);
    await load([]);
    expect(outbox.unsent()).toEqual([]);
  });

  it('keeps a changed answer of a document that the list does not have any more', async () => {
    await copy.write('unsent', [{ question: { ...question, again: true }, reply, key: 'k', message: 'x', repeatable: true }]);
    const { outbox, load } = start();
    await load([]);
    await vi.waitFor(() => expect(outbox.unsent()).toHaveLength(1));
    TestBed.tick();
    expect(outbox.unsent()).toHaveLength(1);
  });

  it('does not restore a draft when the same question starts waiting again without a revision', () => {
    const { outbox } = start();
    const draft = { selected: ['approve'], words: 'Yes, but later.', comment: null };
    outbox.keepDraft(question, draft);
    expect(outbox.draftOf({ ...question, item: { ...item, waitingSince: '2026-12-29T10:00:00Z' } })).toBeNull();
  });

  it('removes a failed answer when the detail confirms another person answered despite a stale list', async () => {
    const { outbox, questions, load } = start();
    await load([item]);
    vi.spyOn(questions, 'send').mockResolvedValue({ kind: 'failed', message: 'Connection lost.' });
    await outbox.send(question, reply);
    expect(outbox.find(item.occurrenceId)?.repeatable).toBe(true);
    vi.spyOn(questions, 'load').mockResolvedValue(null);
    const fixture = TestBed.createComponent(DecideQuestionComponent);
    fixture.componentRef.setInput('occurrenceId', item.occurrenceId);
    fixture.detectChanges();
    await fixture.whenStable();
    expect(questions.load).toHaveBeenCalledWith(item);
    expect(outbox.find(item.occurrenceId)).toBeNull();
  });

  it('keeps an entered answer until the question changes', () => {
    const { outbox } = start();
    const draft = { selected: ['approve'], words: 'Yes, but later.', comment: null };
    const read = (revision: string) => ({ ...question, detail: { revision } }) as unknown as DecideQuestion;
    outbox.keepDraft(read('r1'), draft);
    expect(outbox.draftOf(read('r1'))).toBe(draft);
    expect(outbox.draftOf(read('r2'))).toBeNull();
    outbox.forgetDraft(read('r1'));
    expect(outbox.draftOf(read('r1'))).toBeNull();
  });

  it('holds the offer of a new version while an answer is on its way', async () => {
    const { outbox, questions } = start();
    const release = vi.fn();
    vi.spyOn(TestBed.inject(MobileUpdateService), 'holdForAnswer').mockReturnValue(release);
    vi.spyOn(questions, 'send').mockImplementation(async () => {
      expect(release).not.toHaveBeenCalled();
      return { kind: 'changed' };
    });
    await outbox.send(question, reply);
    expect(release).toHaveBeenCalledOnce();
    expect(outbox.unsent()[0]).toMatchObject({ repeatable: false });
  });
});
