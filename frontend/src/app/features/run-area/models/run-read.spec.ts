import { TestBed } from '@angular/core/testing';
import { Subject, defer, of, throwError } from 'rxjs';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { readValue, refreshingRead, staleSince, type RunRead } from './run-read';

describe('refreshingRead (AGT-5440)', () => {
  afterEach(() => vi.useRealTimers());

  it('keeps the identity of the last value and the time of the last success while refreshes fail', () => {
    vi.useFakeTimers({ toFake: ['Date'], now: new Date('2026-12-15T05:41:00Z') });
    const trigger = new Subject<void>();
    let answer: { id: number } | null = null;
    const read = TestBed.runInInjectionContext(() =>
      refreshingRead(trigger, defer(() => answer ? of(answer) : throwError(() => new Error('down')))));
    const at = (time: string, next: { id: number } | null): RunRead<{ id: number }> => {
      vi.setSystemTime(new Date(`2026-12-15T${time}:00Z`));
      answer = next;
      trigger.next();
      return read();
    };

    expect(read()).toEqual({ state: 'loading' });
    expect(at('05:40', null)).toEqual({ state: 'failed' });
    const first = { id: 1 };
    expect(at('05:41', first)).toEqual({ state: 'ok', value: first });
    expect(at('05:42', null)).toEqual({ state: 'ok', value: first, staleSince: '2026-12-15T05:41:00.000Z' });
    expect(at('05:43', null)).toEqual({ state: 'ok', value: first, staleSince: '2026-12-15T05:41:00.000Z' });
    expect(readValue(read())).toBe(first);
    expect(at('05:44', { id: 2 })).toEqual({ state: 'ok', value: { id: 2 } });
  });

  it('names the oldest stale read', () => {
    const ok = { state: 'ok', value: 1 } as const;
    expect(staleSince([ok, { state: 'loading' }, { state: 'failed' }])).toBeNull();
    expect(staleSince([ok, { ...ok, staleSince: '2026-12-15T05:42:00.000Z' }, { ...ok, staleSince: '2026-12-15T05:41:00.000Z' }]))
      .toBe('2026-12-15T05:41:00.000Z');
  });
});
