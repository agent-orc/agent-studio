import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import type { TeamGoalDetail } from '../../../models/team-brief';
import { MobileRouteService } from '../../../services/mobile-route.service';
import { TeamBriefService } from '../../../services/team-brief.service';
import { TeamGoalComponent } from './team-goal';

const detail: TeamGoalDetail = {
  goal: { project: 'PROJ-001', projectName: 'Fixture Project', key: 'FIX-G1', title: 'The websites move', kind: 'goal', state: 'running' },
  steps: [], journal: [], documents: [],
};

describe('TeamGoalComponent', () => {
  const open = vi.fn();

  async function render(answer: TeamGoalDetail): Promise<HTMLElement> {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(),
      { provide: MobileRouteService, useValue: { open, up: vi.fn() } },
      { provide: TeamBriefService, useValue: { brief: signal(null), goal: () => Promise.resolve(answer) } }] });
    const fixture = TestBed.createComponent(TeamGoalComponent);
    fixture.componentRef.setInput('project', 'PROJ-001');
    fixture.componentRef.setInput('goalKey', 'FIX-G1');
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
    return fixture.nativeElement as HTMLElement;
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
});
