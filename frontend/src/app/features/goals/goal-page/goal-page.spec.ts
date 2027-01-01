import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { of, throwError } from 'rxjs';
import { StudioTabStateService } from '../../../core/navigation/studio-tab-state.service';
import type { GoalDecision } from '../../../models/project-goals.model';
import { AuthService } from '../../../services/auth.service';
import { TaskService } from '../../../services/task.service';
import {
  exampleBoard, exampleDecisions, exampleGoal, examplePage, examplePageDocument, exampleStatus, exampleTeam,
} from '../testing/goal-page.fixture';
import { GoalPageComponent } from './goal-page';

const GOAL_URL = '/api/projects/PROJ-002/goals/MEMO-G10';

describe('GoalPageComponent', () => {
  const open = vi.fn();
  const getFullBoard = vi.fn(() => of(exampleBoard()));
  let controller: HttpTestingController | null = null;

  function setup(role = 'owner') {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
      { provide: StudioTabStateService, useValue: { open } },
      { provide: TaskService, useValue: { getFullBoard } },
      { provide: AuthService, useValue: { status: signal({ user: { role } }) } }] });
    const fixture = TestBed.createComponent(GoalPageComponent);
    fixture.componentRef.setInput('projectId', 'PROJ-002');
    fixture.componentRef.setInput('goalKey', 'MEMO-G10');
    fixture.detectChanges();
    controller = TestBed.inject(HttpTestingController);
    return { fixture, http: controller, host: fixture.nativeElement as HTMLElement };
  }

  async function loaded(role = 'owner', goal = exampleGoal(), status = exampleStatus(), decisions: GoalDecision[] = []) {
    const context = setup(role);
    context.http.expectOne(GOAL_URL).flush(goal);
    context.http.expectOne(`${GOAL_URL}/status`).flush(status);
    context.http.expectOne(`${GOAL_URL}/decisions`).flush(decisions);
    await context.fixture.whenStable();
    context.http.expectOne(request => request.url === `${GOAL_URL}/journal`).flush({ entries: [], nextBefore: null });
    await context.fixture.whenStable();
    return context;
  }

  const text = (host: HTMLElement, testId: string) => host.querySelector(`[data-testid="${testId}"]`)?.textContent?.replace(/\s+/g, ' ').trim();

  beforeEach(() => { open.mockReset(); getFullBoard.mockClear(); });
  afterEach(() => { controller?.verify(); controller = null; });

  it('renders U1 with title, lifecycle, computed state, continues-when, the responsible member and who decides', async () => {
    const { host } = await loaded();
    expect(text(host, 'goal-page-title')).toBe('MemoWikis migration');
    expect(text(host, 'goal-page-lifecycle')).toBe('Active');
    const state = host.querySelector('[data-testid="goal-page-state"]')!;
    expect(state.textContent).toContain('At risk');
    expect(state.getAttribute('data-tone')).toBe('warning');
    expect(text(host, 'goal-page-continues')).toBe('M2 is moved, or MEMO-42 and MEMO-44 are accepted.');
    const responsible = host.querySelector('[data-testid="goal-page-responsible"]')!;
    expect(responsible.previousElementSibling!.textContent).toBe('Responsible');
    expect(responsible.querySelector('[data-testid="goal-responsible-name"]')!.textContent).toBe('Harper');
    expect(responsible.querySelector('[data-testid="participant-avatar"]')).not.toBeNull();
    expect(responsible.querySelector('[data-testid="goal-choose"]')).toBeNull();
    const decides = host.querySelector('[data-testid="goal-page-decides"]')!;
    expect(decides.previousElementSibling!.textContent).toBe('Decides');
    expect(decides.textContent).toBe('Ada Owner');
    const labels = [...host.querySelectorAll('[data-testid="goal-page-header"] dt')].map(node => node.textContent);
    expect(labels).not.toContain('Owner');
    expect(labels).not.toContain('Team lead');
    expect(text(host, 'goal-page-next')).toContain('M2 due');
    expect(text(host, 'goal-page-next')).toContain('1 of 3 criteria done');
  });

  it('shows a proposed Outcome as Draft with a start and without a decider', async () => {
    const goal = exampleGoal({ state: 'proposed', humanOwner: null, teamLeadInstance: null, teamLeadRole: null });
    const { host } = await loaded('owner', goal, exampleStatus({ state: null, rule: null, forecast: null, continuesWhen: null }));
    expect(text(host, 'goal-page-lifecycle')).toBe('Draft');
    expect(host.querySelector('[data-testid="goal-page-state"]')).toBeNull();
    expect(host.querySelector('[data-testid="goal-page-continues"]')).toBeNull();
    expect(host.querySelector('[data-testid="goal-page-decides"]')).toBeNull();
    expect(host.querySelector('[data-testid="goal-page-start-toggle"]')?.textContent).toContain('Start goal');
    expect(host.querySelector('[data-testid="goal-page-pause"]')).toBeNull();
    expect(host.querySelector('[data-testid="goal-page-archived"]')).toBeNull();
  });

  it('shows the document of the goal below the header with its title and a link to it (AGT-5554)', async () => {
    const { fixture, http, host } = await loaded('owner', exampleGoal({ page: examplePage }));
    const document = host.querySelector('[data-testid="goal-document"]')!;
    expect(document.previousElementSibling).toBeNull();
    expect(host.querySelector('[data-testid="goal-page-header"]')!.nextElementSibling?.contains(document)).toBe(true);
    expect(text(host, 'goal-document-title')).toBe('MemoWikis moves to the new cluster');
    const link = host.querySelector<HTMLAnchorElement>('[data-testid="goal-document-open"]')!;
    expect(link.textContent).toBe('Open document');
    expect(link.getAttribute('href')).toBe('#/projects/PROJ-002/workbenches/memowikis-page');

    http.expectOne('/api/projects/PROJ-002/workbenches/memowikis-page').flush(examplePageDocument());
    await fixture.whenStable();
    const frame = host.querySelector<HTMLIFrameElement>('[data-testid="dossier-report-frame"]')!;
    expect(frame.getAttribute('sandbox')).toBe('allow-scripts');
    expect(frame.srcdoc).toContain('MemoWikis runs on one old server today.');
  });

  it('shows nothing in this place for a goal without a document', async () => {
    const { host } = await loaded('owner', exampleGoal({ page: null }));
    expect(host.querySelector('[data-testid="goal-document"]')).toBeNull();
    expect(host.querySelector('[data-testid="goal-page-header"]')!.nextElementSibling).toBeNull();
  });

  it('keeps the title and the link when the document cannot be read, and reads it again on request', async () => {
    const { fixture, http, host } = await loaded('owner', exampleGoal({ page: examplePage }));
    http.expectOne('/api/projects/PROJ-002/workbenches/memowikis-page').flush({}, { status: 500, statusText: 'Error' });
    await fixture.whenStable();
    expect(host.querySelector('[data-testid="goal-document-open"]')).not.toBeNull();
    host.querySelector<HTMLButtonElement>('[data-testid="goal-document-error"] button')!.click();
    http.expectOne('/api/projects/PROJ-002/workbenches/memowikis-page').flush(examplePageDocument());
    await fixture.whenStable();
    expect(host.querySelector('[data-testid="dossier-report-frame"]')).not.toBeNull();
  });

  it('renders U5, U6 and U7 below the milestones of an Outcome', async () => {
    const { host } = await loaded();
    expect(host.querySelector('[data-testid="goal-journal"]')).not.toBeNull();
    expect(text(host, 'goal-team-lead')).toContain('hosting-lead');
    expect(host.querySelector('[data-testid="goal-costs"]')).not.toBeNull();
  });

  it('renders U2 with the milestones by due date', async () => {
    const { host } = await loaded();
    const ids = [...host.querySelectorAll('[data-testid^="goal-milestone-toggle-"]')].map(node => node.getAttribute('data-testid'));
    expect(ids).toEqual(['goal-milestone-toggle-M1', 'goal-milestone-toggle-M2', 'goal-milestone-toggle-M3']);
    expect(text(host, 'goal-milestone-forecast-M2')).toContain('after its due date');
  });

  it('renders U3 with the goal cards under their milestone, then No milestone (AGT-5289)', async () => {
    const { host } = await loaded();
    expect(getFullBoard).toHaveBeenCalledTimes(1);
    const groups = [...host.querySelectorAll('[data-testid^="goal-cards-group-"]')].map(node => node.getAttribute('data-testid'));
    expect(groups).toEqual(['goal-cards-group-M1', 'goal-cards-group-M2', 'goal-cards-group-M3', 'goal-cards-group-none']);
    expect(host.querySelector('[data-testid="goal-cards-group-M2"] [data-testid="goal-card-MEMO-42"]')).not.toBeNull();
    expect(host.querySelector('[data-testid="goal-card-MEMO-50"]')).toBeNull();
  });

  it('puts an open hard-limit escalation first in U4 with its recommended option (AGT-5289)', async () => {
    const status = exampleStatus({ problems: [
      { kind: 'escalated', ref: 'MEMO-42', title: 'Verify the backup restore on Stage', since: '2027-01-19T06:00:00Z', onIt: 'hosting-lead' }] });
    const { host } = await loaded('operator', exampleGoal(), status, exampleDecisions());
    const u4 = host.querySelector('[data-testid="goal-problems"]')!;
    const first = u4.querySelector('[data-testid^="goal-escalation-DEC"], [data-testid^="goal-problem-"], [data-testid^="goal-decision-"]');
    expect(first?.getAttribute('data-testid')).toBe('goal-escalation-DEC-MEMO-8');
    expect(text(host, 'goal-escalation-recommended-DEC-MEMO-8')).toContain('Recommended: Hold the hard limit.');
    expect(u4.querySelector('[data-testid="goal-problem-escalated-MEMO-42"]')?.textContent).toContain('on it: Hosting lead');
  });

  it('keeps U1 when the cards cannot be read and reloads them on request', async () => {
    getFullBoard.mockReturnValueOnce(throwError(() => new Error('offline')));
    const { fixture, host } = await loaded();
    expect(host.querySelector('[data-testid="goal-page-title"]')).not.toBeNull();
    host.querySelector<HTMLButtonElement>('[data-testid="goal-cards-error"] button')!.click();
    await fixture.whenStable();
    expect(getFullBoard).toHaveBeenCalledTimes(2);
    expect(host.querySelector('[data-testid="goal-card-MEMO-42"]')).not.toBeNull();
  });

  const missing = { role: 'cost-controller', filled: false };
  const quinn = { handle: '@quinn', name: 'Quinn', role: 'quality-lead', filled: true, instanceId: 'prs_quinn' };

  it.each([['owner', true], ['operator', false]] as const)('warns in the header that nobody is responsible; the %s role sees Choose: %s', async (role, choose) => {
    const { host } = await loaded(role, exampleGoal({ responsible: missing }));
    const responsible = host.querySelector('[data-testid="goal-page-responsible"]')!;
    const warning = responsible.querySelector('[data-testid="goal-responsible-missing"]')!;
    expect(warning.textContent).toContain('No one is responsible');
    expect(warning.getAttribute('data-tone')).toBe('warning');
    expect(responsible.textContent).toContain('Role Cost controller');
    expect(host.querySelector('[data-testid="goal-choose"]') !== null).toBe(choose);
  });

  it('shows a start refused without a responsible member beside the start button, with Choose, and starts after it', async () => {
    const proposed = exampleGoal({ state: 'proposed', responsible: missing });
    const { fixture, http, host } = await loaded('owner', proposed, exampleStatus({ state: null, continuesWhen: null }));
    const start = host.querySelector('[data-testid="goal-page-start"]')!;
    const click = async (id: string) => { start.querySelector<HTMLButtonElement>(`[data-testid="${id}"]`)!.click(); await fixture.whenStable(); };
    await click('goal-page-start-toggle');
    const reason = start.querySelector<HTMLInputElement>('[data-testid="goal-page-move-reason"]')!;
    reason.value = 'The work can start.';
    expect(start.querySelector('[data-testid="goal-choose"]')).toBeNull();
    await click('goal-page-move-submit');
    const refused = http.expectOne(`${GOAL_URL}/move`);
    expect(refused.request.body).toEqual({ to: 'active', reason: 'The work can start.', expectedRevision: 'r7' });
    refused.flush({ success: false, errorCode: 'responsible-missing', error: 'No one is responsible for MEMO-G10.', goal: null }, { status: 409, statusText: 'Conflict' });
    await fixture.whenStable();
    expect(text(host, 'goal-page-move-error')).toBe('No one is responsible for MEMO-G10.');

    await click('goal-choose-toggle');
    http.expectOne('/api/projects/PROJ-002/team/load').flush(exampleTeam());
    await fixture.whenStable();
    const select = start.querySelector<HTMLSelectElement>('[data-testid="goal-choose-member"]')!;
    select.value = '@quinn';
    select.dispatchEvent(new Event('change'));
    await fixture.whenStable();
    await click('goal-choose-save');
    http.expectOne(request => request.method === 'PUT' && request.url === GOAL_URL)
      .flush({ success: true, errorCode: null, error: null, goal: { ...proposed, responsible: quinn, revision: 'r8' } });
    http.expectOne(`${GOAL_URL}/status`).flush(exampleStatus({ state: null, continuesWhen: null }));
    await fixture.whenStable();
    http.expectOne(request => request.url === `${GOAL_URL}/journal`).flush({ entries: [], nextBefore: null });
    await fixture.whenStable();
    expect(host.querySelector('[data-testid="goal-page-move-error"]')).toBeNull();
    expect(text(host, 'goal-responsible-name')).toBe('Quinn');
    expect(start.querySelector<HTMLInputElement>('[data-testid="goal-page-move-reason"]')!.value).toBe('The work can start.');
    await click('goal-page-move-submit');
    expect(http.expectOne(`${GOAL_URL}/move`).request.body).toEqual({ to: 'active', reason: 'The work can start.', expectedRevision: 'r8' });
  });

  it('shows Pause to the Owner', async () => {
    const { host } = await loaded('owner');
    expect(host.querySelector('[data-testid="goal-page-pause-toggle"]')?.textContent).toContain('Pause goal');
  });

  it.each(['operator', 'contributor', 'viewer'])('hides Pause and Resume from the %s role', async role => {
    const active = await loaded(role);
    expect(active.host.querySelector('[data-testid="goal-page-pause"]')).toBeNull();
    active.fixture.componentRef.setInput('goalKey', 'MEMO-G11');
    active.fixture.detectChanges();
    active.http.expectOne('/api/projects/PROJ-002/goals/MEMO-G11').flush(exampleGoal({ key: 'MEMO-G11', state: 'paused' }));
    active.http.expectOne('/api/projects/PROJ-002/goals/MEMO-G11/status').flush(exampleStatus({ key: 'MEMO-G11', state: 'paused' }));
    active.http.expectOne('/api/projects/PROJ-002/goals/MEMO-G11/decisions').flush([]);
    await active.fixture.whenStable();
    active.http.expectOne(request => request.url === '/api/projects/PROJ-002/goals/MEMO-G11/journal').flush({ entries: [], nextBefore: null });
    expect(text(active.host, 'goal-page-lifecycle')).toBe('Paused');
    expect(active.host.querySelector('[data-testid="goal-page-resume"]')).toBeNull();
  });

  it('pauses through the move route with a reason and resume date, then reads the state again', async () => {
    const { fixture, http, host } = await loaded();
    host.querySelector<HTMLButtonElement>('[data-testid="goal-page-pause-toggle"]')!.click();
    await fixture.whenStable();
    host.querySelector<HTMLInputElement>('[data-testid="goal-page-move-reason"]')!.value = 'Hosting budget is spent this month.';
    host.querySelector<HTMLInputElement>('[data-testid="goal-page-move-until"]')!.value = '2099-02-01';
    host.querySelector<HTMLButtonElement>('[data-testid="goal-page-move-submit"]')!.click();
    const move = http.expectOne(`${GOAL_URL}/move`);
    expect(move.request.method).toBe('POST');
    expect(move.request.body).toEqual({ to: 'paused', reason: 'Hosting budget is spent this month.', pausedUntil: '2099-02-01', expectedRevision: 'r7' });
    move.flush({ success: true, errorCode: null, error: null, goal: exampleGoal({ state: 'paused', pausedUntil: '2099-02-01', revision: 'r8' }) });
    http.expectOne(`${GOAL_URL}/status`).flush(exampleStatus({ state: 'paused', continuesWhen: 'The Owner resumes the goal.' }));
    await fixture.whenStable();
    // The pause wrote a state entry; the journal reads its first page again.
    http.expectOne(request => request.url === `${GOAL_URL}/journal` && !request.params.has('before')).flush({ entries: [], nextBefore: null });
    expect(text(host, 'goal-page-lifecycle')).toBe('Paused');
    expect(text(host, 'goal-page-state')).toBe('Paused');
    expect(text(host, 'goal-page-paused-until')).toContain('2099');
    expect(host.querySelector('[data-testid="goal-page-resume-toggle"]')?.textContent).toContain('Resume goal');
  });

  it('keeps the form open with the server refusal', async () => {
    const { fixture, http, host } = await loaded('owner', exampleGoal({ state: 'paused' }), exampleStatus({ state: 'paused' }));
    host.querySelector<HTMLButtonElement>('[data-testid="goal-page-resume-toggle"]')!.click();
    await fixture.whenStable();
    expect(host.querySelector('[data-testid="goal-page-move-until"]')).toBeNull();
    host.querySelector<HTMLInputElement>('[data-testid="goal-page-move-reason"]')!.value = 'Budget is back.';
    host.querySelector<HTMLButtonElement>('[data-testid="goal-page-move-submit"]')!.click();
    const move = http.expectOne(`${GOAL_URL}/move`);
    expect(move.request.body).toEqual({ to: 'active', reason: 'Budget is back.', expectedRevision: 'r7' });
    move.flush({ success: false, errorCode: 'stale', error: 'MEMO-G10 changed meanwhile.', goal: null }, { status: 409, statusText: 'Conflict' });
    await fixture.whenStable();
    expect(text(host, 'goal-page-move-error')).toBe('MEMO-G10 changed meanwhile.');
    expect(text(host, 'goal-page-lifecycle')).toBe('Paused');
  });

  describe('a goal in the archive (AGT-5558)', () => {
    const automatic = { at: '2026-12-20T09:00:00Z', actor: 'Studio', reason: 'All milestones reached', from: 'active', to: 'achieved' };
    const achieved = exampleGoal({ state: 'achieved', archivedAt: automatic.at, lastStateChange: automatic });

    it('says when and why it was achieved and brings it back with a reason', async () => {
      const { fixture, http, host } = await loaded('owner', achieved, exampleStatus({ state: null, continuesWhen: null }));
      expect(text(host, 'goal-page-archived')).toBe('Achieved on 20 Dec 2026. All milestones are reached.');
      expect(host.querySelector('[data-testid="goal-page-lifecycle"]')!.getAttribute('data-tone')).toBe('success');
      const toggle = host.querySelector<HTMLButtonElement>('[data-testid="goal-page-bring-back-toggle"]')!;
      expect(toggle.textContent?.trim()).toBe('Bring back');
      toggle.click();
      await fixture.whenStable();
      host.querySelector<HTMLInputElement>('[data-testid="goal-page-move-reason"]')!.value = 'One site still runs on the old server.';
      host.querySelector('#goal-pause-form')!.dispatchEvent(new Event('submit', { cancelable: true }));
      const move = http.expectOne(`${GOAL_URL}/move`);
      expect(move.request.body).toEqual({ to: 'active', reason: 'One site still runs on the old server.', expectedRevision: achieved.revision });
      move.flush({ success: true, errorCode: null, error: null, goal: exampleGoal({ state: 'active', archivedAt: null, revision: 'r8' }) });
      http.expectOne(`${GOAL_URL}/status`).flush(exampleStatus());
      await fixture.whenStable();
      http.expectOne(request => request.url === `${GOAL_URL}/journal`).flush({ entries: [], nextBefore: null });
      await fixture.whenStable();
      expect(text(host, 'goal-page-lifecycle')).toBe('Active');
      expect(host.querySelector('[data-testid="goal-page-archived"]')).toBeNull();
      expect(host.querySelector('[data-testid="goal-page-pause-toggle"]')).not.toBeNull();
    });

    it('shows the sentence without the button to anybody but the Owner', async () => {
      const { host } = await loaded('operator', achieved);
      expect(host.querySelector('[data-testid="goal-page-archived"]')).not.toBeNull();
      expect(host.querySelector('[data-testid="goal-page-bring-back"]')).toBeNull();
    });

    it('names the reason of a closed goal and offers its return', async () => {
      const { host } = await loaded('owner', exampleGoal({ state: 'closed', archivedAt: automatic.at,
        lastStateChange: { ...automatic, actor: 'Owner', reason: 'The project ended', to: 'closed' } }));
      expect(text(host, 'goal-page-archived')).toBe('Closed on 20 Dec 2026. The project ended.');
      expect(host.querySelector('[data-testid="goal-page-bring-back"]')).not.toBeNull();
    });

    it('offers no return for a dropped goal', async () => {
      const { host } = await loaded('owner', exampleGoal({ state: 'dropped', archivedAt: automatic.at,
        lastStateChange: { ...automatic, actor: 'Owner', reason: 'Not needed.', to: 'dropped' } }));
      expect(text(host, 'goal-page-archived')).toBe('Dropped on 20 Dec 2026. Not needed.');
      expect(host.querySelector('[data-testid="goal-page-bring-back"]')).toBeNull();
    });
  });

  it('names a missing goal and opens the goals list from the page', async () => {
    const { fixture, http, host } = setup();
    http.expectOne(GOAL_URL).flush({ error: 'Goal MEMO-G10 was not found.' }, { status: 404, statusText: 'Not Found' });
    http.expectOne(`${GOAL_URL}/status`).flush({}, { status: 404, statusText: 'Not Found' });
    http.expectOne(`${GOAL_URL}/decisions`).flush({}, { status: 404, statusText: 'Not Found' });
    await fixture.whenStable();
    expect(text(host, 'goal-page-error')).toContain('Goal MEMO-G10 was not found.');
    host.querySelector<HTMLAnchorElement>('[data-testid="goal-page-list-link"]')!.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, button: 0 }));
    expect(open).toHaveBeenCalledWith({ kind: 'team', teamMemberId: 'goals:PROJ-002', goalKey: 'MEMO-G10' });
  });
});
