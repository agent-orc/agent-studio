import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { FakeDeviceCopy } from '../../../services/device-copy.fake';
import { DeviceCopyStore } from '../../../services/device-copy.store';
import { TodayVisitService } from './today-visit.service';

const START = Date.parse('2026-12-27T09:00:00Z');
const MINUTE = 60_000;

describe('TodayVisitService', () => {
  let copy: FakeDeviceCopy;
  beforeEach(() => {
    vi.useFakeTimers({ now: START });
    copy = new FakeDeviceCopy();
  });
  afterEach(() => {
    TestBed.resetTestingModule();
    vi.useRealTimers();
  });

  /** As after a new start of the app. */
  async function start(): Promise<TodayVisitService> {
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), { provide: DeviceCopyStore, useValue: copy }] });
    const visit = TestBed.inject(TodayVisitService);
    await visit.open();
    return visit;
  }

  it('has nothing to compare with at the first visit, also after a reload', async () => {
    const first = await start();
    expect(first.before()).toBeNull();
    first.note('team', { steps: { 'p/g': 1 } });
    vi.setSystemTime(START + 5 * MINUTE);
    expect((await start()).before()).toBeNull();
  });

  it('compares a later visit with what the last one saw, and keeps that during the visit', async () => {
    const day = { at: START, date: '2026-12-27', finished: 6 };
    const first = await start();
    first.note('now', { day });
    first.note('team', { steps: { 'p/g': 1 } });
    vi.setSystemTime(START + 90 * MINUTE);
    const second = await start();
    expect(second.before()).toEqual({ at: START, read: { now: START, team: START }, day, steps: { 'p/g': 1 } });
    second.note('team', { steps: { 'p/g': 2 } });
    vi.setSystemTime(START + 95 * MINUTE);
    expect((await start()).before()?.steps).toEqual({ 'p/g': 1 });
    // The page stayed open and comes back to the screen much later.
    const third = await start();
    vi.setSystemTime(START + 200 * MINUTE);
    await third.open();
    expect(third.before()).toMatchObject({ at: START + 90 * MINUTE, read: { now: START, team: START + 90 * MINUTE }, day, steps: { 'p/g': 2 } });
  });
});
