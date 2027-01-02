import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { vi } from 'vitest';
import { TaskState, type TaskInfo } from '../../../models/task.model';
import { NowTickService } from '../../../services/now-tick.service';
import { cardRead } from './card-read';

describe('cardRead', () => {
  const now = signal(0);
  const card = (id: string, state: TaskInfo['state']) => ({ id, projectName: 'a b', state }) as TaskInfo;

  function start(state: TaskInfo['state']) {
    now.set(0);
    TestBed.configureTestingModule({ providers: [
      provideHttpClient(), provideHttpClientTesting(), { provide: NowTickService, useValue: { now } },
    ] });
    const info = signal(card('one', state));
    const read = TestBed.runInInjectionContext(() => cardRead<{ n: number }, number>(info, (project, id) => `/api/${project}/${id}`, answer => answer.n));
    TestBed.tick();
    return { info, read, http: TestBed.inject(HttpTestingController) };
  }

  it('repeats while the card is in work and keeps the value when a repeat fails', () => {
    const { read, http } = start(TaskState.Progress);
    http.expectOne('/api/a%20b/one').flush({ n: 1 });
    expect([read.value(), read.loadState()]).toEqual([1, 'ready']);

    now.set(30_000);
    TestBed.tick();
    http.expectOne('/api/a%20b/one').flush('', { status: 500, statusText: 'Error' });
    expect([read.value(), read.loadState()]).toEqual([1, 'error']);
  });

  it('reads a finished card once', () => {
    const { http } = start(TaskState.Completed);
    http.expectOne('/api/a%20b/one').flush({ n: 1 });
    now.set(90_000);
    TestBed.tick();
    http.verify();
  });

  it('reads again on request and keeps the value until the answer', () => {
    const { read, http } = start(TaskState.Completed);
    http.expectOne('/api/a%20b/one').flush({ n: 1 });
    read.refresh();
    expect(read.value()).toBe(1);
    http.expectOne('/api/a%20b/one').flush({ n: 2 });
    expect(read.value()).toBe(2);
  });

  it('drops the answer of the card before', () => {
    const { info, read, http } = start(TaskState.Progress);
    const before = http.expectOne('/api/a%20b/one');
    info.set(card('two', TaskState.Progress));
    TestBed.tick();
    expect(before.cancelled).toBe(true);
    http.expectOne('/api/a%20b/two').flush({ n: 2 });
    expect(read.value()).toBe(2);
  });

  it('shows a partial answer and asks again until it is complete', () => {
    vi.useFakeTimers();
    try {
      const { read, http } = start(TaskState.Completed);
      http.expectOne('/api/a%20b/one').flush({ n: 1 }, { status: 202, statusText: 'Accepted' });
      expect(read.value()).toBe(1);
      vi.advanceTimersByTime(1_000);
      http.expectOne('/api/a%20b/one').flush({ n: 2 });
      vi.advanceTimersByTime(5_000);
      http.verify();
      expect(read.value()).toBe(2);
    } finally { vi.useRealTimers(); }
  });
});
