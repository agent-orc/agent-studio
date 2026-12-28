import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { signal, provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { AuthService } from '../../../services/auth.service';
import type { RegistryWorkspaceListItem } from '../../../models/task.model';
import { StudioTabStateService } from '../../studio-shell/services/studio-tab-state.service';
import { GoalsViewComponent } from './goals-view';
import type { GoalList, GoalView } from './goals.model';
import { CHANGE_PREVIEW_URL } from '../../change-impact/change-impact.model';

const seeded = { at: '2026-12-01T09:00:00Z', actor: 'Operator', reason: 'Seeded from the goal concept.', from: null, to: 'defined' };
const goal = (key: string, overrides: Partial<GoalView>): GoalView => ({
  key, type: 'guardrail', title: key, state: 'defined', owner: 'security-officer', responsible: { handle: '@otto', name: 'Otto', role: 'security-officer', filled: true, instanceId: 'prs_otto' }, contributors: ['quality-lead'],
  measure: null, targetDate: null, health: null, heldAs: null, check: { what: 'Audit findings', frequency: 'weekly' },
  threshold: { value: 'No open critical finding', status: 'proposed' }, consequence: null, reviewDate: null, rank: null,
  hardLimit: false, continuesOutcome: null, history: [seeded], lastStateChange: seeded, documents: [],
  path: `docs/goals/${key}.json`, revision: 'r1', ...overrides,
});
const list: GoalList = { projectName: 'Demo Project', folder: 'docs/goals', count: 4, invalid: [{ path: 'docs/goals/AGT-G9.json', error: 'Invalid JSON.' }],
  items: [
    goal('AGT-G2', { title: 'The installation is recoverable', rank: 2, hardLimit: true, threshold: { value: 'Restore in 4 h', status: 'confirmed' } }),
    goal('AGT-G1', { title: 'The software is secure', rank: 1, hardLimit: true, stale: true }),
    goal('AGT-G3', { title: 'Work flows', rank: 3 }),
    goal('AGT-G4', { type: 'outcome', title: 'Goals are visible', state: 'active', health: 'on-track', check: null, threshold: null,
      measure: 'Goals page ships', targetDate: '2027-01-31', owner: 'product-manager', contributors: [],
      documents: [{ id: 'goal-objects', key: 'AGT-W12', title: 'Goal objects', status: 'active', entryPath: 'docs/workbenches/goal-objects/index.html' }] }),
  ] };
const workspaces = [{ id: 'ws', displayName: 'Workspace', projects: [{ id: 'PROJ-002', displayName: 'Demo Project', shortCode: 'AGT' }] }] as unknown as RegistryWorkspaceListItem[];

describe('GoalsViewComponent', () => {
  const open = vi.fn();
  function setup(projectId: string, role = 'operator') {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
      { provide: StudioTabStateService, useValue: { open } },
      { provide: AuthService, useValue: { status: signal({ user: { role } }) } }] });
    const fixture = TestBed.createComponent(GoalsViewComponent);
    fixture.componentRef.setInput('projectId', projectId);
    fixture.componentRef.setInput('workspaces', workspaces);
    fixture.detectChanges();
    return { fixture, http: TestBed.inject(HttpTestingController), host: fixture.nativeElement as HTMLElement };
  }
  const testIds = (host: HTMLElement, root: string, selector: string) =>
    [...host.querySelectorAll(`[data-testid="${root}"] ${selector}`)].map(node => node.getAttribute('data-testid'));

  function showBoard(host: HTMLElement): void {
    host.querySelector<HTMLButtonElement>('#goals-panel-tab-board')!.click();
  }

  function flushLinks(http: HttpTestingController): void {
    for (const request of http.match(req => req.url.endsWith('/focus-graph'))) {
      request.flush({ focus: request.request.params.get('focus'), nodes: [], edges: [] });
    }
    for (const request of http.match(req => req.url.endsWith('/decisions'))) request.flush([]);
  }

  beforeEach(() => open.mockReset());

  it('links each goal of the list and the board to its page (AGT-5288)', async () => {
    const { fixture, http, host } = setup('PROJ-002');
    http.expectOne('/api/projects/PROJ-002/goals').flush(list);
    await fixture.whenStable();
    flushLinks(http);
    const link = host.querySelector<HTMLAnchorElement>('[data-testid="goal-page-link-AGT-G4"]')!;
    expect(link.getAttribute('href')).toBe('#/goals/PROJ-002/AGT-G4');
    expect(host.querySelectorAll('[data-testid^="goal-page-link-"]')).toHaveLength(list.items.length);
    link.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, button: 0 }));
    expect(open).toHaveBeenLastCalledWith({ kind: 'goal', projectName: 'PROJ-002', goalKey: 'AGT-G4' });
    showBoard(host);
    await fixture.whenStable();
    flushLinks(http);
    const openGoal = [...host.querySelectorAll<HTMLButtonElement>('[data-testid="goal-AGT-G1"] button')].find(button => button.textContent?.includes('Open goal'))!;
    openGoal.click();
    expect(open).toHaveBeenLastCalledWith({ kind: 'goal', projectName: 'PROJ-002', goalKey: 'AGT-G1' });
  });

  it('shows the open hard-limit escalation of the selected goal in the selection panel (AGT-5289)', async () => {
    const { fixture, http, host } = setup('PROJ-002');
    http.expectOne('/api/projects/PROJ-002/goals').flush(list);
    await fixture.whenStable();
    http.expectOne('/api/projects/PROJ-002/goals/AGT-G1/decisions').flush([
      { id: 'DEC-AGT-3', question: 'Ship without the audit?', status: 'decided', choice: 'No', decidedByKind: 'owner', atUtc: '2026-12-20T09:00:00Z' },
      { id: 'DEC-AGT-4', question: 'Skip the security review to meet the date?', status: 'open', choice: 'Hold the hard limit',
        decidedByKind: 'team-member', atUtc: '2026-12-21T09:00:00Z' },
    ]);
    await fixture.whenStable();
    flushLinks(http);
    const panel = host.querySelector('#goal-detail')!;
    const escalations = panel.querySelector('[data-testid="goal-escalations"]')!;
    expect(panel.firstElementChild?.contains(escalations)).toBe(true);
    expect(escalations.querySelectorAll('[data-testid^="goal-escalation-DEC"]')).toHaveLength(1);
    expect(escalations.textContent).toContain('Skip the security review to meet the date?');
    expect(escalations.textContent).toContain('Recommended: Hold the hard limit.');
    expect(escalations.querySelector('a')?.getAttribute('href')).toBe('#/decisions/DEC-AGT-4');

    [...host.querySelectorAll<HTMLButtonElement>('table button')].find(button => button.textContent?.includes('Work flows'))!.click();
    await fixture.whenStable();
    const next = http.match(req => req.url.endsWith('/decisions'));
    expect(next).toHaveLength(1);
    next[0].flush([]);
    await fixture.whenStable();
    expect(host.querySelector('#goal-detail [data-testid="goal-escalations"]')).toBeNull();
    http.verify();
  });

  it('renders Guardrails by rank beside Outcomes with markers and documents', async () => {
    const { fixture, http, host } = setup('PROJ-002');
    http.expectOne('/api/projects/PROJ-002/goals').flush(list);
    showBoard(host);
    await fixture.whenStable();
    flushLinks(http);
    expect(testIds(host, 'goals-lane-guardrails', 'article')).toEqual(['goal-AGT-G1', 'goal-AGT-G2', 'goal-AGT-G3']);
    expect(testIds(host, 'goals-lane-outcomes', 'article')).toEqual(['goal-AGT-G4']);
    expect(host.querySelector('[data-testid="goals-guardrail-count"]')?.textContent?.trim()).toBe('3');
    expect(host.querySelectorAll('[data-testid="goals-lane-guardrails"] [data-testid="goal-hard-limit"]')).toHaveLength(2);
    expect(host.querySelector('[data-testid="goal-AGT-G3"] [data-testid="goal-hard-limit"]')).toBeNull();
    expect(host.querySelector('[data-testid="goal-stale-AGT-G1"]')?.getAttribute('data-tone')).toBe('neutral');
    expect(host.querySelector('[data-testid="goal-stale-AGT-G2"]')).toBeNull();
    expect(host.querySelector('[data-testid="goal-AGT-G1"] [data-testid="goal-threshold-proposed"]')).not.toBeNull();
    expect(host.querySelector('[data-testid="goal-AGT-G2"] [data-testid="goal-threshold-proposed"]')).toBeNull();
    expect(host.querySelector('[data-testid="goal-AGT-G1"] [data-testid="goal-responsible-name"]')?.textContent).toBe('Otto');
    expect(host.querySelector('[data-testid="goal-state-AGT-G4"]')?.textContent).toContain('Active');
    expect(host.querySelector('[data-testid="goal-health-AGT-G4"]')?.textContent).toContain('On track');
    expect(host.querySelector('[data-testid="goal-AGT-G1"] [data-testid="goal-last-change"]')?.textContent).toContain('Seeded from the goal concept.');
    expect(host.querySelector('[data-testid="goals-invalid"]')?.textContent).toContain('docs/goals/AGT-G9.json');
    (host.querySelector('[data-testid="goal-document-goal-objects"]') as HTMLButtonElement).click();
    expect(open).toHaveBeenCalledWith(expect.objectContaining({ kind: 'workbench', projectName: 'Demo Project', projectId: 'PROJ-002',
      workbenchId: 'goal-objects', key: 'AGT-W12' }));
    http.verify();
  });

  it.each([['owner', true], ['operator', false]] as const)('puts a goal without a responsible member first in its group; the %s role sees Choose: %s', async (role, choose) => {
    const { fixture, http, host } = setup('PROJ-002', role);
    const responsible = { role: 'reliability-engineer', filled: false };
    http.expectOne('/api/projects/PROJ-002/goals').flush({ ...list, items: list.items.map(item => item.key === 'AGT-G3' ? { ...item, responsible } : item) });
    await fixture.whenStable();
    flushLinks(http);
    const rows = [...host.querySelectorAll<HTMLElement>('tbody tr')];
    expect(rows.map(row => row.querySelector('.goals__key')!.textContent)).toEqual(['AGT-G3', 'AGT-G1', 'AGT-G2', 'AGT-G4']);
    expect([...host.querySelectorAll('thead th')].map(cell => cell.textContent)).toContain('Responsible');
    const warning = rows[0].querySelector('[data-testid="goal-responsible-missing"]')!;
    expect(warning.textContent).toContain('No one is responsible');
    expect(warning.getAttribute('data-tone')).toBe('warning');
    expect(rows[0].querySelector('[data-testid="goal-choose"]') !== null).toBe(choose);
    expect(rows[1].querySelector('[data-testid="goal-responsible-name"]')!.textContent).toBe('Otto');
    expect(rows[1].querySelector('[data-testid="participant-avatar"]')).not.toBeNull();
    expect(rows[1].querySelector('[data-testid="goal-choose"]')).toBeNull();
    showBoard(host);
    await fixture.whenStable();
    flushLinks(http);
    expect(testIds(host, 'goals-lane-guardrails', 'article')).toEqual(['goal-AGT-G3', 'goal-AGT-G1', 'goal-AGT-G2']);
  });

  it('keeps the shown goal selected when a chosen member moves it down the list', async () => {
    const { fixture, http, host } = setup('PROJ-002', 'owner');
    const items = list.items.map(item => item.key === 'AGT-G3' ? { ...item, responsible: { role: 'reliability-engineer', filled: false } } : item);
    http.expectOne('/api/projects/PROJ-002/goals').flush({ ...list, items });
    await fixture.whenStable();
    flushLinks(http);
    const current = () => host.querySelector('tbody [aria-current="true"] .goals__key')!.textContent;
    const first = () => host.querySelector('tbody .goals__key')!.textContent;
    expect([first(), current()]).toEqual(['AGT-G3', 'AGT-G3']);
    fixture.componentInstance.replaceGoal(list.items.find(item => item.key === 'AGT-G3')!);
    await fixture.whenStable();
    flushLinks(http);
    expect([first(), current()]).toEqual(['AGT-G1', 'AGT-G3']);
  });

  it('loads a project that is not in the workspace list and reports an empty lane', async () => {
    const { fixture, http, host } = setup('Other Project');
    http.expectOne('/api/projects/Other%20Project/goals').flush({ ...list, projectName: 'Other Project', invalid: [], items: [] });
    await fixture.whenStable();
    showBoard(host);
    await fixture.whenStable();
    expect(host.querySelector('[data-testid="goals-project"]')?.textContent).toContain('Other Project');
    expect(host.querySelector('[data-testid="goals-lane-guardrails"]')?.textContent).toContain('no Guardrails yet');
    expect(host.querySelector('[data-testid="goals-lane-outcomes"]')?.textContent).toContain('no Outcomes yet');
    http.verify();
  });

  it('shows an error with a reload that retries', async () => {
    const { fixture, http, host } = setup('PROJ-002');
    http.expectOne('/api/projects/PROJ-002/goals').flush({}, { status: 500, statusText: 'Server Error' });
    await fixture.whenStable();
    expect(host.querySelector('[data-testid="goals-error"]')?.textContent).toContain('Goals could not be loaded.');
    (host.querySelector('[data-testid="goals-reload"]') as HTMLButtonElement).click();
    http.expectOne('/api/projects/PROJ-002/goals').flush(list);
    showBoard(host);
    await fixture.whenStable();
    flushLinks(http);
    expect(host.querySelector('[data-testid="goals-error"]')).toBeNull();
    expect(host.querySelectorAll('app-goal-card')).toHaveLength(4);
    http.verify();
  });

  describe('Open and Archive (AGT-5558)', () => {
    const ended = [
      goal('AGT-G5', { type: 'outcome', title: 'Reached by its milestones', state: 'achieved', owner: 'product-manager', responsible: { role: 'product-manager', filled: false }, archivedAt: '2026-12-10T09:00:00Z' }),
      goal('AGT-G6', { type: 'outcome', title: 'Ended with its project', state: 'closed', owner: '@quality-agt', ownerName: 'Quality · AGT', responsible: { role: 'quality-lead', filled: false }, archivedAt: '2026-12-20T09:00:00Z' }),
      goal('AGT-G7', { type: 'outcome', title: 'Not needed any more', state: 'dropped', owner: 'design-lead', responsible: { handle: '@iris', name: 'Iris', role: 'design-lead', filled: true }, archivedAt: '2026-12-15T09:00:00Z' }),
    ];
    const rows = (host: HTMLElement) => [...host.querySelectorAll('#goals-panel tbody tr')]
      .map(row => [...row.querySelectorAll('.goals__key, td')]
        .map(cell => (cell.querySelector('[data-testid="goal-responsible-name"]') ?? cell).textContent!.trim()));

    it('keeps ended Outcomes out of Open and the board, and lists them newest first in Archive', async () => {
      const { fixture, http, host } = setup('PROJ-002');
      http.expectOne('/api/projects/PROJ-002/goals').flush({ ...list, items: [...list.items, ...ended] });
      await fixture.whenStable();
      flushLinks(http);
      expect(rows(host).map(row => row[0])).toEqual(['AGT-G1', 'AGT-G2', 'AGT-G3', 'AGT-G4']);
      const tab = host.querySelector<HTMLButtonElement>('#goals-panel-tab-archive')!;
      expect(tab.textContent).toMatch(/Archive\s*3/);
      tab.click();
      await fixture.whenStable();
      expect(host.querySelector('.goals__desc')!.textContent).toContain('newest first');
      flushLinks(http);
      expect([...host.querySelectorAll('[data-testid="goals-archive"] thead th')].map(cell => cell.textContent)).toEqual(['Goal', 'Result', 'Responsible', 'Date']);
      // Members that left keep their name, and nobody is asked to choose a new one.
      expect(host.querySelector('[data-testid="goals-archive"] [data-testid="goal-responsible-missing"]')).toBeNull();
      expect(rows(host)).toEqual([
        ['AGT-G6', 'Closed', 'Quality · AGT', '20 Dec 2026'],
        ['AGT-G7', 'Dropped', 'Iris', '15 Dec 2026'],
        ['AGT-G5', 'Achieved', 'Product manager', '10 Dec 2026'],
      ]);
      expect(host.querySelector('#goal-detail')?.textContent).toContain('Ended with its project');
      showBoard(host);
      await fixture.whenStable();
      flushLinks(http);
      expect(testIds(host, 'goals-lane-outcomes', 'article')).toEqual(['goal-AGT-G4']);
      http.verify();
    });

    it('opens Archive for an address that names an ended Outcome', async () => {
      const { fixture, http, host } = setup('PROJ-002');
      fixture.componentRef.setInput('goalKey', 'AGT-G7');
      http.expectOne('/api/projects/PROJ-002/goals').flush({ ...list, items: [...list.items, ...ended] });
      await fixture.whenStable();
      flushLinks(http);
      expect(host.querySelector('#goals-panel-tab-archive')?.getAttribute('aria-selected')).toBe('true');
      expect(host.querySelector('#goal-detail')?.textContent).toContain('Not needed any more');
    });

    it('names the empty list of each tab', async () => {
      const { fixture, http, host } = setup('PROJ-002');
      http.expectOne('/api/projects/PROJ-002/goals').flush({ ...list, items: ended });
      await fixture.whenStable();
      flushLinks(http);
      expect(host.querySelector('#goals-panel')?.textContent).toContain('No goal is open. Finished goals are in the Archive.');
      fixture.componentRef.setInput('projectId', 'Other Project');
      await fixture.whenStable();
      http.expectOne('/api/projects/Other%20Project/goals').flush({ ...list, invalid: [] });
      await fixture.whenStable();
      flushLinks(http);
      host.querySelector<HTMLButtonElement>('#goals-panel-tab-archive')!.click();
      await fixture.whenStable();
      expect(host.querySelector('[data-testid="goals-archive-empty"]')?.textContent).toContain('No goal is in the archive yet.');
    });
  });

  it('lets the Owner reject a Draft with a reason and the displayed revision', async () => {
    const { fixture, http, host } = setup('PROJ-002', 'owner');
    const draft = goal('AGT-G5', { state: 'draft', owner: '@quality-agt', ownerName: 'Quality · AGT',
      responsible: { handle: '@quality-agt', name: 'Quality · AGT', role: 'quality-lead', filled: true, instanceId: 'prs_quality' } });
    http.expectOne('/api/projects/PROJ-002/goals').flush({ ...list, items: [draft], count: 1 });
    await fixture.whenStable();
    flushLinks(http);
    const card = host.querySelector('[data-testid="goal-AGT-G5"]')!;
    expect(card.querySelector('[data-testid="goal-responsible-name"]')?.textContent).toBe('Quality · AGT');
    const review = [...card.querySelectorAll('button')].find(button => button.textContent?.trim() === 'Review draft');
    expect(review).toBeDefined();
    review!.click();
    await fixture.whenStable();
    const select = card.querySelector('select')!;
    select.value = 'rejected';
    select.dispatchEvent(new Event('change'));
    await fixture.whenStable();
    (card.querySelector('input[name="reason"]') as HTMLInputElement).value = 'The measure is already covered.';
    card.querySelector('form')!.dispatchEvent(new Event('submit', { cancelable: true }));
    await fixture.whenStable();
    const preview = http.expectOne(CHANGE_PREVIEW_URL);
    expect(preview.request.body).toEqual({ kind: 'goal', id: 'PROJ-002:AGT-G5', change: { action: 'edit' } });
    preview.flush({ id: 'p'.repeat(32), kind: 'goal', objectId: 'PROJ-002:AGT-G5', action: 'edit', atUtc: '2026-12-13T10:00:00Z',
      usedBy: [], unheldRelations: [], openCards: [], runningDecisions: [], weeklyCost: null, violations: [], blocked: false });
    await fixture.whenStable();
    expect(http.match('/api/projects/PROJ-002/goals/AGT-G5/draft-decision')).toHaveLength(0);
    (card.querySelector('[data-testid="change-preview-confirm"]') as HTMLButtonElement).click();
    const saved = http.expectOne('/api/projects/PROJ-002/goals/AGT-G5/draft-decision');
    expect(saved.request.body).toEqual({ outcome: 'rejected', reason: 'The measure is already covered.', expectedRevision: 'r1' });
    expect(saved.request.headers.get('X-Change-Preview')).toBe('p'.repeat(32));
    saved.flush({ goal: { ...draft, state: 'rejected' } });
    await fixture.whenStable();
    expect(card.querySelector('[data-testid="goal-state-AGT-G5"]')?.textContent).toContain('Rejected');
    expect(card.querySelector('form')).toBeNull();
    flushLinks(http);
    http.verify();
  });
});
