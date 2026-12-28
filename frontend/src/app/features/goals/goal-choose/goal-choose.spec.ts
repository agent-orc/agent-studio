import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import type { GoalView } from '../../../models/project-goals.model';
import { AuthService } from '../../../services/auth.service';
import { exampleGoal, exampleTeam } from '../testing/goal-page.fixture';
import { GoalChooseComponent } from './goal-choose';

const GOAL_URL = '/api/projects/PROJ-002/goals/MEMO-G10';
const TEAM_URL = '/api/projects/PROJ-002/team/load';

describe('GoalChooseComponent', () => {
  const unfilled = (overrides: Partial<GoalView> = {}) => exampleGoal({ responsible: { role: 'cost-controller', filled: false }, ...overrides });

  async function setup(goal: GoalView | null = unfilled(), role = 'owner') {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
      { provide: AuthService, useValue: { status: signal({ user: { role } }) } }] });
    const fixture = TestBed.createComponent(GoalChooseComponent);
    fixture.componentRef.setInput('projectId', 'PROJ-002');
    fixture.componentRef.setInput('goalKey', 'MEMO-G10');
    fixture.componentRef.setInput('goal', goal);
    const chosen: GoalView[] = [];
    // The page puts the goal it receives back into the input.
    fixture.componentInstance.chosen.subscribe(next => { chosen.push(next); if (goal) fixture.componentRef.setInput('goal', next); });
    await fixture.whenStable();
    const host = fixture.nativeElement as HTMLElement;
    const find = <T extends HTMLElement>(id: string) => host.querySelector<T>(`[data-testid="${id}"]`);
    const click = async (id: string) => { find(id)!.click(); await fixture.whenStable(); };
    const choose = async (handle: string) => {
      const select = find<HTMLSelectElement>('goal-choose-member')!;
      select.value = handle;
      select.dispatchEvent(new Event('change'));
      await fixture.whenStable();
    };
    return { fixture, http: TestBed.inject(HttpTestingController), host, find, click, choose, chosen };
  }

  it('lists the present members of both teams and writes the choice with the revision of the page', async () => {
    const { fixture, http, host, click, choose, chosen, find } = await setup(unfilled({ contributors: ['@noah'] }));
    await click('goal-choose-toggle');
    http.expectOne(TEAM_URL).flush(exampleTeam());
    await fixture.whenStable();
    expect([...host.querySelectorAll('optgroup')].map(group => [group.label, [...group.children].map(option => option.textContent)])).toEqual([
      ['Project team', ['Harper, Deployment and hosting', 'Noah, Reliability engineer (contributes already)']],
      ['Workspace team', ['Quinn, Quality lead']],
    ]);
    expect(host.querySelector<HTMLOptionElement>('option[value="@noah"]')!.disabled).toBe(true);
    expect(find<HTMLButtonElement>('goal-choose-save')!.disabled).toBe(true);
    await choose('@quinn');
    await click('goal-choose-save');
    const write = http.expectOne(GOAL_URL);
    expect(write.request.method).toBe('PUT');
    expect(write.request.body).toEqual({ owner: '@quinn', expectedRevision: 'r7' });
    const saved = exampleGoal({ owner: '@quinn', revision: 'r8' });
    write.flush({ success: true, errorCode: null, error: null, goal: saved });
    await fixture.whenStable();
    expect(chosen).toEqual([saved]);
    expect(find('goal-choose-member')).toBeNull();
    http.verify();
  });

  it('asks to load again after a stale revision, keeps the choice and saves with the new revision', async () => {
    const { fixture, http, click, choose, chosen, find } = await setup();
    await click('goal-choose-toggle');
    http.expectOne(TEAM_URL).flush(exampleTeam());
    await fixture.whenStable();
    await choose('@quinn');
    await click('goal-choose-save');
    http.expectOne(GOAL_URL).flush({ success: false, errorCode: 'stale-revision', error: 'MEMO-G10 changed.', goal: null },
      { status: 409, statusText: 'Conflict' });
    await fixture.whenStable();
    expect(find('goal-choose-error')!.textContent).toContain('Load it again');
    expect(find<HTMLSelectElement>('goal-choose-member')!.value).toBe('@quinn');
    expect(find('goal-choose-save')).toBeNull();

    await click('goal-choose-reload');
    http.expectOne(TEAM_URL).flush(exampleTeam());
    const reloaded = unfilled({ title: 'Renamed meanwhile', revision: 'r8' });
    http.expectOne(GOAL_URL).flush(reloaded);
    await fixture.whenStable();
    expect(chosen).toEqual([reloaded]);
    expect(find('goal-choose-error')).toBeNull();
    expect(find<HTMLSelectElement>('goal-choose-member')!.value).toBe('@quinn');
    await click('goal-choose-save');
    expect(http.expectOne(request => request.method === 'PUT').request.body).toEqual({ owner: '@quinn', expectedRevision: 'r8' });
  });

  it('reads the goal itself when the page has none, and offers another try when that fails', async () => {
    const { fixture, http, click, choose, find } = await setup(null);
    await click('goal-choose-toggle');
    http.expectOne(TEAM_URL).flush({}, { status: 503, statusText: 'Unavailable' });
    http.match(GOAL_URL);
    await fixture.whenStable();
    expect(find('goal-choose-error')!.textContent).toContain('could not be loaded');
    await click('goal-choose-reload');
    http.expectOne(TEAM_URL).flush(exampleTeam());
    http.expectOne(GOAL_URL).flush(unfilled({ revision: 'r9' }));
    await fixture.whenStable();
    await choose('@harper');
    await click('goal-choose-save');
    expect(http.expectOne(request => request.method === 'PUT').request.body).toEqual({ owner: '@harper', expectedRevision: 'r9' });
  });

  it.each(['operator', 'contributor', 'viewer'])('shows nothing to the %s role', async role => {
    expect((await setup(unfilled(), role)).find('goal-choose')).toBeNull();
  });

  it('leaves a draft to its own review', async () => {
    expect((await setup(unfilled({ state: 'draft' }))).find('goal-choose')).toBeNull();
  });
});
