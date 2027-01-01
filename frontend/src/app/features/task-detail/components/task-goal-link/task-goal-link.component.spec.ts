import { afterEach, describe, expect, it } from 'vitest';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import type { TaskGoalLink } from '../../../../models/task.model';
import { parseStudioRoute } from '../../../../core/navigation/studio-route';
import { TaskGoalLinkComponent } from './task-goal-link.component';

const GOALS_URL = '/api/projects/Demo%20Project/goals';

function setup(goal: TaskGoalLink | null | undefined, projectName = 'Demo Project') {
  TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
  const fixture = TestBed.createComponent(TaskGoalLinkComponent);
  fixture.componentRef.setInput('projectName', projectName);
  fixture.componentRef.setInput('goal', goal);
  fixture.detectChanges();
  const host = fixture.nativeElement as HTMLElement;
  return {
    fixture, host, http: TestBed.inject(HttpTestingController),
    find: (testId: string) => host.querySelector<HTMLElement>(`[data-testid="${testId}"]`),
  };
}

afterEach(() => TestBed.resetTestingModule());

describe('TaskGoalLinkComponent', () => {
  it('renders nothing and fetches nothing for a card without a goal', () => {
    for (const goal of [null, undefined, { key: '  ' }]) {
      const { http, find } = setup(goal);
      http.expectNone(GOALS_URL);
      expect(find('task-goal-link')).toBeNull();
      http.verify();
      TestBed.resetTestingModule();
    }
  });

  it('shows key, goal title and milestone, and the key opens the goal on the Goals page', async () => {
    const { fixture, http, find } = setup({ key: 'AGT-G12', milestone: 'M2' });
    http.expectOne(GOALS_URL).flush({ items: [
      { key: 'AGT-G3', title: 'Other goal' }, { key: 'AGT-G12', title: 'Cards serve a named undertaking' }] });
    await fixture.whenStable();

    expect(find('task-goal-key')?.textContent?.trim()).toBe('AGT-G12');
    expect(find('task-goal-title')?.textContent?.trim()).toBe('Cards serve a named undertaking');
    expect(find('task-goal-milestone')?.textContent?.replace(/\s+/g, ' ').trim()).toBe('Milestone M2');
    const href = find('task-goal-key')?.getAttribute('href') ?? '';
    expect(parseStudioRoute(href)).toEqual({ kind: 'team', teamMemberId: 'goals:Demo Project', goalKey: 'AGT-G12' });
    http.verify();
  });

  it('omits the milestone when the link has none', async () => {
    const { fixture, http, find } = setup({ key: 'AGT-G12' });
    http.expectOne(GOALS_URL).flush({ items: [{ key: 'AGT-G12', title: 'Cards serve a named undertaking' }] });
    await fixture.whenStable();
    expect(find('task-goal-key')?.textContent?.trim()).toBe('AGT-G12');
    expect(find('task-goal-milestone')).toBeNull();
  });

  it('keeps the linked key without a title when the goal is unknown or the list fails', async () => {
    const unknown = setup({ key: 'AGT-G99', milestone: 'M1' });
    unknown.http.expectOne(GOALS_URL).flush({ items: [{ key: 'AGT-G12', title: 'Another goal' }] });
    await unknown.fixture.whenStable();
    expect(unknown.find('task-goal-key')?.textContent?.trim()).toBe('AGT-G99');
    expect(unknown.find('task-goal-title')).toBeNull();
    TestBed.resetTestingModule();

    const failed = setup({ key: 'AGT-G12' });
    failed.http.expectOne(GOALS_URL).flush({}, { status: 500, statusText: 'Server Error' });
    await failed.fixture.whenStable();
    expect(failed.find('task-goal-key')?.getAttribute('href')).toContain('goals%3ADemo%20Project');
    expect(failed.find('task-goal-title')).toBeNull();
  });

  it('drops a stale title when the card switches to another goal', async () => {
    const { fixture, http, find } = setup({ key: 'AGT-G12' });
    http.expectOne(GOALS_URL).flush({ items: [{ key: 'AGT-G12', title: 'First goal' }] });
    await fixture.whenStable();
    fixture.componentRef.setInput('goal', { key: 'AGT-G13' });
    fixture.detectChanges();
    expect(find('task-goal-title')).toBeNull();
    http.expectOne(GOALS_URL).flush({ items: [{ key: 'AGT-G13', title: 'Second goal' }] });
    await fixture.whenStable();
    expect(find('task-goal-title')?.textContent?.trim()).toBe('Second goal');
  });
});
