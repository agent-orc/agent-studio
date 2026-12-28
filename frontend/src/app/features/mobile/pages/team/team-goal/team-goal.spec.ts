import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import type { GoalResponsible } from '../../../../../models/project-goals.model';
import { AuthService } from '../../../../../services/auth.service';
import type { TeamGoalDetail } from '../../../models/team-brief';
import { TeamBriefService } from '../../../services/team-brief.service';
import { TeamGoalComponent } from './team-goal';

describe('TeamGoalComponent (AGT-5559)', () => {
  async function render(responsible: GoalResponsible, role: string) {
    const detail: TeamGoalDetail = {
      goal: { project: 'PROJ-001', projectName: 'Fixture', key: 'FIX-G1', title: 'Move the websites', kind: 'goal', state: 'proposed' },
      responsible, steps: [], journal: [], documents: [],
    };
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
      { provide: AuthService, useValue: { status: signal({ user: { role } }) } },
      { provide: TeamBriefService, useValue: { brief: signal(null), goal: () => Promise.resolve(detail) } }] });
    const fixture = TestBed.createComponent(TeamGoalComponent);
    fixture.componentRef.setInput('project', 'PROJ-001');
    fixture.componentRef.setInput('goalKey', 'FIX-G1');
    await fixture.whenStable();
    await fixture.whenStable();
    return (fixture.nativeElement as HTMLElement).querySelector('[data-testid="team-goal-responsible"]')!;
  }

  it('names the responsible member with the avatar', async () => {
    const card = await render({ handle: '@quinn', name: 'Quinn', role: 'quality-lead', filled: true, instanceId: 'prs_quinn' }, 'owner');
    expect(card.textContent).toContain('Responsible');
    expect(card.querySelector('[data-testid="goal-responsible-name"]')!.textContent).toBe('Quinn');
    expect(card.querySelector('[data-testid="participant-avatar"]')).not.toBeNull();
    expect(card.querySelector('[data-testid="goal-choose"]')).toBeNull();
  });

  it.each([['owner', true], ['operator', false]] as const)('warns that nobody is responsible; the %s role sees Choose: %s', async (role, choose) => {
    const card = await render({ role: 'quality-lead', filled: false }, role);
    expect(card.textContent).toContain('Responsible');
    const warning = card.querySelector('[data-testid="goal-responsible-missing"]')!;
    expect(warning.textContent).toContain('No one is responsible');
    expect(warning.getAttribute('data-tone')).toBe('warning');
    expect(card.textContent).toContain('Role Quality lead');
    expect(card.querySelector('[data-testid="goal-choose"]') !== null).toBe(choose);
  });
});
