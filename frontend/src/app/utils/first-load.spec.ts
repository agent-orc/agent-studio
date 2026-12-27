import { TestBed } from '@angular/core/testing';
import { Observable, Subject, of, throwError } from 'rxjs';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ReadStatus, combineReads, firstLoad, settledBy, staleSince } from './first-load';

describe('ReadStatus', () => {
  it('starts not loaded, and keeps the time of the last answer through a later failure', () => {
    const readAgain = vi.fn();
    const read = new ReadStatus(readAgain);
    expect([read.state(), read.loadedAt()]).toEqual(['not-loaded', null]);
    read.succeed();
    const at = read.loadedAt();
    expect(read.state()).toBe('loaded');
    expect(at).not.toBeNull();
    read.fail();
    expect([read.state(), read.loadedAt()]).toEqual(['failed', at]);
    read.retry();
    expect(readAgain).toHaveBeenCalledOnce();
    expect(read.state()).toBe('failed');
  });

  it('shows loading again when a first failure is retried', () => {
    const read = new ReadStatus(() => undefined);
    read.fail();
    expect([read.state(), read.loadedAt()]).toEqual(['failed', null]);
    read.retry();
    expect(read.state()).toBe('not-loaded');
  });
});

describe('firstLoad', () => {
  afterEach(() => vi.useRealTimers());

  it('goes from not loaded to its value', () => {
    const answer = new Subject<number>();
    const read = TestBed.runInInjectionContext(() => firstLoad(answer));
    expect([read.state(), read.value()]).toEqual(['not-loaded', null]);
    answer.next(7);
    expect([read.state(), read.value()]).toEqual(['loaded', 7]);
  });

  it('fails without a value and reads again on retry', () => {
    let calls = 0;
    const source = new Observable<number>(subscriber => {
      calls++;
      if (calls === 1) subscriber.error(new Error('down'));
      else subscriber.next(3);
    });
    const read = TestBed.runInInjectionContext(() => firstLoad(source));
    expect([read.state(), read.value(), read.loadedAt()]).toEqual(['failed', null, null]);
    read.retry();
    expect([read.state(), read.value()]).toEqual(['loaded', 3]);
  });

  it('keeps polling after a failed round and keeps the earlier value meanwhile', () => {
    vi.useFakeTimers();
    let calls = 0;
    const source = new Observable<number>(subscriber => {
      calls++;
      if (calls === 2) subscriber.error(new Error('down'));
      else subscriber.next(calls);
    });
    const read = TestBed.runInInjectionContext(() => firstLoad(source, 1_000));
    vi.advanceTimersByTime(0);
    expect(read.value()).toBe(1);
    vi.advanceTimersByTime(1_000);
    expect([read.state(), read.value()]).toEqual(['failed', 1]);
    vi.advanceTimersByTime(1_000);
    expect([read.state(), read.value()]).toEqual(['loaded', 3]);
  });
});

describe('combined reads', () => {
  let first: ReadStatus;
  let second: ReadStatus;
  const againFirst = vi.fn();
  const againSecond = vi.fn();
  beforeEach(() => {
    vi.clearAllMocks();
    first = new ReadStatus(againFirst);
    second = new ReadStatus(againSecond);
  });

  it('combineReads needs every value and fails with the first missing one', () => {
    const read = combineReads(first, second);
    first.succeed();
    expect([read.state(), read.loadedAt()]).toEqual(['not-loaded', null]);
    second.fail();
    expect([read.state(), read.loadedAt()]).toEqual(['failed', null]);
    read.retry();
    expect(againFirst).not.toHaveBeenCalled();
    expect(againSecond).toHaveBeenCalledOnce();
    second.succeed();
    expect([read.state(), read.loadedAt()]).toEqual(['loaded', first.loadedAt()]);
  });

  it('staleSince names the oldest value shown after a failed refresh', () => {
    vi.useFakeTimers({ toFake: ['Date'], now: new Date('2026-12-15T05:41:00Z') });
    try {
      second.fail();
      expect(staleSince([first, second])).toBeNull();
      first.succeed();
      vi.setSystemTime(new Date('2026-12-15T05:42:00Z'));
      second.succeed();
      expect(staleSince([first, second])).toBeNull();
      second.fail();
      expect(staleSince([first, second])).toBe('2026-12-15T05:42:00.000Z');
      first.fail();
      expect(staleSince([first, second])).toBe('2026-12-15T05:41:00.000Z');
    } finally {
      vi.useRealTimers();
    }
  });

  it('settledBy waits for the scope, and a failed scope does not hide the figure', () => {
    const read = settledBy(first, second);
    first.succeed();
    expect([read.state(), read.loadedAt()]).toEqual(['not-loaded', null]);
    second.fail();
    expect([read.state(), read.loadedAt()]).toEqual(['loaded', first.loadedAt()]);
  });

  it('settledBy reports a failed figure at once and retries what failed', () => {
    const read = settledBy(first, second);
    first.fail();
    expect(read.state()).toBe('failed');
    read.retry();
    expect(againFirst).toHaveBeenCalledOnce();
    expect(againSecond).not.toHaveBeenCalled();
  });
});

it('firstLoad treats a synchronous answer and a synchronous failure alike', () => {
  const [ok, down] = TestBed.runInInjectionContext(() => [firstLoad(of(0)), firstLoad(throwError(() => new Error('down')))]);
  expect([ok.state(), ok.value()]).toEqual(['loaded', 0]);
  expect(down.state()).toBe('failed');
});
