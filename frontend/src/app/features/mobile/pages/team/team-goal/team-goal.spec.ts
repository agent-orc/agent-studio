import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import type { GoalResponsible } from '../../../../../models/project-goals.model';
import { AuthService } from '../../../../../services/auth.service';
import type { TeamGoalDetail } from '../../../models/team-brief';
import { MobileRouteService } from '../../../services/mobile-route.service';
import { TeamBriefService } from '../../../services/team-brief.service';
import { TeamGoalComponent } from './team-goal';

const detail: TeamGoalDetail = {
  goal: { project: 'PROJ-001', projectName: 'Fixture Project', key: 'FIX-G1', title: 'The websites move', kind: 'goal', state: 'running' },
  responsible: { handle: '@quinn', name: 'Quinn', role: 'quality-lead', filled: true, instanceId: 'prs_quinn' },
  steps: [], journal: [], documents: [],
};

describe('TeamGoalComponent', () => {
  const open = vi.fn();

  async function render(answer: TeamGoalDetail, role = 'owner'): Promise<HTMLElement> {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
      { provide: AuthService, useValue: { status: signal({ user: { role } }) } },
      { provide: MobileRouteService, useValue: { open, up: vi.fn() } },
      { provide: TeamBriefService, useValue: { brief: signal(null), goal: () => Promise.resolve(answer) } }] });
    const fixture = TestBed.createComponent(TeamGoalComponent);
    fixture.componentRef.setInput('project', 'PROJ-001');
    fixture.componentRef.setInput('goalKey', 'FIX-G1');
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
    await fixture.whenStable();
    return fixture.nativeElement as HTMLElement;
  }

  async function responsibleCard(responsible: GoalResponsible, role: string): Promise<Element> {
    const host = await render({ ...detail, responsible }, role);
    return host.querySelector('[data-testid="team-goal-responsible"]')!;
  }

  beforeEach(() => open.mockReset());

  it('links the document of the goal to the phone reader', async () => {
    const host = await render({ ...detail, page: { project: 'PROJ-001', key: 'move-page', title: 'How the websites move' } });
    const link = host.querySelector<HTMLAnchorElement>('[data-testid="team-goal-page"] a')!;
    expect(link.textContent).toBe('Open page');
    expect(link.getAttribute('href')).toBe('#/m/read/PROJ-001/move-page');
    link.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, button: 0 }));
    expect(open).toHaveBeenCalledWith('read', ['PROJ-001', 'move-page']);
  });

  it('shows no link for a goal without a document', async () => {
    const host = await render(detail);
    expect(host.querySelector('[data-testid="team-goal-state"]')).not.toBeNull();
    expect(host.querySelector('[data-testid="team-goal-page"]')).toBeNull();
  });

  it('names the responsible member with the face and opens its page (AGT-5593)', async () => {
    const card = await responsibleCard({ handle: '@quinn', name: 'Quinn', role: 'quality-lead', filled: true, instanceId: 'prs_quinn' }, 'owner');
    expect(card.textContent).toContain('Responsible');
    expect(card.querySelector('[data-testid="goal-responsible-name"]')!.textContent).toBe('Quinn');
    expect(card.querySelector('img')?.getAttribute('src')).toBe('assets/portraits/quality-lead.svg');
    expect(card.querySelector('a')?.getAttribute('href')).toBe('#/m/team/member/prs_quinn');
    expect(card.querySelector('[data-testid="goal-choose"]')).toBeNull();
  });

  it('keeps a goal the Owner holds without a link to a member', async () => {
    const card = await responsibleCard({ handle: 'owner', name: 'Owner', filled: true }, 'owner');
    expect(card.querySelector('[data-testid="goal-responsible-name"]')!.textContent).toBe('Owner');
    expect(card.querySelector('a')).toBeNull();
  });

  it.each([['owner', true], ['operator', false]] as const)('warns that nobody is responsible; the %s role sees Choose: %s (AGT-5559)', async (role, choose) => {
    const card = await responsibleCard({ role: 'quality-lead', filled: false }, role);
    expect(card.textContent).toContain('Responsible');
    const warning = card.querySelector('[data-testid="goal-responsible-missing"]')!;
    expect(warning.textContent).toContain('No one is responsible');
    expect(warning.getAttribute('data-tone')).toBe('warning');
    expect(card.textContent).toContain('Role Quality lead');
    expect(card.querySelector('[data-testid="goal-choose"]') !== null).toBe(choose);
  });
});
