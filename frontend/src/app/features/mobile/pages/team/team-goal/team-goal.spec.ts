import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import type { TeamGoalDetail } from '../../../models/team-brief';
import { DecideListService } from '../../../../decide';
import { MobileRouteService } from '../../../services/mobile-route.service';
import { TeamBriefService } from '../../../services/team-brief.service';
import { TeamGoalComponent } from './team-goal';

const detail: TeamGoalDetail = {
  goal: { project: 'PROJ-001', projectName: 'Fixture Project', key: 'FIX-G1', title: 'The websites move', kind: 'goal', state: 'running' },
  steps: [], journal: [], documents: [],
};

describe('TeamGoalComponent', () => {
  const open = vi.fn();
  const walkThrough = vi.fn();

  async function render(answer: TeamGoalDetail, waiting: string[] = []): Promise<HTMLElement> {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(),
      { provide: MobileRouteService, useValue: { open, up: vi.fn() } },
      { provide: DecideListService, useValue: { load: () => Promise.resolve(), walkThrough,
        ofDocument: (project: string, id: string) => project === 'PROJ-001' && id === 'move-page'
          ? waiting.map(point => ({ occurrenceId: `dossier|move-page|${point}` })) : [] } },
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

  it('says how many decisions of the document wait and walks through exactly these', async () => {
    const page = { project: 'PROJ-001', key: 'move-page', title: 'How the websites move' };
    const host = await render({ ...detail, page }, ['date', 'server']);
    const link = host.querySelector<HTMLAnchorElement>('[data-testid="team-goal-decisions"] a')!;
    expect(link.textContent).toBe('2 decisions wait for you');
    expect(link.getAttribute('href')).toBe('#/m/decide/' + encodeURIComponent('dossier|move-page|date'));
    link.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, button: 0 }));
    expect(walkThrough).toHaveBeenCalledWith([{ occurrenceId: 'dossier|move-page|date' }, { occurrenceId: 'dossier|move-page|server' }]);
    expect(open).toHaveBeenCalledWith('decide', ['dossier|move-page|date']);
  });

  it('shows no line while no decision waits', async () => {
    const host = await render({ ...detail, page: { project: 'PROJ-001', key: 'move-page', title: 'How the websites move' } });
    expect(host.querySelector('[data-testid="team-goal-decisions"]')).toBeNull();
  });
});
