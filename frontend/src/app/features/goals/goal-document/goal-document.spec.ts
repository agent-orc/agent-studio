import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { By } from '@angular/platform-browser';
import { of, throwError } from 'rxjs';
import { NotificationService } from '@studio/ui/services/notification.service';
import { withStorageValues } from '../../../../testing/browser-storage';
import type { WorkbenchDocument } from '../../../models/project-docs.model';
import { AuthSessionState } from '../../../services/auth.service';
import { WORKBENCH_DECISION_CHANGE_MESSAGE, WORKBENCH_DECISION_HYDRATE_MESSAGE } from '../../../services/sandboxed-html.util';
import { WorkbenchDecisionStore } from '../../../services/workbench-decision.store';
import { DossierReportFrameComponent } from '../../dossier-reader';
import { exampleDecisionDocument, examplePage, examplePageDocument, exampleProgressDocument } from '../testing/goal-page.fixture';
import { GoalDocumentComponent } from './goal-document';

const URL = `/api/projects/PROJ-002/workbenches/${examplePage.id}`;
const DRAFTS = 'atp.workbench-decision-drafts.v1';

describe('GoalDocumentComponent', () => {
  aroundEach(runTest => withStorageValues(sessionStorage, { [DRAFTS]: null }, () => withStorageValues(localStorage, { [DRAFTS]: null }, runTest)));
  const recordChoices = vi.fn();

  async function mount(document: WorkbenchDocument = exampleDecisionDocument(), role = 'owner') {
    recordChoices.mockReset().mockReturnValue(of({ success: true }));
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
      { provide: WorkbenchDecisionStore, useValue: { recordChoices } },
      { provide: NotificationService, useValue: { success: vi.fn() } }] });
    TestBed.inject(AuthSessionState).status.set({ profile: 'networked', bootstrapRequired: false, authenticated: true,
      user: { id: role, role, displayName: 'Ada Owner' } } as never);
    const fixture = TestBed.createComponent(GoalDocumentComponent);
    fixture.componentRef.setInput('projectId', 'PROJ-002');
    fixture.componentRef.setInput('documentId', examplePage.id);
    fixture.componentRef.setInput('documentTitle', examplePage.title);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne(URL).flush(document);
    await fixture.whenStable();
    const host = fixture.nativeElement as HTMLElement;
    const row = (id: string) => host.querySelector<HTMLElement>(`[data-question-id="${id}"]`)!;
    const option = (id: string, key: string) => row(id).querySelector<HTMLInputElement>(`[data-option-id="${key}"] input`)!;
    return { fixture, http, host, row, option };
  }

  it('shows the decisions above the document, open ones first', async () => {
    const { host } = await mount();
    const decisions = host.querySelector('[data-testid="goal-decisions"]')!;
    expect(decisions.nextElementSibling!.getAttribute('data-testid')).toBe('goal-document');
    expect(Array.from(host.querySelectorAll<HTMLElement>('[data-testid="dossier-rail-item"]'), item => item.dataset['questionId']))
      .toEqual(['window', 'old-server', 'backup']);
  });

  it('shows no decisions for a document without questions', async () => {
    const { host } = await mount(examplePageDocument());
    expect(host.querySelector('[data-testid="goal-decisions"]')).toBeNull();
  });

  it('shows a choice of the document in the rail and the other way round', async () => {
    const { fixture, host, row, option } = await mount();
    const frame = host.querySelector<HTMLIFrameElement>('[data-testid="dossier-report-frame"]')!;
    const post = vi.spyOn(frame.contentWindow!, 'postMessage');
    const answers = (window: string) => [['backup', 'nightly'], ['window', window], ['old-server', 'keep']]
      .map(([decisionId, id]) => ({ decisionId, kind: 'single', selectedOptionIds: [id],
        comment: decisionId === 'backup' ? 'One day of edits is a loss we can explain.' : null }));
    const report = fixture.debugElement.query(By.directive(DossierReportFrameComponent)).componentInstance as DossierReportFrameComponent;
    report.onFrameMessage({ source: frame.contentWindow, data: { type: WORKBENCH_DECISION_CHANGE_MESSAGE, responses: answers('weekday') } } as unknown as MessageEvent);
    await fixture.whenStable();
    expect(row('window').dataset['status']).toBe('marked');
    expect(option('window', 'weekday').checked).toBe(true);

    option('window', 'weekend').click();
    await fixture.whenStable();
    expect(post).toHaveBeenLastCalledWith({ type: WORKBENCH_DECISION_HYDRATE_MESSAGE, readonly: false, responses: answers('weekend') }, '*');
  });

  it('confirms marked answers with the name of the person, reads the document again and leaves the rest open', async () => {
    const { fixture, http, host, row, option } = await mount();
    const answered = vi.fn();
    fixture.componentInstance.answered.subscribe(answered);
    option('window', 'weekday').click();
    await fixture.whenStable();
    row('window').querySelector<HTMLButtonElement>('[data-testid="dossier-rail-confirm"]')!.click();
    expect(recordChoices).toHaveBeenCalledWith('PROJ-002', examplePage.id, expect.objectContaining({ actor: 'Ada Owner', outcome: 'record-only' }));
    expect(recordChoices.mock.calls[0][2].responses.map((response: { decisionId: string }) => response.decisionId)).toEqual(['backup', 'window']);
    await fixture.whenStable();
    // The document stays on the screen while it is read again, and takes no change meanwhile.
    expect(host.querySelector('[data-testid="dossier-report-frame"]')).not.toBeNull();
    expect(option('old-server', 'keep').matches(':disabled')).toBe(true);
    http.expectOne(URL).flush(exampleDecisionDocument([{ decisionId: 'window', kind: 'single', selectedOptionIds: ['weekday'], comment: null }]));
    await fixture.whenStable();
    expect([row('window').dataset['status'], row('old-server').dataset['status']]).toEqual(['confirmed', 'open']);
    expect(answered).toHaveBeenCalledOnce();
  });

  it('shows what the answer did to its cards, also after the document is read again', async () => {
    const { fixture, http, row, option } = await mount();
    recordChoices.mockReturnValue(of({ success: true, cardStarts: { movesAllowed: true, message: null, answers: [{
      decisionId: 'window', title: 'Window', optionIds: ['weekday'],
      cards: [{ key: 'AGT-12', title: 'Move the site', lane: '2-ready', status: 'started' }] }] } }));
    option('window', 'weekday').click();
    await fixture.whenStable();
    row('window').querySelector<HTMLButtonElement>('[data-testid="dossier-rail-confirm"]')!.click();
    http.expectOne(URL).flush(exampleDecisionDocument([{ decisionId: 'window', kind: 'single', selectedOptionIds: ['weekday'], comment: null }]));
    await fixture.whenStable();
    expect(row('window').dataset['status']).toBe('confirmed');
    expect(row('window').querySelector('[data-testid="dossier-rail-card-result"]')!.textContent).toContain('AGT-12 Move the site');
  });

  it('says why an answer was refused', async () => {
    const { fixture, http, host, row, option } = await mount();
    recordChoices.mockReturnValue(throwError(() => ({ error: { error: 'The document changed.' } })));
    option('window', 'weekday').click();
    await fixture.whenStable();
    row('window').querySelector<HTMLButtonElement>('[data-testid="dossier-rail-confirm"]')!.click();
    http.expectOne(URL).flush(exampleDecisionDocument());
    await fixture.whenStable();
    expect(host.querySelector('[data-testid="goal-decisions-error"]')!.textContent).toBe('The document changed.');
    expect(option('window', 'weekday').checked).toBe(true);
  });

  it('shows question, options and answers without controls to a person who may not decide', async () => {
    const { host, row } = await mount(exampleDecisionDocument(), 'viewer');
    const decisions = host.querySelector('[data-testid="goal-decisions"]')!;
    expect(decisions.querySelectorAll('button, input, textarea')).toHaveLength(0);
    expect(row('backup').querySelector('[data-testid="dossier-rail-chosen"]')!.closest('li')!.textContent).toContain('Every night');
    expect(row('window').querySelectorAll('[data-testid="dossier-rail-answer"]')).toHaveLength(2);
    expect(decisions.querySelector('[data-testid="dossier-rail-notice"]')!.textContent).toContain('The Owner decides.');
  });

  it('takes no answer for a closed document', async () => {
    const document = exampleDecisionDocument();
    document.workbench.status = 'decided';
    const { host } = await mount(document);
    expect(host.querySelector('[data-testid="goal-decisions"]')!.querySelectorAll('button, input, textarea')).toHaveLength(0);
    expect(host.querySelector('[data-testid="dossier-rail-notice"]')!.textContent).toContain('closed');
  });

  it('counts the answers above the decisions and names who plans an answer without cards', async () => {
    const { fixture, host, row } = await mount(exampleProgressDocument());
    const counts = host.querySelector('[data-testid="goal-decision-counts"]')!;
    expect(counts.textContent).toBe('4 decided, 1 in work, 1 live');
    expect(counts.nextElementSibling!.localName).toBe('app-dossier-decision-rail');
    expect(row('old-server').querySelector('app-dossier-decision-progress')).toBeNull();
    const words = () => row('readers').querySelector('[data-testid="decision-progress-no-card"]')!.textContent;
    expect(words()).toBe('No card yet. Harper plans it.');
    fixture.componentRef.setInput('planner', 'Mira');
    fixture.detectChanges();
    expect(words()).toBe('No card yet. Mira plans it.');
  });
});
