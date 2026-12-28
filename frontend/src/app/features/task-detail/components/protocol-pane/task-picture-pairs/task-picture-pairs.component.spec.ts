import { beforeEach, describe, expect, it, vi } from 'vitest';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { Subject } from 'rxjs';
import { TaskService } from '../../../../../services/task.service';
import type { PicturePair, TaskPicturePairsResponse } from '../../../../screenshots';
import { TaskPicturePairsComponent } from './task-picture-pairs.component';

const picture = (name: string) => ({ path: `results/${name}.png`, url: `/${name}.png`, width: 1440, height: 900 });
const PAIR: PicturePair = { view: 'Board', width: 1440, theme: 'light', before: picture('before'), after: picture('after'), marks: [] };

describe('TaskPicturePairsComponent', () => {
  let fixture: ComponentFixture<TaskPicturePairsComponent>;
  let host: HTMLElement;
  let answers: Subject<TaskPicturePairsResponse>[];
  const getPicturePairs = vi.fn(() => {
    const answer = new Subject<TaskPicturePairsResponse>();
    answers.push(answer);
    return answer;
  });

  beforeEach(() => {
    answers = [];
    getPicturePairs.mockClear();
    TestBed.configureTestingModule({
      providers: [provideZonelessChangeDetection(), { provide: TaskService, useValue: { getPicturePairs } }],
    });
    fixture = TestBed.createComponent(TaskPicturePairsComponent);
    host = fixture.nativeElement;
    set({ jobId: 'AGT-1', watchPath: '/ws', revision: 'first report' });
  });

  function set(inputs: Record<string, unknown>): void {
    for (const [name, value] of Object.entries(inputs)) fixture.componentRef.setInput(name, value);
    fixture.detectChanges();
  }
  function answer(index: number, pairs: PicturePair[]): void {
    answers[index].next({ jobId: 'AGT-1', pairs });
    fixture.detectChanges();
  }
  const comparison = () => host.querySelector('[data-testid="picture-comparison"]');

  it('shows the comparison of a card with a pair', () => {
    expect(getPicturePairs).toHaveBeenCalledWith('AGT-1', '/ws');
    answer(0, [PAIR]);
    expect(comparison()).not.toBeNull();
  });

  it('renders nothing for a card without a pair', () => {
    answer(0, []);
    expect(host.children).toHaveLength(0);
  });

  it('reads the pairs again after a new report and keeps the old ones meanwhile', () => {
    answer(0, [PAIR]);
    set({ revision: 'second report' });
    expect(getPicturePairs).toHaveBeenCalledTimes(2);
    expect(comparison()).not.toBeNull();
    answer(1, []);
    expect(comparison()).toBeNull();
  });

  it('never shows the pictures of another card', () => {
    answer(0, [PAIR]);
    set({ jobId: 'AGT-2' });
    expect(comparison()).toBeNull();
    answer(0, [PAIR]);
    expect(comparison()).toBeNull();
  });

  it.each([[500, true], [404, false]])('after HTTP %i it says so: %s', (status, shown) => {
    answers[0].error({ status });
    fixture.detectChanges();
    expect(host.querySelector('[data-testid="picture-pairs-failed"]') !== null).toBe(shown);
  });
});
