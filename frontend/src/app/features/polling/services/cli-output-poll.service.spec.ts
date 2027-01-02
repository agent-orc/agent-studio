import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { Subject, of, throwError } from 'rxjs';
import type { CliExecution, CliOutputDelta, CliOutputLine } from '../../../models/task.model';
import { TaskService } from '../../../services/task.service';
import { TaskSectionAccessService } from '../../../services/task-section-access.service';
import { CliOutputPollService } from './cli-output-poll.service';

const lines = (from: number, to: number): CliOutputLine[] =>
  Array.from({ length: to - from }, (_, i) => ({
    timestamp: '2026-12-28T09:00:00Z', stream: 'stdout', text: `line ${from + i}`,
  }));

/** AGT-5642: each poll asks only for the lines after the last one. */
describe('CliOutputPollService position', () => {
  let service: CliOutputPollService;
  let http: HttpTestingController;

  /** Runs the next poll, answers it and returns the position it asked with. */
  const poll = (answer: CliOutputDelta | CliOutputLine[]): string | null => {
    vi.advanceTimersByTime(5000);
    const request = http.expectOne((r) => r.url === '/api/tasks/AGT-1/output');
    request.flush(answer);
    return request.request.params.get('position');
  };

  beforeEach(() => {
    vi.useFakeTimers();
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        CliOutputPollService,
        { provide: TaskSectionAccessService, useValue: { canRead: () => true } },
      ],
    });
    service = TestBed.inject(CliOutputPollService);
    http = TestBed.inject(HttpTestingController);
    service.setJob({ id: 'AGT-1', watchPath: '/work' });
  });

  afterEach(() => {
    http.verify();
    TestBed.resetTestingModule();
    vi.useRealTimers();
  });

  it('builds the same list from appended answers as from one whole answer', () => {
    service.beginRun(new Date());
    expect(poll({ startOver: true, position: 'p1', lines: lines(0, 1500) })).toBe('start');
    expect(poll({ startOver: false, position: 'p2', lines: lines(1500, 1501) })).toBe('p1');
    expect(poll({ startOver: false, position: 'p3', lines: lines(1501, 2700) })).toBe('p2');
    const appended = service.output();

    expect(poll({ startOver: true, position: 'p4', lines: lines(0, 2700) })).toBe('p3');
    expect(appended).toEqual(service.output());
    expect(appended.at(-1)?.text).toBe('line 2699');
  });

  it('changes nothing on an empty answer', () => {
    service.beginRun(new Date());
    poll({ startOver: true, position: 'p1', lines: lines(0, 3) });
    const before = service.output();

    poll({ startOver: false, position: 'p1', lines: [] });

    expect(service.output()).toBe(before);
  });

  it('replaces the list when the server says to start over', () => {
    service.beginRun(new Date());
    poll({ startOver: true, position: 'p1', lines: lines(0, 3) });
    poll({ startOver: true, position: 'q1', lines: lines(7, 9) });

    expect(service.output()).toEqual(lines(7, 9));
  });

  it('continues after the output the page loaded first', () => {
    service.beginContinuation(new Date());
    service.hydrateOutput({ startOver: true, position: 'p1', lines: lines(0, 2) });

    expect(poll({ startOver: false, position: 'p2', lines: lines(2, 3) })).toBe('p1');
    expect(service.output()).toEqual(lines(0, 3));
  });

  it('drops an answer that was overtaken by the first load', () => {
    service.beginContinuation(new Date());
    service.hydrateOutput({ startOver: true, position: 'p1', lines: lines(0, 2) });
    vi.advanceTimersByTime(1000);
    const overtaken = http.expectOne((r) => r.params.get('position') === 'p1');
    service.hydrateOutput({ startOver: true, position: 'p2', lines: lines(0, 3) });
    overtaken.flush({ startOver: false, position: 'p2', lines: lines(2, 3) });

    expect(service.output()).toEqual(lines(0, 3));
    expect(poll({ startOver: false, position: 'p2', lines: [] })).toBe('p2');
  });

  it('reads once more when the last read of an ended run was overtaken', () => {
    service.beginContinuation(new Date());
    service.hydrateOutput({ startOver: true, position: 'p1', lines: lines(0, 2) });
    service.applyExecution({ status: 'completed' } as CliExecution);
    vi.advanceTimersByTime(1000);
    const overtaken = http.expectOne((r) => r.params.get('position') === 'p1');
    service.hydrateOutput({ startOver: true, position: 'p2', lines: lines(0, 3) });
    overtaken.flush({ startOver: false, position: 'p3', lines: lines(2, 4) });

    expect(poll({ startOver: false, position: 'p3', lines: lines(3, 4) })).toBe('p2');
    expect(service.output()).toEqual(lines(0, 4));
    expect(service.isPolling()).toBe(false);
  });

  it('asks from the start again after a new run began', () => {
    service.beginRun(new Date());
    poll({ startOver: true, position: 'p1', lines: lines(0, 3) });
    service.beginRun(new Date());

    expect(poll({ startOver: true, position: 'q1', lines: lines(0, 1) })).toBe('start');
    expect(service.output()).toEqual(lines(0, 1));
  });

  it('takes the plain list of a server without positions as the whole output', () => {
    service.beginRun(new Date());
    poll(lines(0, 2));
    expect(poll(lines(0, 3))).toBe('start');

    expect(service.output()).toEqual(lines(0, 3));
  });
});

/** AGT-5638: a running card stays quiet while its log does not grow. */
describe('CliOutputPollService interval and end of run', () => {
  const getJobOutputAfter = vi.fn();
  let poll: CliOutputPollService;

  /** Every call builds new objects, as a parsed HTTP answer does. */
  const log = (count: number): CliOutputLine[] => Array.from({ length: count }, (_, i) => ({
    timestamp: `2026-12-28T10:00:00.${i}Z`, stream: 'stdout', text: `line ${i}`,
  }));

  const whole = (lines: CliOutputLine[]): CliOutputDelta => ({ startOver: true, position: 'p', lines });

  beforeEach(() => {
    vi.useFakeTimers();
    getJobOutputAfter.mockReset();
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        CliOutputPollService,
        { provide: TaskService, useValue: { getJobOutputAfter } },
        { provide: TaskSectionAccessService, useValue: { canRead: () => true } },
      ],
    });
    poll = TestBed.inject(CliOutputPollService);
    poll.setJob({ id: 'card', watchPath: '/demo' });
  });

  afterEach(() => {
    TestBed.resetTestingModule();
    vi.useRealTimers();
  });

  const endRun = () => poll.applyExecution({ status: 'completed' } as CliExecution);

  it('keeps the array while the answer holds the same lines', () => {
    getJobOutputAfter.mockImplementation(() => of(whole(log(3))));
    poll.beginRun(new Date());
    vi.advanceTimersByTime(1000);
    const first = poll.output();
    expect(first).toHaveLength(3);

    vi.advanceTimersByTime(2000);
    expect(getJobOutputAfter).toHaveBeenCalledTimes(2);
    expect(poll.output()).toBe(first);
  });

  it('keeps the array when a log above the line cap is unchanged', () => {
    getJobOutputAfter.mockImplementation(() => of(whole(log(2100))));
    poll.beginRun(new Date());
    vi.advanceTimersByTime(1000);
    const first = poll.output();
    vi.advanceTimersByTime(5000);
    expect(getJobOutputAfter).toHaveBeenCalledTimes(2);
    expect(first).toHaveLength(2000);
    expect(poll.trimmedLines()).toBe(100);
    expect(poll.output()).toBe(first);
  });

  it.each(['text', 'stream', 'timestamp'] as const)('takes an answer of the same length with another %s', (field) => {
    getJobOutputAfter.mockImplementationOnce(() => of(whole(log(3))));
    const changed = log(3);
    changed[0] = { ...changed[0], [field]: 'changed' };
    getJobOutputAfter.mockImplementation(() => of(whole(changed)));
    poll.beginRun(new Date());
    vi.advanceTimersByTime(3000);
    expect(poll.output()).toEqual(changed);
  });

  it.each([[499, 2000], [500, 5000]])('with %i lines reads again after %i ms', (count, interval) => {
    getJobOutputAfter.mockImplementation(() => of(whole(log(count))));
    poll.beginRun(new Date());
    vi.advanceTimersByTime(1000);
    vi.advanceTimersByTime(interval - 1);
    expect(getJobOutputAfter).toHaveBeenCalledTimes(1);
    vi.advanceTimersByTime(1);
    expect(getJobOutputAfter).toHaveBeenCalledTimes(2);
  });

  it('keeps the long interval when a long log answers with few new lines', () => {
    getJobOutputAfter.mockImplementationOnce(() => of(whole(log(500))));
    getJobOutputAfter.mockImplementation(() => of({ startOver: false, position: 'p', lines: log(1) }));
    poll.beginRun(new Date());
    vi.advanceTimersByTime(6000);
    expect(getJobOutputAfter).toHaveBeenCalledTimes(2);
    vi.advanceTimersByTime(4999);
    expect(getJobOutputAfter).toHaveBeenCalledTimes(2);
    vi.advanceTimersByTime(1);
    expect(getJobOutputAfter).toHaveBeenCalledTimes(3);
  });

  it('reads the last lines once after the run ended, then stops', () => {
    getJobOutputAfter.mockImplementationOnce(() => of(whole(log(600))));
    getJobOutputAfter.mockImplementation(() => of(whole(log(601))));
    poll.beginRun(new Date());
    vi.advanceTimersByTime(1000);
    endRun();
    vi.advanceTimersByTime(60_000);
    expect(getJobOutputAfter).toHaveBeenCalledTimes(2);
    expect(poll.output()).toHaveLength(601);
    expect(poll.isPolling()).toBe(false);
  });

  it('gives up when the read after the run fails', () => {
    getJobOutputAfter.mockImplementationOnce(() => of(whole(log(3))));
    getJobOutputAfter.mockImplementation(() => throwError(() => new Error('offline')));
    poll.beginRun(new Date());
    vi.advanceTimersByTime(1000);
    endRun();
    vi.advanceTimersByTime(60_000);
    expect(getJobOutputAfter).toHaveBeenCalledTimes(2);
    expect(poll.output()).toHaveLength(3);
  });

  it('keeps a stopped poll from restarting alongside a new run', () => {
    const previous = new Subject<CliOutputDelta>();
    getJobOutputAfter.mockReturnValueOnce(previous).mockReturnValue(of(whole(log(1))));
    poll.beginRun(new Date());
    vi.advanceTimersByTime(1000);
    poll.stop();
    poll.beginRun(new Date());
    previous.next(whole(log(3)));
    previous.complete();

    expect(poll.output()).toEqual([]);
    vi.advanceTimersByTime(3000);
    expect(getJobOutputAfter).toHaveBeenCalledTimes(3);
    expect(poll.output()).toEqual(log(1));
  });

  it('does not read again when an answer arrives after the page closed', () => {
    const answer = new Subject<CliOutputDelta>();
    getJobOutputAfter.mockReturnValue(answer);
    poll.beginRun(new Date());
    vi.advanceTimersByTime(1000);
    poll.ngOnDestroy();
    answer.next(whole(log(3)));
    vi.advanceTimersByTime(60_000);
    expect(getJobOutputAfter).toHaveBeenCalledTimes(1);
  });
});
