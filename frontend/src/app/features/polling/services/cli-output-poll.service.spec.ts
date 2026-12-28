import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Subject, of, throwError } from 'rxjs';
import type { CliExecution, CliOutputLine } from '../../../models/task.model';
import { TaskService } from '../../../services/task.service';
import { TaskSectionAccessService } from '../../../services/task-section-access.service';
import { CliOutputPollService } from './cli-output-poll.service';

/** AGT-5638: a running card stays quiet while its log does not grow. */
describe('CliOutputPollService', () => {
  const getJobOutput = vi.fn();
  let poll: CliOutputPollService;

  /** Every call builds new objects, as a parsed HTTP answer does. */
  const log = (count: number): CliOutputLine[] => Array.from({ length: count }, (_, i) => ({
    timestamp: `2026-12-28T10:00:00.${i}Z`, stream: 'stdout', text: `line ${i}`,
  }));

  beforeEach(() => {
    vi.useFakeTimers();
    getJobOutput.mockReset();
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        CliOutputPollService,
        { provide: TaskService, useValue: { getJobOutput } },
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
    getJobOutput.mockImplementation(() => of(log(3)));
    poll.beginRun(new Date());
    vi.advanceTimersByTime(1000);
    const first = poll.output();
    expect(first).toHaveLength(3);

    vi.advanceTimersByTime(2000);
    expect(getJobOutput).toHaveBeenCalledTimes(2);
    expect(poll.output()).toBe(first);
  });

  it('keeps the array when a log above the line cap is unchanged', () => {
    getJobOutput.mockImplementation(() => of(log(2100)));
    poll.beginRun(new Date());
    vi.advanceTimersByTime(1000);
    const first = poll.output();
    vi.advanceTimersByTime(5000);
    expect(getJobOutput).toHaveBeenCalledTimes(2);
    expect(first).toHaveLength(2000);
    expect(poll.output()).toBe(first);
  });

  it.each(['text', 'stream', 'timestamp'] as const)('takes an answer of the same length with another %s', (field) => {
    getJobOutput.mockImplementationOnce(() => of(log(3)));
    const changed = log(3);
    changed[0] = { ...changed[0], [field]: 'changed' };
    getJobOutput.mockImplementation(() => of(changed));
    poll.beginRun(new Date());
    vi.advanceTimersByTime(3000);
    expect(poll.output()).toEqual(changed);
  });

  it.each([[499, 2000], [500, 5000]])('with %i lines reads again after %i ms', (count, interval) => {
    getJobOutput.mockImplementation(() => of(log(count)));
    poll.beginRun(new Date());
    vi.advanceTimersByTime(1000);
    vi.advanceTimersByTime(interval - 1);
    expect(getJobOutput).toHaveBeenCalledTimes(1);
    vi.advanceTimersByTime(1);
    expect(getJobOutput).toHaveBeenCalledTimes(2);
  });

  it('reads the last lines once after the run ended, then stops', () => {
    getJobOutput.mockImplementationOnce(() => of(log(600)));
    getJobOutput.mockImplementation(() => of(log(601)));
    poll.beginRun(new Date());
    vi.advanceTimersByTime(1000);
    endRun();
    vi.advanceTimersByTime(60_000);
    expect(getJobOutput).toHaveBeenCalledTimes(2);
    expect(poll.output()).toHaveLength(601);
    expect(poll.isPolling()).toBe(false);
  });

  it('gives up when the read after the run fails', () => {
    getJobOutput.mockImplementationOnce(() => of(log(3)));
    getJobOutput.mockImplementation(() => throwError(() => new Error('offline')));
    poll.beginRun(new Date());
    vi.advanceTimersByTime(1000);
    endRun();
    vi.advanceTimersByTime(60_000);
    expect(getJobOutput).toHaveBeenCalledTimes(2);
    expect(poll.output()).toHaveLength(3);
  });

  it('does not read again when an answer arrives after the page closed', () => {
    const answer = new Subject<CliOutputLine[]>();
    getJobOutput.mockReturnValue(answer);
    poll.beginRun(new Date());
    vi.advanceTimersByTime(1000);
    poll.ngOnDestroy();
    answer.next(log(3));
    vi.advanceTimersByTime(60_000);
    expect(getJobOutput).toHaveBeenCalledTimes(1);
  });
});
