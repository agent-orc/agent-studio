import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import type { CliOutputLine } from '../../../../models/task.model';
import type { RunRecord } from '../../../run-timeline';
import type { TaskDetailComponent } from '../../task-detail';
import { TaskActivityTabComponent } from './activity';

const line = (number: number): CliOutputLine => ({ timestamp: '2026-12-28T11:20:00Z', stream: 'stdout', text: `Line ${number}` });
const lines = (from: number, to: number) => Array.from({ length: to - from + 1 }, (_, index) => line(from + index));
const run = (lineStart: number, lineEnd: number | null) => ({ index: 1, lineStart, lineEnd, status: lineEnd ? 'completed' : 'running' }) as RunRecord;

describe('TaskActivityTabComponent, log of an attempt', () => {
  const cliOutput = signal<CliOutputLine[]>([]);
  const trimmedOutputLines = signal(0);
  const runs = signal<RunRecord[]>([]);
  let http: HttpTestingController;

  /** The page keeps the lines from..to of the log. */
  function keep(from: number, to: number): void {
    trimmedOutputLines.set(from - 1);
    cliOutput.set(lines(from, to));
    TestBed.tick();
  }

  function open(attempt: RunRecord): TaskActivityTabComponent {
    runs.set([attempt]);
    const fixture = TestBed.createComponent(TaskActivityTabComponent);
    const info = { id: 'job-1', watchPath: '/w', projectName: 'p', state: '3-progress' };
    fixture.componentRef.setInput('card', {
      detail: signal({ info }), cliOutput, trimmedOutputLines, runTimelinePoll: { runs },
    } as unknown as TaskDetailComponent);
    fixture.detectChanges();
    fixture.componentInstance.openedRun.set(attempt);
    TestBed.tick();
    return fixture.componentInstance;
  }

  const wholeLogReads = () => http.match(request => request.url.endsWith('/tasks/job-1/output'));
  const texts = (tab: TaskActivityTabComponent) => tab.runLines().map(item => item.text);
  const expected = (from: number, to: number) => lines(from, to).map(item => item.text);

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    TestBed.overrideComponent(TaskActivityTabComponent, { set: { imports: [], template: '' } });
    http = TestBed.inject(HttpTestingController);
    keep(1, 10);
  });

  it('keeps and extends the open log when its first lines leave the page', () => {
    const tab = open(run(3, null));
    expect(texts(tab)).toEqual(expected(3, 10));
    expect(wholeLogReads()).toHaveLength(0);

    keep(6, 15);
    expect(texts(tab)).toEqual(expected(6, 15));
    wholeLogReads()[0].flush(lines(1, 16));
    expect(texts(tab)).toEqual(expected(3, 16));

    keep(11, 20);
    expect(texts(tab)).toEqual(expected(3, 20));
    expect(wholeLogReads()).toHaveLength(0);
  });

  it('reads the log again after a gap and after a failed read', () => {
    const tab = open(run(3, null));
    keep(6, 15);
    wholeLogReads()[0].flush('', { status: 500, statusText: 'Error' });
    keep(7, 16);
    wholeLogReads()[0].flush(lines(1, 16));

    keep(31, 40);
    expect(texts(tab)).toEqual(expected(3, 16));
    wholeLogReads()[0].flush(lines(1, 40));
    expect(texts(tab)).toEqual(expected(3, 40));
  });

  it('ends the log with the attempt when its run stops', () => {
    const tab = open(run(3, null));
    runs.set([run(3, 8)]);
    expect(texts(tab)).toEqual(expected(3, 8));
  });

  it('reads the whole log for an attempt that left the page before it was opened', () => {
    keep(11, 20);
    const tab = open(run(2, 4));
    expect(texts(tab)).toEqual([]);
    wholeLogReads()[0].flush(lines(1, 20));
    expect(texts(tab)).toEqual(expected(2, 4));
  });
});
