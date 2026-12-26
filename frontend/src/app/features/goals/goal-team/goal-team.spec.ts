import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import type { GoalView } from '../../../models/project-goals.model';
import { exampleGoal } from '../testing/goal-page.fixture';
import { GoalTeamComponent } from './goal-team';

describe('GoalTeamComponent', () => {
  async function render(goal: GoalView) {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
    const fixture = TestBed.createComponent(GoalTeamComponent);
    fixture.componentRef.setInput('goal', goal);
    await fixture.whenStable();
    const host = fixture.nativeElement as HTMLElement;
    return (testId: string) => host.querySelector(`[data-testid="${testId}"]`)?.textContent?.replace(/\s+/g, ' ').trim() ?? null;
  }

  it('shows owner, team, team lead and shadow mode with the cadence when mode is missing', async () => {
    const text = await render(exampleGoal());
    expect(text('goal-team-owner')).toBe('Ada Owner');
    expect(text('goal-team-team')).toBe('Project team');
    expect(text('goal-team-lead')).toMatch(/^hosting-lead\s*Role Deployment and hosting$/);
    expect(text('goal-team-mode')).toContain('Shadow');
    expect(text('goal-team-cadence')).toBe('daily 08:00 and on goal events');
    expect(text('goal-team-not-running')).toBeNull();
  });

  it('shows the active mode', async () => {
    const text = await render(exampleGoal({ mode: 'active', team: 'workspace' }));
    expect(text('goal-team-mode')).toContain('Active');
    expect(text('goal-team-team')).toBe('Workspace team');
  });

  it.each([null, undefined, '  '])('reads "not running" without a team-lead instance (%s)', async instance => {
    const text = await render(exampleGoal({ teamLeadInstance: instance as string | null | undefined, mode: 'active' }));
    expect(text('goal-team-lead')).toMatch(/^Not running\s*Role Deployment and hosting$/);
    expect(text('goal-team-not-running')).toBe('not running');
    expect(text('goal-team-mode')).toBeNull();
    expect(text('goal-team-cadence')).toBeNull();
  });

  it('names missing team fields of an older goal', async () => {
    const text = await render(exampleGoal({ humanOwner: null, team: null, teamLeadRole: null, teamLeadInstance: null }));
    expect(text('goal-team-owner')).toBe('No human owner set');
    expect(text('goal-team-team')).toBe('No team set');
    expect(text('goal-team-lead')).toBe('Not running');
  });
});
