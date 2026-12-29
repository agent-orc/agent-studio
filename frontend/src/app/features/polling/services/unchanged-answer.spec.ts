import { afterEach, describe, expect, it } from 'vitest';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { of } from 'rxjs';
import type { TaskInfo } from '../../../models/task.model';
import { TaskService } from '../../../services/task.service';
import { RunTimelinePollService } from './run-timeline-poll.service';
import { ScreenshotsPollService } from './screenshots-poll.service';

/** AGT-5638: the conversation is built from both, so an unchanged answer must not renew them. */
describe('polls that feed the conversation', () => {
  const task = { id: 'card', watchPath: '/demo', state: '5-human-review', execution: null } as unknown as TaskInfo;
  let count = 1;

  function setup() {
    count = 1;
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        RunTimelinePollService,
        ScreenshotsPollService,
        {
          provide: TaskService,
          useValue: {
            getRunTimeline: () => of({ runs: Array.from({ length: count }, (_, index) => ({ index })) }),
            getJobScreenshots: () => of({ screenshots: Array.from({ length: count }, (_, i) => ({ fileName: `${i}.png` })) }),
          },
        },
      ],
    });
  }

  afterEach(() => TestBed.resetTestingModule());

  it('keeps the run timeline until the answer changes', () => {
    setup();
    const poll = TestBed.inject(RunTimelinePollService);
    poll.syncTo(task);
    const first = poll.timeline();
    poll.refresh();
    expect(first?.runs).toHaveLength(1);
    expect(poll.timeline()).toBe(first);
    count = 2;
    poll.refresh();
    expect(poll.timeline()?.runs).toHaveLength(2);
  });

  it('keeps the screenshots until the answer changes', () => {
    setup();
    const poll = TestBed.inject(ScreenshotsPollService);
    poll.syncTo(task);
    const first = poll.screenshots();
    poll.refresh();
    expect(first).toHaveLength(1);
    expect(poll.screenshots()).toBe(first);
    count = 2;
    poll.refresh();
    expect(poll.screenshots()).toHaveLength(2);
  });
});
