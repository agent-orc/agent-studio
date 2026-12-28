import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { of, throwError } from 'rxjs';
import { StudioTabStateService } from '../../../core/navigation/studio-tab-state.service';
import type { GoalDecision } from '../../../models/project-goals.model';
import { withStorageValues } from '../../../../testing/browser-storage';
import type { WorkbenchDecisionResponse } from '../../../models/project-docs.model';
import { WORKBENCH_DECISION_CHANGE_MESSAGE, WORKBENCH_DECISION_HYDRATE_MESSAGE } from '../../../services/sandboxed-html.util';
import { AuthService, AuthSessionState, DECISION_DRAFTS_STORAGE_KEY } from '../../../services/auth.service';
import { TaskService } from '../../../services/task.service';
import { exampleBoard, exampleDecisions, exampleGoal, examplePage, examplePageDocument, exampleQuestionDocument, exampleStatus } from '../testing/goal-page.fixture';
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

  it('renders U1 with title, lifecycle, computed state, continues-when, owner and team lead', async () => {
    const { host } = await loaded();
    expect(text(host, 'goal-page-title')).toBe('MemoWikis migration');
    expect(text(host, 'goal-page-lifecycle')).toBe('Active');
    const state = host.querySelector('[data-testid="goal-page-state"]')!;
    expect(state.textContent).toContain('At risk');
    expect(state.getAttribute('data-tone')).toBe('warning');
    expect(text(host, 'goal-page-continues')).toBe('M2 is moved, or MEMO-42 and MEMO-44 are accepted.');
    expect(text(host, 'goal-page-owner')).toBe('Ada Owner');
    expect(text(host, 'goal-page-team-lead')).toContain('Hosting lead');
    expect(text(host, 'goal-page-next')).toContain('M2 due');
    expect(text(host, 'goal-page-next')).toContain('1 of 3 criteria done');
  });

  it('shows a proposed Outcome as Draft and falls back to the answering team member', async () => {
    const goal = exampleGoal({ state: 'proposed', humanOwner: null, teamLeadInstance: null, teamLeadRole: null });
    const { host } = await loaded('owner', goal, exampleStatus({ state: null, rule: null, forecast: null, continuesWhen: null }));
    expect(text(host, 'goal-page-lifecycle')).toBe('Draft');
    expect(host.querySelector('[data-testid="goal-page-state"]')).toBeNull();
    expect(host.querySelector('[data-testid="goal-page-continues"]')).toBeNull();
    expect(text(host, 'goal-page-owner')).toBe('Deployment and hosting');
    expect(text(host, 'goal-page-team-lead')).toContain('Deployment and hosting');
    expect(host.querySelector('[data-testid="goal-page-pause"]')).toBeNull();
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

  describe('decisions of the page document (AGT-5555)', () => {
    aroundEach(runTest => withStorageValues(localStorage, { [DECISION_DRAFTS_STORAGE_KEY]: null }, runTest));
    const DOCUMENT_URL = '/api/projects/PROJ-002/workbenches/memowikis-page';
    const answer = (decisionId: string, option: string, comment: string | null = null): WorkbenchDecisionResponse =>
      ({ decisionId, kind: 'single', selectedOptionIds: [option], comment });

    async function withQuestions(recorded: WorkbenchDecisionResponse[] = [], role: 'owner' | 'viewer' = 'owner') {
      const context = await loaded(role, exampleGoal({ page: examplePage }));
      TestBed.inject(AuthSessionState).status.set({ profile: 'local', bootstrapRequired: false, authenticated: true,
        user: { id: 'u', username: 'ada', displayName: 'Ada Owner', role, projects: [], disabled: false, mustChangePassword: false } });
      context.http.expectOne(DOCUMENT_URL).flush(exampleQuestionDocument(recorded));
      await context.fixture.whenStable();
      const row = (id: string) => context.host.querySelector<HTMLElement>(`[data-testid="dossier-rail-item"][data-question-id="${id}"]`)!;
      const frame = context.host.querySelector<HTMLIFrameElement>('[data-testid="dossier-report-frame"]')!;
      const pick = async (id: string, option: string) => {
        const input = row(id).querySelector<HTMLInputElement>(`[data-option-id="${option}"] input`)!;
        input.checked = true;
        input.dispatchEvent(new Event('change'));
        await context.fixture.whenStable();
      };
      return { ...context, row, frame, pick };
    }

    it('stands directly below the header and shares every choice with the document', async () => {
      const { fixture, host, row, frame, pick } = await withQuestions();
      const rail = host.querySelector('[data-testid="goal-decisions-rail"]')!;
      expect(host.querySelector('[data-testid="goal-page-header"]')!.nextElementSibling!.firstElementChild).toBe(rail);
      expect(rail.nextElementSibling).toBe(host.querySelector('[data-testid="goal-document"]'));

      const post = vi.spyOn(frame.contentWindow!, 'postMessage');
      await pick('window', 'sunday');
      expect(post).toHaveBeenLastCalledWith({ type: WORKBENCH_DECISION_HYDRATE_MESSAGE, readonly: false,
        responses: [answer('window', 'sunday'), answer('old-host', 'month')] }, '*');

      window.dispatchEvent(new MessageEvent('message', { source: frame.contentWindow, data: {
        type: WORKBENCH_DECISION_CHANGE_MESSAGE, responses: [answer('window', 'sunday'), answer('old-host', 'week')] } }));
      await fixture.whenStable();
      expect(row('old-host').getAttribute('data-status')).toBe('marked');
      expect(row('old-host').querySelector<HTMLInputElement>('[data-option-id="week"] input')!.checked).toBe(true);
    });

    it('confirms the marked answers at once, leaves the other question open and shows the comment', async () => {
      const { fixture, http, host, row, pick } = await withQuestions();
      await pick('window', 'sunday');
      await pick('old-host', 'week');
      const field = row('window').querySelector<HTMLTextAreaElement>('[data-testid="dossier-rail-comment"]')!;
      field.value = 'The office is closed.';
      field.dispatchEvent(new Event('input'));
      await fixture.whenStable();
      const all = host.querySelector<HTMLButtonElement>('[data-testid="dossier-rail-confirm-all"]')!;
      expect(all.textContent!.trim()).toBe('Confirm 2 answers');
      all.click();

      const responses = [answer('window', 'sunday', 'The office is closed.'), answer('old-host', 'week')];
      const prepare = http.expectOne(`${DOCUMENT_URL}/decisions/prepare`);
      expect(prepare.request.body).toMatchObject({ outcome: 'record-only', actor: 'Ada Owner', responses });
      prepare.flush({ success: true, revision: 'r2', fingerprint: 'f1', responses });
      const stored = [{ ...responses[0], commentBy: 'Ada Owner', commentAt: '2027-01-20T08:00:00Z' }, responses[1]];
      http.expectOne(`${DOCUMENT_URL}/decisions/confirm`).flush({ success: true, revision: 'r3', fingerprint: 'f2', responses: stored });
      await fixture.whenStable();

      // The document is read again without leaving the page, and nothing can be answered from the old one.
      expect(row('window').getAttribute('data-status')).toBe('confirmed');
      expect(row('window').querySelector<HTMLButtonElement>('[data-testid="dossier-rail-add"]')!.disabled).toBe(true);
      http.expectOne(DOCUMENT_URL).flush(exampleQuestionDocument(stored));
      await fixture.whenStable();
      expect([...host.querySelectorAll('[data-testid="dossier-rail-item"]')].map(item => [item.getAttribute('data-question-id'), item.getAttribute('data-status')]))
        .toEqual([['M-D3', 'open'], ['window', 'confirmed'], ['old-host', 'confirmed']]);
      expect(row('window').textContent).toContain('Ada Owner, 20 Jan 2027, 08:00 UTC');
    });

    it('says why a refused answer was not saved and keeps the choice', async () => {
      const { fixture, http, host, row, pick } = await withQuestions();
      await pick('window', 'sunday');
      row('window').querySelector<HTMLButtonElement>('[data-testid="dossier-rail-confirm"]')!.click();
      http.expectOne(`${DOCUMENT_URL}/decisions/prepare`).flush({ success: false, error: 'The Dossier content changed.' }, { status: 409, statusText: 'Conflict' });
      http.expectOne(DOCUMENT_URL).flush(exampleQuestionDocument());
      await fixture.whenStable();
      expect(text(host, 'goal-decision-error')).toBe('The Dossier content changed.');
      expect(row('window').getAttribute('data-status')).toBe('marked');
    });

    it('shows a person who may not decide the questions, options and answers without controls', async () => {
      const { host, frame, fixture } = await withQuestions([answer('window', 'sunday', 'The office is closed.')], 'viewer');
      const rail = host.querySelector('[data-testid="goal-decisions-rail"]')!;
      expect(rail.querySelector('button, input, textarea')).toBeNull();
      expect(rail.querySelectorAll('[data-testid="dossier-rail-option"]')).toHaveLength(6);
      expect(rail.textContent).toContain('The office is closed.');
      window.dispatchEvent(new MessageEvent('message', { source: frame.contentWindow, data: {
        type: WORKBENCH_DECISION_CHANGE_MESSAGE, responses: [answer('window', 'friday'), answer('old-host', 'week')] } }));
      await fixture.whenStable();
      expect(rail.querySelector('[data-status="marked"]')).toBeNull();
    });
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
