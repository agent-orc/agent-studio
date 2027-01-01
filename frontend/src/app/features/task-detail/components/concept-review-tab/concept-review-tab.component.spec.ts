import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { aroundEach, describe, expect, it, vi } from 'vitest';
import { withStorageValues } from '../../../../../testing/browser-storage';
import { of, throwError } from 'rxjs';
import { NotificationService } from '@studio/ui/services/notification.service';
import { ConceptReviewTabComponent } from './concept-review-tab.component';
import { TaskService } from '../../../../services/task.service';
import { ProjectDocsService } from '../../../../services/project-docs.service';
import { WorkbenchDecisionStore } from '../../../../services/workbench-decision.store';
import { TaskState, type TaskInfo } from '../../../../models/task.model';
import type { WorkbenchDecisionResponse, WorkbenchDocument } from '../../../../models/project-docs.model';

/** The browser drafts of every Dossier; each test starts without any and leaves none behind. */
const DRAFTS = 'atp.workbench-decision-drafts.v1';

const HTML = `<!DOCTYPE html><html><body><h1>Export retention</h1>
  <p>Rendered exports are copies of customer data.</p>
  <section data-decision-id="window" data-decision-kind="single" data-decision-label="Retention window">
    <label data-option-id="window-7"><input type="radio">7 days</label>
    <label data-option-id="window-30"><input type="radio" checked>30 days</label>
  </section></body></html>`;

function document(recorded: WorkbenchDecisionResponse[] = []): WorkbenchDocument {
  return {
    workbench: {
      id: 'export-retention', key: 'DEMO-W2', title: 'Export retention', entryPath: 'docs/export-retention/index.html',
      decisionEntries: [{ id: 'ER-D1', decisionId: 'window', title: 'Retention window', question: 'Which window is the default?',
        options: { 'window-7': '7 days', 'window-30': '30 days' }, recommended: 'window-30',
        recommendation: '30 days', rationale: 'Monthly reports.', status: 'open' }],
      recordedResponses: recorded,
    },
    html: HTML, branch: 'main', revision: 'a'.repeat(40), workingTreeModified: false, fingerprint: 'f'.repeat(64),
  } as unknown as WorkbenchDocument;
}

function card(state: string = TaskState.HumanReview): TaskInfo {
  return {
    id: 'concept-card', taskKey: 'demo::concept-card', key: 'DEMO-40', state, mode: 'concept', projectName: 'Demo App',
    watchPath: '/workspace/demo', dossier: { path: 'docs/export-retention/index.html' },
    tokenSummary: { estimatedApiCostUsd: 1.4234 },
  } as unknown as TaskInfo;
}

async function mount(info: TaskInfo, documents: WorkbenchDocument[]) {
  const reads = [...documents];
  const docs = {
    getWorkbenchOverview: vi.fn(() => of({ items: [{ projectName: 'Demo App',
      workbench: { id: 'export-retention', entryPath: 'docs/export-retention/index.html' } }] })),
    getWorkbench: vi.fn(() => of(reads.length > 1 ? reads.shift()! : reads[0])),
    getWorkbenchPreviews: vi.fn(() => of({ workbenchId: 'export-retention', folder: 'docs/export-retention', items: [] })),
  };
  const decisions = { recordChoices: vi.fn(() => of({ success: true })) };
  const tasks = {
    continueJob: vi.fn(() => of({ status: 'started' })),
    getPromoteConcept: vi.fn(() => of({ items: [{ title: 'Implement the window' }], promoted: [] })),
    promoteConcept: vi.fn(() => of({ created: [{ jobId: 'impl', taskKey: 'DEMO-41', title: 'Implement the window' }] })),
    acceptHumanReview: vi.fn(() => of({ decision: 'accepted', state: TaskState.Completed })),
  };
  await TestBed.configureTestingModule({
    imports: [ConceptReviewTabComponent],
    providers: [
      provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([]),
      { provide: TaskService, useValue: tasks },
      { provide: ProjectDocsService, useValue: docs },
      { provide: WorkbenchDecisionStore, useValue: decisions },
      { provide: NotificationService, useValue: { success: vi.fn(), warning: vi.fn() } },
    ],
  }).compileComponents();
  const fixture = TestBed.createComponent(ConceptReviewTabComponent);
  fixture.componentRef.setInput('job', info);
  fixture.detectChanges();
  await fixture.whenStable();
  fixture.detectChanges();
  return { fixture, host: fixture.nativeElement as HTMLElement, docs, decisions, tasks };
}

const DECIDED: WorkbenchDecisionResponse[] = [{ decisionId: 'window', kind: 'single', selectedOptionIds: ['window-30'], comment: null }];

const text = (host: HTMLElement, testId: string) =>
  host.querySelector(`[data-testid="${testId}"]`)?.textContent?.replace(/\s+/g, ' ').trim() ?? '';

describe('ConceptReviewTabComponent', () => {
  aroundEach(runTest => withStorageValues(sessionStorage, { [DRAFTS]: null }, () =>
    withStorageValues(localStorage, { [DRAFTS]: null }, runTest)));

  it('opens the report in the shared workspace, with no text extract and approval closed while 0 of 1 is confirmed', async () => {
    const { host } = await mount(card(), [document()]);

    expect(host.querySelector('[data-testid="dossier-report-workspace"]')).not.toBeNull();
    expect(host.querySelector('[data-testid="dossier-report-frame"]')).not.toBeNull();
    expect(host.querySelector('[data-testid="concept-paragraph"]')).toBeNull();
    expect(host.textContent).not.toContain('Delivered document');
    expect(host.querySelectorAll('[data-testid="dossier-rail-item"]')).toHaveLength(1);
    expect(text(host, 'dossier-rail-recommendation')).toContain('30 days');
    expect(text(host, 'concept-review-summary')).toContain('0 of 1 decisions confirmed');
    expect(text(host, 'concept-review-cost')).toBe('$1.42');
    expect(text(host, 'concept-review-decider')).toBe('Owner confirms');
    expect((host.querySelector('[data-testid="concept-review-approve"]') as HTMLButtonElement).disabled).toBe(true);
  });

  it('confirms a decision through the workbench routes as the owner and reads the Dossier again', async () => {
    const { fixture, host, decisions, docs } = await mount(card(), [document(), document(DECIDED)]);

    (host.querySelector('[data-testid="dossier-rail-confirm"]') as HTMLButtonElement).click();
    await fixture.whenStable();
    fixture.detectChanges();

    expect(decisions.recordChoices).toHaveBeenCalledWith('Demo App', 'export-retention', expect.objectContaining({
      outcome: 'record-only', actor: 'Owner', expectedRevision: 'a'.repeat(40),
      responses: [{ decisionId: 'window', kind: 'single', selectedOptionIds: ['window-30'], comment: null }],
    }));
    expect(docs.getWorkbench).toHaveBeenCalledTimes(2);
    expect(host.querySelector('[data-testid="dossier-rail-item"]')?.getAttribute('data-status')).toBe('confirmed');
    expect(text(host, 'concept-review-summary')).toContain('1 of 1 decisions confirmed');
    expect((host.querySelector('[data-testid="concept-review-approve"]') as HTMLButtonElement).disabled).toBe(false);
  });

  it('sends every section comment as one concept follow-up round', async () => {
    const { fixture, host, tasks } = await mount(card(), [document()]);

    const input = host.querySelector('[data-testid="concept-comment-input"]') as HTMLTextAreaElement;
    input.value = 'Name the data classes.';
    input.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    (host.querySelector('[data-testid="concept-comment-add"]') as HTMLButtonElement).click();
    fixture.detectChanges();
    (host.querySelector('[data-testid="concept-review-send-comments"]') as HTMLButtonElement).click();
    fixture.detectChanges();

    expect(tasks.continueJob).toHaveBeenCalledTimes(1);
    const [jobId, prompt, watchPath, , , , , modeOverride] = tasks.continueJob.mock.calls[0] as unknown as unknown[];
    expect([jobId, watchPath, modeOverride]).toEqual(['concept-card', '/workspace/demo', 'concept']);
    expect(prompt).toContain('Section: the whole document\n\nComment: Name the data classes.');
    expect(host.querySelectorAll('[data-testid="concept-comment"]')).toHaveLength(0);
  });

  it('approves once: creates the implementation cards, then accepts with the decisions in the reason', async () => {
    const { fixture, host, tasks } = await mount(card(), [document(DECIDED)]);
    const approve = () => (host.querySelector('[data-testid="concept-review-approve"]') as HTMLButtonElement | null);

    expect(approve()?.disabled).toBe(false);
    approve()!.click();
    await fixture.whenStable();
    fixture.detectChanges();

    expect(tasks.promoteConcept).toHaveBeenCalledWith('concept-card', [], '/workspace/demo');
    expect(tasks.acceptHumanReview).toHaveBeenCalledWith('concept-card', '/workspace/demo',
      'Concept approved on the card by the owner. Workbench decision DEMO-W2: window=window-30. Implementation cards: DEMO-41.');
    expect(text(host, 'concept-review-approved')).toContain('DEMO-41');
    expect(approve()).toBeNull();
    expect(tasks.promoteConcept).toHaveBeenCalledTimes(1);
  });

  it('does not accept the card when the cards cannot be created', async () => {
    const { fixture, host, tasks } = await mount(card(), [document(DECIDED)]);
    tasks.promoteConcept.mockReturnValueOnce(throwError(() =>
      ({ error: { error: 'concept-promotion-incomplete', message: 'Slice 2 failed.' } })));

    (host.querySelector('[data-testid="concept-review-approve"]') as HTMLButtonElement).click();
    await fixture.whenStable();
    fixture.detectChanges();

    expect(tasks.acceptHumanReview).not.toHaveBeenCalled();
    expect(text(host, 'concept-review-error')).toContain('Slice 2 failed.');
  });

  it('locks the decisions and comments outside Human review', async () => {
    const { fixture, host } = await mount(card(TaskState.Completed), [document(DECIDED)]);

    expect((host.querySelector('[data-testid="concept-review-approve"]') as HTMLButtonElement).disabled).toBe(true);
    expect(host.querySelector<HTMLButtonElement>('[data-testid="dossier-rail-add"]')!.disabled).toBe(true);
    host.querySelector<HTMLButtonElement>('[data-testid="dossier-rail-toggle"]')!.click();
    fixture.detectChanges();
    expect(host.querySelector<HTMLFieldSetElement>('[data-testid="dossier-rail-item"] fieldset')!.disabled).toBe(true);
    expect((host.querySelector('[data-testid="concept-comment-input"]') as HTMLTextAreaElement).disabled).toBe(true);
  });
});
