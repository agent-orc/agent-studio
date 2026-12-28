import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import type { DecideAnswer, DecideGroup, DecideItem } from '../models/decide-item';
import { DECIDE_LIST_HOST, type DecideListHost } from './decide-list-host';
import { DecideListService } from './decide-list.service';

const URL = '/api/operator/attention/brief';
const item = (id: string, group: DecideGroup, waitingSince = '2026-12-27T10:00:00Z'): DecideItem => ({
  occurrenceId: id, subjectKind: 'card', subjectKey: id, group, title: id, shortText: '', waitingSince,
});

/** A host in memory; `e2e/mobile/mobile-offline.spec.ts` covers the copy of the phone view. */
class FakeHost implements DecideListHost {
  stored: { at: number; value: DecideAnswer } | null = null;
  count: number | undefined;
  returned = () => undefined as void;

  readCopy = () => Promise.resolve(this.stored);
  writeCopy = (value: DecideAnswer, at: number) => { this.stored = structuredClone({ at, value }); return Promise.resolve(); };
  removeCopy = () => { this.stored = null; return Promise.resolve(); };
  replace = (update: () => void) => update();
  onReturn = (read: () => void) => { this.returned = read; };
  showCount = (count: number) => { this.count = count; };
}

describe('DecideListService', () => {
  let list: DecideListService;
  let host: FakeHost;
  let http: HttpTestingController;
  const badge = () => host.count;

  beforeEach(() => {
    host = new FakeHost();
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
      { provide: DECIDE_LIST_HOST, useValue: host }] });
    list = TestBed.inject(DecideListService);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => TestBed.resetTestingModule());

  async function load(items: DecideItem[]): Promise<void> {
    const read = list.load();
    http.expectOne(URL).flush({ items, unread: 0 });
    await read;
  }

  it('counts questions and stuck cards on the tab, not finished work', async () => {
    await load([item('q1', 'questions'), item('a1', 'accept'), item('a2', 'accept'), item('s1', 'stuck')]);
    expect(badge()).toBe(2);
    expect(list.of('accept')).toHaveLength(2);
  });

  it('hides an answered item until the server drops it, and shows a new wait of the same card', async () => {
    const q1 = item('q1', 'questions');
    await load([q1, item('q2', 'questions')]);
    list.hide(q1);
    expect(badge()).toBe(1);
    await load([q1, item('q2', 'questions')]);
    expect(list.items().map(entry => entry.occurrenceId)).toEqual(['q2']);
    await load([item('q1', 'questions', '2026-12-27T11:00:00Z')]);
    expect(list.items().map(entry => entry.occurrenceId)).toEqual(['q1']);
  });

  it('walks to the next item that still waits', async () => {
    const [q1, q2, q3] = ['q1', 'q2', 'q3'].map(id => item(id, 'questions'));
    await load([q1, q2, q3]);
    list.startWalk(q1);
    list.hide(q2);
    expect(list.after('q1')).toBe('q3');
    expect(list.after('q3')).toBeNull();
    expect(list.walk()).toHaveLength(3);
  });

  it('walks in the order of the list, the most held cards first', async () => {
    const held = (id: string, heldCards: number): DecideItem => ({ ...item(id, 'questions'), heldCards });
    await load([item('q1', 'questions', '2026-12-20T10:00:00Z'), held('q2', 1), held('q3', 4)]);
    list.startWalk(list.find('q2')!);
    expect(list.walk()).toEqual(['q3', 'q2', 'q1']);
    expect(list.after('q2')).toBe('q1');
  });

  it('starts a round over five, goes on where it stopped, and ends it', async () => {
    const all = Array.from({ length: 7 }, (_, index) => item(`q${index + 1}`, 'questions', `2026-12-2${index + 1}T10:00:00Z`));
    await load(all);
    expect(list.round()).toBeNull();
    expect(list.startRound()).toBe('q1');
    expect(list.walk()).toEqual(['q1', 'q2', 'q3', 'q4', 'q5']);
    expect(list.inRound()).toBe(true);
    list.hide(all[0]);
    list.passRound('q3');
    expect(list.round()).toEqual({ size: 5, left: 4, next: 'q3' });
    // Another walk in between does not touch the round.
    list.startWalk(all[6]);
    expect(list.inRound()).toBe(false);
    list.passRound('q7');
    list.endRound();
    expect(list.startRound()).toBe('q3');
    expect(list.inRound()).toBe(true);
    // The questions before the last one were left for later.
    all.slice(2, 5).forEach(row => list.hide(row));
    expect(list.round()).toEqual({ size: 5, left: 1, next: 'q2' });
    list.endRound();
    expect(list.round()).toBeNull();
    expect(list.startRound()).toBe('q2');
    expect(list.walk()).toEqual(['q2', 'q6', 'q7']);
  });

  it('shares one running read and keeps the list when a later read fails', async () => {
    const reads = [list.load(), list.load()];
    http.expectOne(URL).flush({ items: [item('q1', 'questions')], unread: 0 });
    await Promise.all(reads);
    const read = list.load();
    http.expectOne(URL).flush(null, { status: 500, statusText: 'Server error' });
    await read;
    expect(list.state()).toBe('ready');
    expect(list.items()).toHaveLength(1);
  });

  it('reports an error for a failed first read or an answer of another shape', async () => {
    const read = list.load();
    http.expectOne(URL).flush([]);
    await read;
    expect(list.state()).toBe('error');
    expect(badge()).toBeUndefined();
  });

  it('shows the copy of this device first, with its time, and replaces it by the answer', async () => {
    await host.writeCopy({ items: [item('old', 'questions')], unread: 0 }, 1000);
    const read = list.load();
    await vi.waitFor(() => expect(list.items().map(entry => entry.occurrenceId)).toEqual(['old']));
    expect(list.pageState()).toEqual({ at: 1000, fromCopy: true, failed: false });
    expect(badge()).toBe(1);
    http.expectOne(URL).flush({ items: [item('new', 'questions')], unread: 0 });
    await read;
    expect(list.items().map(entry => entry.occurrenceId)).toEqual(['new']);
    expect(list.pageState()).toMatchObject({ fromCopy: false, failed: false });
    expect(host.stored?.value).toMatchObject({ items: [{ occurrenceId: 'new' }] });
  });

  it('keeps the copy without a connection, and an answered question out of it', async () => {
    const q1 = item('q1', 'questions');
    await host.writeCopy({ items: [q1, item('q2', 'questions')], unread: 0 }, 1000);
    const read = list.load();
    http.expectOne(URL).error(new ProgressEvent('error'), { status: 0 });
    await read;
    expect(list.state()).toBe('ready');
    expect(list.pageState()).toEqual({ at: 1000, fromCopy: true, failed: true });
    list.hide(q1);
    list.settle();
    expect(host.stored).toMatchObject({ at: 1000, value: { items: [{ occurrenceId: 'q2' }] } });
  });

  it('forgets the list when the person may not read it any more', async () => {
    await host.writeCopy({ items: [item('q1', 'questions')], unread: 0 }, 1000);
    const read = list.load();
    http.expectOne(URL).flush(null, { status: 403, statusText: 'Forbidden' });
    await read;
    expect(list.items()).toEqual([]);
    expect(host.stored).toBeNull();
  });

  it('reads again when the connection came back, and needs no host', async () => {
    await load([item('q1', 'questions')]);
    host.returned();
    http.expectOne(URL).flush({ items: [], unread: 0 });
    await vi.waitFor(() => expect(list.items()).toEqual([]));
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    list = TestBed.inject(DecideListService);
    http = TestBed.inject(HttpTestingController);
    await load([item('q2', 'questions')]);
    expect(list.pageState()).toMatchObject({ fromCopy: false, failed: false });
    expect(list.items()).toHaveLength(1);
  });

  it('keeps the recent answers out of every count and in the copy', async () => {
    const answers = [{ id: 'a', project: 'PROJ-1', projectName: 'Alpha', title: 'When?', answer: 'Monday', answeredAt: '2026-12-27T10:00:00Z', step: 'live' }];
    const read = list.load();
    http.expectOne(URL).flush({ items: [item('q1', 'questions')], unread: 0, answers });
    await read;
    expect(list.recentAnswers()).toEqual(answers);
    expect([list.items().length, badge()]).toEqual([1, 1]);
    expect(host.stored!.value.answers).toEqual(answers);
  });
});
