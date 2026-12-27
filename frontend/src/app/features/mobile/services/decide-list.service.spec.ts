import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import type { DecideGroup, DecideItem } from '../models/decide-item';
import { DecideListService } from './decide-list.service';
import { MobileBadgesService } from './mobile-badges.service';

const URL = '/api/operator/attention/brief';
const item = (id: string, group: DecideGroup, waitingSince = '2026-12-27T10:00:00Z'): DecideItem => ({
  occurrenceId: id, subjectKind: 'card', subjectKey: id, group, title: id, shortText: '', waitingSince,
});

describe('DecideListService', () => {
  let list: DecideListService;
  let http: HttpTestingController;
  let badge: () => number | undefined;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    list = TestBed.inject(DecideListService);
    http = TestBed.inject(HttpTestingController);
    const badges = TestBed.inject(MobileBadgesService);
    badge = () => badges.counts().decide;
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

  it('walks the cards only the Owner may accept on their own', async () => {
    const owner = (id: string): DecideItem => ({ ...item(id, 'accept'), ownerReason: { sentence: 'There is no proof.', selectable: true } });
    const [o1, a1, o2] = [owner('o1'), item('a1', 'accept'), owner('o2')];
    await load([o1, a1, o2]);
    list.startWalk(o1);
    expect(list.walk()).toEqual(['o1', 'o2']);
    list.startWalk(a1);
    expect(list.walk()).toEqual(['a1']);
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
});
