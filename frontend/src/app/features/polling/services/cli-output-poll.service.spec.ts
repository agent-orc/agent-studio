import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { CliOutputDelta, CliOutputLine } from '../../../models/task.model';
import { TaskSectionAccessService } from '../../../services/task-section-access.service';
import { CliOutputPollService } from './cli-output-poll.service';

const lines = (from: number, to: number): CliOutputLine[] =>
  Array.from({ length: to - from }, (_, i) => ({
    timestamp: '2026-12-28T09:00:00Z', stream: 'stdout', text: `line ${from + i}`,
  }));

describe('CliOutputPollService', () => {
  let service: CliOutputPollService;
  let http: HttpTestingController;

  /** Runs the next poll, answers it and returns the position it asked with. */
  const poll = (answer: CliOutputDelta | CliOutputLine[]): string | null => {
    vi.advanceTimersByTime(2000);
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
