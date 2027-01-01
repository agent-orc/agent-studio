import { studioHint } from '../../../../../testing/studio-hint';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { By } from '@angular/platform-browser';
import { of } from 'rxjs';
import { aroundEach, describe, expect, it, vi } from 'vitest';
import { withStorageValues } from '../../../../../testing/browser-storage';
import {
  WorkbenchDecisionPoint,
  WorkbenchDecisionResponse,
  WorkbenchDocument,
} from '../../../../models/project-docs.model';
import { ModalStackService } from '@studio/ui/services/modal-stack.service';
import { TaskReferenceNavigationService } from '../../../../services/task-reference-navigation.service';
import { TaskService } from '../../../../services/task.service';
import { CliCatalogStore } from '../../../cli';
import { ActionPanelCoordinator } from '../../../../services/action-panel-coordinator.service';
import { WorkbenchDecisionDraftStore } from '../../../dossier-reader';
import { WorkbenchDecisionActionsComponent } from '../workbench-decision-actions/workbench-decision-actions.component';
import { WorkbenchDecisionPanelComponent } from './workbench-decision-panel';
import { decisionOutcomeTone, decisionStageTone } from './workbench-decision-panel.util';

const POINTS: WorkbenchDecisionPoint[] = [{
  id: 'route',
  kind: 'single',
  label: 'Choose the route',
  options: [
    { id: 'direct', label: 'Direct path' },
    { id: 'queue', label: 'Queue first' },
  ],
  commentLabel: 'Optional note',
}];

const RESPONSES: WorkbenchDecisionResponse[] = [{
  decisionId: 'route',
  kind: 'single',
  selectedOptionIds: ['direct'],
  comment: 'Keep the boundary explicit.',
}];

const DOCUMENT: WorkbenchDocument = {
  workbench: {
    id: 'routing-policy',
    key: 'AGT-W48',
    title: 'Routing policy',
    summary: 'Choose the durable routing direction.',
    status: 'active',
    phase: 'decision-ready',
    updatedAtUtc: '2026-07-26T10:00:00Z',
    entryPath: 'docs/operations/routing-policy/index.html',
    valid: true,
    error: null,
    sourceTaskKeys: ['AGT-2300'],
    lifecycleState: 'review-requested',
    decision: null,
    decisionStage: null,
  },
  html: '<h1>Routing policy</h1>',
  branch: 'develop',
  revision: 'a'.repeat(40),
  workingTreeModified: false,
  fingerprint: 'b'.repeat(64),
  revisionCard: {
    available: true, key: 'AGT-2300', jobId: 'routing-concept', title: 'Concept: routing policy',
    lane: '2-ready', mode: 'concept', reason: null,
  },
};

const draftKey = 'atp.workbench-decision-drafts.v1';

describe('WorkbenchDecisionPanelComponent', () => {
  let fixture: ComponentFixture<WorkbenchDecisionPanelComponent>;
  let http: HttpTestingController;
  const createJob = vi.fn(() => of({ id: 'implement-routing-policy' }));
  const getDetailByProject = vi.fn(() => of({
    info: {
      id: 'implement-routing-policy',
      key: 'AGT-2400',
      displayKey: 'AGT-2400',
      taskKey: 'PROJ-001::AGT-2400',
      title: 'Implement Routing policy',
      state: '1-preparation',
    },
  }));
  const getReferenceStatuses = vi.fn(() => of([]));
  const getWatchPaths = vi.fn(() => of([{ name: 'Agent Studio', path: '/tasks/agent-studio' }]));
  const refresh = vi.fn();

  aroundEach(runTest => withStorageValues(sessionStorage, { [draftKey]: null }, () =>
    withStorageValues(localStorage, {
      [draftKey]: null,
      defaultCliType: 'codex',
      'defaultModel:codex': 'gpt-5.6-sol',
      'defaultThinkingLevel:codex': 'high',
      'defaultModel:claude': null,
      'defaultThinkingLevel:claude': null,
    }, runTest)));

  beforeEach(async () => {
    createJob.mockClear();
    getDetailByProject.mockClear();
    getReferenceStatuses.mockClear();
    getWatchPaths.mockClear();
    refresh.mockClear();
    await TestBed.configureTestingModule({
      imports: [WorkbenchDecisionPanelComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        ActionPanelCoordinator,
        {
          provide: TaskService,
          useValue: { createJob, getDetailByProject, getReferenceStatuses, getWatchPaths, refresh },
        },
        {
          provide: TaskReferenceNavigationService,
          useValue: { openTaskKey: vi.fn(() => true) },
        },
      ],
    }).compileComponents();
    fixture = TestBed.createComponent(WorkbenchDecisionPanelComponent);
    fixture.componentRef.setInput('projectName', 'Agent Studio');
    fixture.componentRef.setInput('document', DOCUMENT);
    fixture.componentRef.setInput('decisionPoints', POINTS);
    fixture.componentRef.setInput('responses', RESPONSES);
    fixture.detectChanges();
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  it('returns actions and shows an unchanged round while retaining the rework receipt', () => {
    fixture.componentRef.setInput('document', {
      ...DOCUMENT,
      entryFingerprint: 'a'.repeat(64),
      workbench: { ...DOCUMENT.workbench, decision: {
        outcome: 'rework', state: 'pending', operationId: 'rework-1',
        sourceRevision: DOCUMENT.revision, sourceFingerprint: DOCUMENT.fingerprint,
        sourceEntryFingerprint: 'a'.repeat(64),
        preparedAt: '2026-11-15T10:00:00Z', preparedBy: 'Owner',
        confirmedAt: '2026-11-15T10:00:00Z', confirmedBy: 'Owner',
        decidedAt: null, reason: null, failure: null, spawnedTaskKeys: [],
        responses: RESPONSES, taskDraft: null, revisionTaskKey: 'AGT-2300',
      } },
      revisionRound: { status: 'unchanged', taskKey: 'AGT-2300',
        title: 'Concept: routing policy', queueReason: null, detail: null },
    });
    fixture.detectChanges();

    expect(fixture.nativeElement.querySelector('[data-testid="workbench-decision-receipt"]')).toBeTruthy();
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-decision-revision-round"]')?.textContent)
      .toContain('unchanged');
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-decision-rework"]')).toBeTruthy();
  });

  it('records one answer while leaving another explicitly open and does not create a card', () => {
    const partial = [RESPONSES[0], {
      decisionId: 'proof', kind: 'single', selectedOptionIds: [], comment: null,
    }];
    fixture.componentRef.setInput('decisionPoints', [...POINTS, {
      id: 'proof', kind: 'single', label: 'Choose deletion proof',
      options: [{ id: 'receipt', label: 'Receipt' }], commentLabel: 'Optional note',
    }]);
    fixture.componentRef.setInput('responses', partial);
    fixture.detectChanges();
    const record = fixture.nativeElement.querySelector('[data-testid="workbench-decision-record"]') as HTMLButtonElement;
    expect(record.disabled).toBe(false);
    expect(fixture.nativeElement.textContent).toContain('1 of 2 chosen');
    record.click();
    const prepare = http.expectOne('/api/projects/Agent%20Studio/workbenches/routing-policy/decisions/prepare');
    expect(prepare.request.body).toEqual(expect.objectContaining({ outcome: 'record-only', responses: partial, task: null }));
    const operationId = prepare.request.body.operationId;
    prepare.flush({ success: true, workbenchId: 'routing-policy', operationId, outcome: 'record-only',
      decisionStage: 'prepared', revision: 'c'.repeat(40), fingerprint: 'b'.repeat(64), responses: partial });
    const confirm = http.expectOne('/api/projects/Agent%20Studio/workbenches/routing-policy/decisions/confirm');
    expect(confirm.request.body).toEqual(expect.objectContaining({ outcome: 'record-only',
      responses: partial, spawnedTaskKeys: [], confirmed: true }));
    confirm.flush({ success: true, workbenchId: 'routing-policy', operationId, outcome: 'record-only',
      decisionStage: 'succeeded', revision: 'd'.repeat(40), fingerprint: 'e'.repeat(64), responses: partial });
    expect(createJob).not.toHaveBeenCalled();
  });

  it('saves a fully answered Dossier with its notes without starting a card (AGT-3875)', () => {
    const record = fixture.nativeElement.querySelector('[data-testid="workbench-decision-record"]') as HTMLButtonElement;
    expect(record.textContent).toContain('Save answers');
    expect(record.disabled).toBe(false);
    expect(fixture.nativeElement.textContent).toContain('1 of 1 chosen');
    expect(fixture.nativeElement.textContent).toContain('1 note');
    record.click();
    const prepare = http.expectOne('/api/projects/Agent%20Studio/workbenches/routing-policy/decisions/prepare');
    expect(prepare.request.body).toEqual(expect.objectContaining({ outcome: 'record-only', responses: RESPONSES, task: null }));
    const operationId = prepare.request.body.operationId;
    prepare.flush({ success: true, workbenchId: 'routing-policy', operationId, outcome: 'record-only',
      decisionStage: 'prepared', revision: 'c'.repeat(40), fingerprint: 'b'.repeat(64), responses: RESPONSES });
    const confirm = http.expectOne('/api/projects/Agent%20Studio/workbenches/routing-policy/decisions/confirm');
    expect(confirm.request.body.responses[0].comment).toBe('Keep the boundary explicit.');
    confirm.flush({ success: true, workbenchId: 'routing-policy', operationId, outcome: 'record-only',
      decisionStage: 'succeeded', revision: 'd'.repeat(40), fingerprint: 'e'.repeat(64), responses: RESPONSES });
    expect(createJob).not.toHaveBeenCalled();

    fixture.componentRef.setInput('document', {
      ...DOCUMENT, workbench: { ...DOCUMENT.workbench, recordedResponses: RESPONSES },
    });
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-decision-save-state"]')?.textContent)
      .toContain('Saved in Dossier');
    expect((fixture.nativeElement.querySelector('[data-testid="workbench-decision-record"]') as HTMLButtonElement)
      .disabled).toBe(true);
  });

  it('counts a preselected recommendation as chosen, not confirmed, the same way as the concept card (UI-1)', () => {
    const html = `<section data-decision-id="route" data-decision-kind="single"><h3>Choose the route</h3>
      <label data-option-id="direct"><input type="radio" checked>Direct path</label>
      <label data-option-id="queue"><input type="radio">Queue first</label></section>`;
    const recommended = [{ ...RESPONSES[0], comment: null }];
    fixture.componentRef.setInput('document', { ...DOCUMENT, html });
    fixture.componentRef.setInput('responses', recommended);
    fixture.detectChanges();
    const count = () => fixture.nativeElement.querySelector('[data-testid="workbench-decision-answer-count"]')
      ?.textContent?.replace(/\s+/g, ' ');

    expect(count()).toContain('1 of 1 chosen');
    expect(count()).toContain('0 of 1 confirmed');

    fixture.componentRef.setInput('document', { ...DOCUMENT, html, workbench: { ...DOCUMENT.workbench, recordedResponses: recommended } });
    fixture.detectChanges();
    expect(count()).toContain('1 of 1 confirmed');
  });

  it('marks answers that differ from the saved ones as not saved yet', () => {
    const changed = [{ ...RESPONSES[0], selectedOptionIds: ['queue'] }];
    fixture.componentRef.setInput('document', {
      ...DOCUMENT, workbench: { ...DOCUMENT.workbench, recordedResponses: RESPONSES },
    });
    TestBed.inject(WorkbenchDecisionDraftStore).saveResponses('Agent Studio', 'routing-policy', changed);
    fixture.componentRef.setInput('responses', changed);
    fixture.detectChanges();

    expect(fixture.nativeElement.querySelector('[data-testid="workbench-decision-save-state"]')?.textContent)
      .toContain('Not saved yet');
    expect((fixture.nativeElement.querySelector('[data-testid="workbench-decision-record"]') as HTMLButtonElement)
      .disabled).toBe(false);
  });

  it('closes the combined-task form when another action panel of the view opens (AGT-3875)', () => {
    click('workbench-decision-start');
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-decision-feature-confirmation"]')).not.toBeNull();

    TestBed.inject(ActionPanelCoordinator).claim('concept-promotion');
    fixture.detectChanges();

    expect(fixture.nativeElement.querySelector('[data-testid="workbench-decision-feature-confirmation"]')).toBeNull();
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-decision-start"]')).not.toBeNull();
  });

  it('shows recorded choices after concept acceptance without offering another decision', () => {
    fixture.componentRef.setInput('document', {
      ...DOCUMENT,
      workbench: { ...DOCUMENT.workbench, status: 'decided', phase: 'shaping' },
    });
    fixture.detectChanges();

    const receipt = fixture.nativeElement.querySelector('[data-testid="workbench-decision-receipt"]');
    expect(receipt.textContent).toContain('In implementation · 1 decision point recorded');
    expect(receipt.textContent).toContain('Direct path');
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-decision-start"]')).toBeNull();
  });

  it('prefills a compact feature proposal from inline responses and records the created card', () => {
    click('workbench-decision-start');

    const confirmation = fixture.nativeElement.querySelector(
      '[data-testid="workbench-decision-feature-confirmation"]');
    expect(confirmation.textContent).toContain('Direct path');
    expect(confirmation.querySelector('[data-testid="workbench-decision-combined-note"]')?.textContent)
      .toContain('one combined card');
    const goal = (confirmation.querySelector('[data-testid="workbench-decision-goal"]') as HTMLTextAreaElement).value;
    expect(goal).not.toContain('Recorded decisions');
    const preview = confirmation.querySelector('[data-testid="workbench-decision-prompt-preview"]')?.textContent ?? '';
    expect(preview.split('Direct path').length - 1).toBe(1);
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-decision-draft-notice"]')
      .textContent).toContain('Draft saved');

    click('workbench-decision-confirm');

    const prepare = http.expectOne(
      '/api/projects/Agent%20Studio/workbenches/routing-policy/decisions/prepare');
    expect(prepare.request.body).toEqual(expect.objectContaining({
      outcome: 'feature-spawn',
      expectedRevision: 'a'.repeat(40),
      expectedFingerprint: 'b'.repeat(64),
      actor: 'Operator',
      responses: RESPONSES,
      task: expect.objectContaining({
        title: 'Implement Routing policy',
        chosenOption: 'Choose the route: Direct path. Note: Keep the boundary explicit.',
        relatedTaskKeys: ['AGT-2300'],
        initialLane: '2-ready',
      }),
    }));
    const operationId = prepare.request.body.operationId;
    prepare.flush({
      success: true,
      errorCode: null,
      error: null,
      workbenchId: 'routing-policy',
      operationId,
      outcome: 'feature-spawn',
      decisionStage: 'prepared',
      revision: 'c'.repeat(40),
      fingerprint: 'b'.repeat(64),
      spawnedTaskKeys: [],
      responses: RESPONSES,
      idempotent: false,
    });
    fixture.detectChanges();
    expect(createJob).toHaveBeenCalledWith(expect.objectContaining({
      title: 'Implement Routing policy',
      watchPath: '/tasks/agent-studio',
      targetState: '2-ready',
      cliType: 'codex',
      model: 'gpt-5.6-sol',
      thinkingLevel: 'high',
      taskType: 'feature',
    }));
    expect(getDetailByProject).toHaveBeenCalledWith('implement-routing-policy', 'Agent Studio');
    expect(refresh).toHaveBeenCalled();

    const confirm = http.expectOne(
      '/api/projects/Agent%20Studio/workbenches/routing-policy/decisions/confirm');
    expect(confirm.request.body).toEqual(expect.objectContaining({
      operationId,
      expectedRevision: 'c'.repeat(40),
      expectedFingerprint: 'b'.repeat(64),
      responses: RESPONSES,
      spawnedTaskKeys: ['AGT-2400'],
      cliType: 'codex',
      model: 'gpt-5.6-sol',
      thinkingLevel: 'high',
      confirmed: true,
    }));
    confirm.flush({
      success: true,
      errorCode: null,
      error: null,
      workbenchId: 'routing-policy',
      operationId,
      outcome: 'feature-spawn',
      decisionStage: 'succeeded',
      revision: 'e'.repeat(40),
      fingerprint: 'f'.repeat(64),
      spawnedTaskKeys: ['AGT-2400'],
      responses: RESPONSES,
      idempotent: false,
    });
  });

  it('opens decisions for a published concept Dossier whose phase is still shaping', () => {
    for (const workbench of [
      { status: 'decision-pending' as const, lifecycleState: 'review-requested' as const },
      { status: 'active' as const, lifecycleState: 'review-requested' as const },
    ]) {
      fixture.componentRef.setInput('document', {
        ...DOCUMENT,
        workbench: { ...DOCUMENT.workbench, ...workbench, phase: 'shaping' },
      });
      fixture.detectChanges();

      expect(fixture.nativeElement.querySelector('[data-testid="workbench-decision-gate"]')).toBeNull();
      expect(fixture.nativeElement.querySelector('[data-testid="workbench-decision-start"]'))
        .not.toBeNull();
    }
  });

  it('explains the descriptor states that open decisions for an active shaping Dossier', () => {
    fixture.componentRef.setInput('document', {
      ...DOCUMENT,
      workbench: { ...DOCUMENT.workbench, status: 'active', phase: 'shaping', lifecycleState: 'in-progress' },
    });
    fixture.detectChanges();

    const gate = fixture.nativeElement.querySelector('[data-testid="workbench-decision-gate"]');
    expect(gate.textContent).toContain('status decision-pending or phase decision-ready');
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-decision-start"]')).toBeNull();
  });

  it('renders a persisted archive decision after reload with neutral Decision wording', () => {
    fixture.componentRef.setInput('document', {
      ...DOCUMENT,
      workbench: {
        ...DOCUMENT.workbench,
        status: 'archived',
        lifecycleState: 'done',
        decisionStage: 'archived',
        decision: {
          outcome: 'archive',
          state: 'succeeded',
          operationId: 'workbench-ui-existing',
          sourceRevision: 'a'.repeat(40),
          sourceFingerprint: 'b'.repeat(64),
          preparedAt: '2026-07-26T10:00:00Z',
          preparedBy: 'Robert',
          confirmedAt: '2026-07-26T10:01:00Z',
          confirmedBy: 'Robert',
          decidedAt: '2026-07-26T10:01:00Z',
          reason: 'The experiment disproved the direction.',
          failure: null,
          spawnedTaskKeys: [],
          responses: RESPONSES,
          taskDraft: null,
        },
      },
    });
    fixture.detectChanges();

    const receipt = fixture.nativeElement.querySelector('[data-testid="workbench-decision-receipt"]');
    expect(receipt.textContent).toContain('Archived');
    expect(receipt.querySelector('[data-testid="workbench-decision-outcome"]')?.getAttribute('data-tone')).toBe('neutral');
    expect(receipt.textContent).toContain('The experiment disproved the direction.');
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-decision-confirm"]')).toBeNull();
  });

  it('restores feature fields for the browser session and discards them explicitly', () => {
    click('workbench-decision-start');
    setValue('workbench-decision-title', 'Build the selected direct route');
    setValue('workbench-decision-goal', 'Keep the direct route across navigation.');

    fixture.destroy();
    fixture = TestBed.createComponent(WorkbenchDecisionPanelComponent);
    fixture.componentRef.setInput('projectName', 'Agent Studio');
    fixture.componentRef.setInput('document', DOCUMENT);
    fixture.componentRef.setInput('decisionPoints', POINTS);
    fixture.componentRef.setInput('responses', RESPONSES);
    fixture.detectChanges();

    expect(valueOf('workbench-decision-title')).toBe('Build the selected direct route');
    expect(valueOf('workbench-decision-goal')).toBe('Keep the direct route across navigation.');
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-key-chip"]')).toBeNull();
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-viewer-open-wiki"]')).toBeNull();

    let discarded = 0;
    fixture.componentInstance.draftDiscarded.subscribe(() => discarded += 1);
    click('workbench-decision-discard');
    expect(discarded).toBe(1);
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-decision-draft-notice"]'))
      .toBeNull();
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-decision-title"]'))
      .toBeNull();
  });

  it('offers the shared picker in the inline action bar and requests rework from a partial answer', () => {
    fixture.componentRef.setInput('inline', true);
    fixture.componentRef.setInput('responses', [{
      ...RESPONSES[0], selectedOptionIds: [], comment: 'Move the total higher.',
    }]);
    fixture.detectChanges();

    const start = fixture.nativeElement.querySelector(
      '[data-testid="workbench-decision-start"]') as HTMLButtonElement;
    const rework = fixture.nativeElement.querySelector(
      '[data-testid="workbench-decision-rework"]') as HTMLButtonElement;
    expect(start.disabled).toBe(true);
    expect(rework.disabled).toBe(false);
    rework.click();
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[data-testid="workbench-decision-agent"]'))
      .not.toBeNull();

    const form = fixture.nativeElement.querySelector(
      '[data-testid="workbench-decision-rework-confirmation"]') as HTMLFormElement;
    form.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector(
      '[data-testid="workbench-decision-rework-confirmation"]')).toBeNull();
    expect(fixture.componentInstance.responses()[0].comment).toBe('Move the total higher.');

    click('workbench-decision-rework');
    click('workbench-decision-confirm-rework');
    const prepareRework = http.expectOne(
      '/api/projects/Agent%20Studio/workbenches/routing-policy/decisions/prepare');
    prepareRework.flush({
        success: true, errorCode: null, error: null, workbenchId: 'routing-policy',
        operationId: prepareRework.request.body.operationId, outcome: 'rework',
        decisionStage: 'prepared', revision: 'c'.repeat(40), fingerprint: 'b'.repeat(64),
        spawnedTaskKeys: [], responses: fixture.componentInstance.responses(), idempotent: false,
      });
    const confirm = http.expectOne(
      '/api/projects/Agent%20Studio/workbenches/routing-policy/decisions/confirm');
    expect(confirm.request.body).toEqual(expect.objectContaining({
      outcome: 'rework', cliType: 'codex', model: 'gpt-5.6-sol', thinkingLevel: 'high',
    }));
    expect(confirm.request.body.revisionPrompt).toContain('Move the total higher.');
    confirm.flush({
      success: true, errorCode: null, error: null, workbenchId: 'routing-policy',
      operationId: confirm.request.body.operationId, outcome: 'rework', decisionStage: 'pending',
      revision: 'd'.repeat(40), fingerprint: 'e'.repeat(64), spawnedTaskKeys: [],
      responses: fixture.componentInstance.responses(), idempotent: false,
      revisionRound: { status: 'started', taskKey: 'AGT-2300', title: 'Concept: routing policy',
        queueReason: null, detail: 'The revision round is running.' },
    });
    http.expectNone(request => request.url.includes('/orchestrator/sessions/'));
  });

  it('asks for the revision in the form itself and names the card that runs it', () => {
    fixture.componentRef.setInput('responses', [{ ...RESPONSES[0], comment: null }]);
    fixture.detectChanges();

    const rework = fixture.nativeElement.querySelector(
      '[data-testid="workbench-decision-rework"]') as HTMLButtonElement;
    expect(rework.disabled).toBe(false);
    click('workbench-decision-rework');
    const confirmButton = () => fixture.nativeElement.querySelector(
      '[data-testid="workbench-decision-confirm-rework"]') as HTMLButtonElement;
    expect(confirmButton().disabled).toBe(true);
    const card = fixture.nativeElement.querySelector(
      '[data-testid="workbench-decision-revision-card"]') as HTMLElement;
    expect(card.textContent).toContain('AGT-2300 · Concept: routing policy');
    expect(card.textContent).toContain('Ready');

    setValue('workbench-decision-rework-request', 'Add a privacy section.');
    expect(confirmButton().disabled).toBe(false);
    confirmButton().click();
    fixture.detectChanges();
    const prepare = http.expectOne(
      '/api/projects/Agent%20Studio/workbenches/routing-policy/decisions/prepare');
    expect(prepare.request.body).toEqual(expect.objectContaining({
      outcome: 'rework', request: 'Add a privacy section.',
    }));
    prepare.flush({
      success: true, errorCode: null, error: null, workbenchId: 'routing-policy',
      operationId: prepare.request.body.operationId, outcome: 'rework', decisionStage: 'prepared',
      revision: 'c'.repeat(40), fingerprint: 'b'.repeat(64), spawnedTaskKeys: [],
      responses: fixture.componentInstance.responses(), idempotent: false,
    });
    const confirm = http.expectOne(
      '/api/projects/Agent%20Studio/workbenches/routing-policy/decisions/confirm');
    expect(confirm.request.body.request).toBe('Add a privacy section.');
    expect(confirm.request.body.revisionPrompt).toContain('Owner request:\nAdd a privacy section.');
    expect(confirm.request.body.revisionPrompt).toContain('Choose the route: Direct path');
    const operationId = confirm.request.body.operationId;
    confirm.flush({
      success: true, errorCode: null, error: null, workbenchId: 'routing-policy',
      operationId, outcome: 'rework', decisionStage: 'pending',
      revision: 'd'.repeat(40), fingerprint: 'e'.repeat(64), spawnedTaskKeys: [],
      responses: fixture.componentInstance.responses(), idempotent: false,
      revisionRound: { status: 'queued', taskKey: 'AGT-2300', title: 'Concept: routing policy',
        queueReason: 'project-busy',
        detail: 'Another card holds the project\'s runner slot. The round starts when the slot is free.' },
    });

    fixture.componentRef.setInput('document', {
      ...DOCUMENT,
      workbench: {
        ...DOCUMENT.workbench,
        status: 'decision-pending',
        decision: {
          outcome: 'rework', action: 'rework-requested', state: 'pending', operationId,
          sourceRevision: 'c'.repeat(40), sourceFingerprint: 'b'.repeat(64),
          preparedAt: '2026-11-10T09:00:00Z', preparedBy: 'Operator',
          confirmedAt: '2026-11-10T09:00:00Z', confirmedBy: 'Operator', decidedAt: null,
          reason: null, failure: null, spawnedTaskKeys: [], responses: RESPONSES, taskDraft: null,
          request: 'Add a privacy section.', revisionTaskKey: 'AGT-2300',
        },
      },
    });
    fixture.detectChanges();
    expect(text('workbench-decision-request-receipt')).toContain('Add a privacy section.');
    const round = fixture.nativeElement.querySelector(
      '[data-testid="workbench-decision-revision-round"]') as HTMLElement;
    expect(round.getAttribute('role')).toBe('status');
    expect(round.textContent).toContain('Revision round queued on AGT-2300');
    expect(round.textContent).toContain('runner slot');
  });

  it('marks exactly one primary action in the footer and in each confirmation form (DR-20)', () => {
    fixture.componentRef.setInput('inline', true);
    fixture.componentRef.setInput('responses', RESPONSES);
    fixture.detectChanges();
    const labels = (selector: string) =>
      Array.from(fixture.nativeElement.querySelectorAll(selector) as NodeListOf<HTMLElement>)
        .map(button => button.textContent?.trim());
    const primary = () => labels('.decision-actions__buttons .decision-actions__primary');

    expect(labels('.decision-actions__buttons button'))
      .toEqual(['Request rework', 'Save answers', 'Start one combined task']);
    expect(primary()).toEqual(['Start one combined task']);

    click('workbench-decision-start');
    expect(primary()).toEqual(['Confirm and start']);
    (fixture.nativeElement.querySelector('.decision-actions__buttons button') as HTMLButtonElement).click();
    fixture.detectChanges();

    click('workbench-decision-rework');
    expect(primary()).toEqual(['Confirm rework request']);
  });

  it('explains why no card can run the revision instead of failing silently', () => {
    fixture.componentRef.setInput('document', {
      ...DOCUMENT,
      revisionCard: {
        available: false, key: null, jobId: null, title: null, lane: null, mode: null,
        reason: 'The source concept card AGT-2300 is archived. Restore it to run the revision.',
      },
    });
    fixture.detectChanges();

    const rework = fixture.nativeElement.querySelector(
      '[data-testid="workbench-decision-rework"]') as HTMLButtonElement;
    expect(rework.disabled).toBe(true);
    expect(studioHint(rework.parentElement)).toContain('is archived');
  });

  it('preselects the catalog default model when no default is stored', () => {
    localStorage.removeItem('defaultModel:codex');
    localStorage.removeItem('defaultThinkingLevel:codex');
    const ensure = vi.spyOn(TestBed.inject(CliCatalogStore), 'ensure').mockReturnValue(of([
      { id: 'gpt-5.5', label: 'GPT-5.5', multiplier: null, vendor: 'openai', isDefault: false },
      { id: 'gpt-6-sol', label: 'GPT-6 Sol', multiplier: null, vendor: 'openai', isDefault: true,
        thinkingLevels: ['low', 'medium', 'high'], defaultThinkingLevel: 'medium' },
    ]));
    fixture = TestBed.createComponent(WorkbenchDecisionPanelComponent);
    fixture.componentRef.setInput('projectName', 'Agent Studio');
    fixture.componentRef.setInput('document', DOCUMENT);
    fixture.componentRef.setInput('decisionPoints', POINTS);
    fixture.componentRef.setInput('responses', RESPONSES);
    fixture.detectChanges();

    click('workbench-decision-rework');
    expect(ensure).toHaveBeenCalledWith('codex');
    setValue('workbench-decision-rework-request', 'Add a privacy section.');
    const confirmButton = fixture.nativeElement.querySelector(
      '[data-testid="workbench-decision-confirm-rework"]') as HTMLButtonElement;
    expect(confirmButton.disabled).toBe(false);
    confirmButton.click();
    fixture.detectChanges();
    const prepare = http.expectOne(
      '/api/projects/Agent%20Studio/workbenches/routing-policy/decisions/prepare');
    prepare.flush({
      success: true, errorCode: null, error: null, workbenchId: 'routing-policy',
      operationId: prepare.request.body.operationId, outcome: 'rework', decisionStage: 'prepared',
      revision: 'c'.repeat(40), fingerprint: 'b'.repeat(64), spawnedTaskKeys: [],
      responses: RESPONSES, idempotent: false,
    });
    const confirm = http.expectOne(
      '/api/projects/Agent%20Studio/workbenches/routing-policy/decisions/confirm');
    expect(confirm.request.body).toEqual(expect.objectContaining({
      cliType: 'codex', model: 'gpt-6-sol', thinkingLevel: 'medium',
    }));
    confirm.flush({ success: true, outcome: 'rework', decisionStage: 'pending' });
  });

  it('moves focus into the confirmation form, back to its opener, and onto the receipt (AGT-3829)', async () => {
    document.body.appendChild(fixture.nativeElement);
    // An entry registered earlier, such as a background overlay, must not swallow the form's Escape.
    const background = vi.fn();
    const releaseBackground = TestBed.inject(ModalStackService).push('background-overlay', background);
    try {
      const focused = () => document.activeElement?.getAttribute('data-testid');
      click('workbench-decision-start');
      await fixture.whenStable();
      expect(focused()).toBe('workbench-decision-title');

      const feature = fixture.nativeElement.querySelector(
        '[data-testid="workbench-decision-feature-confirmation"]') as HTMLFormElement;
      feature.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
      fixture.detectChanges();
      await fixture.whenStable();
      expect(focused()).toBe('workbench-decision-start');
      expect(fixture.nativeElement.querySelector(
        '[data-testid="workbench-decision-feature-confirmation"]')).toBeNull();
      expect(background).not.toHaveBeenCalled();

      click('workbench-decision-rework');
      await fixture.whenStable();
      expect(focused()).toBe('workbench-decision-rework-request');
      (fixture.nativeElement.querySelector('[data-testid="workbench-decision-rework-confirmation"] .decision-actions__buttons button[type="button"]') as HTMLButtonElement).click();
      fixture.detectChanges();
      await fixture.whenStable();
      expect(focused()).toBe('workbench-decision-rework');

      click('workbench-decision-start');
      await fixture.whenStable();
      fixture.componentRef.setInput('document', {
        ...DOCUMENT,
        workbench: {
          ...DOCUMENT.workbench,
          status: 'decided',
          decisionStage: 'succeeded',
          decision: {
            outcome: 'feature-spawn', state: 'succeeded', operationId: 'workbench-ui-confirmed',
            sourceRevision: 'a'.repeat(40), sourceFingerprint: 'b'.repeat(64),
            preparedAt: '2026-11-16T10:00:00Z', preparedBy: 'Operator',
            confirmedAt: '2026-11-16T10:01:00Z', confirmedBy: 'Operator', decidedAt: '2026-11-16T10:01:00Z',
            reason: null, failure: null, spawnedTaskKeys: [], responses: RESPONSES, taskDraft: null,
          },
        },
      });
      fixture.detectChanges();
      await fixture.whenStable();
      expect(focused()).toBe('workbench-decision-receipt');
    } finally {
      releaseBackground();
      fixture.nativeElement.remove();
    }
  });

  describe('a Codex concept card with a Claude browser default (AGT-3838)', () => {
    const CODEX_DOCUMENT: WorkbenchDocument = {
      ...DOCUMENT,
      revisionCard: {
        ...DOCUMENT.revisionCard!, cliType: 'codex', model: 'gpt-5-codex', thinkingLevel: 'medium',
      },
    };

    beforeEach(() => {
      localStorage.setItem('defaultCliType', 'claude');
      localStorage.setItem('defaultModel:claude', 'claude-opus-5');
      localStorage.setItem('defaultThinkingLevel:claude', 'high');
      fixture = TestBed.createComponent(WorkbenchDecisionPanelComponent);
      fixture.componentRef.setInput('projectName', 'Agent Studio');
      fixture.componentRef.setInput('document', CODEX_DOCUMENT);
      fixture.componentRef.setInput('decisionPoints', POINTS);
      fixture.componentRef.setInput('responses', RESPONSES);
      fixture.detectChanges();
    });

    it('preselects the card route and confirms the round on it', () => {
      click('workbench-decision-rework');
      const actions = actionsComponent();
      expect([actions.cliType(), actions.model(), actions.thinkingLevel()])
        .toEqual(['codex', 'gpt-5-codex', 'medium']);
      expect(present('workbench-decision-route-change')).toBe(false);
      expect(text('workbench-decision-route-kept')).toContain('AGT-2300');

      const confirm = confirmRework();
      expect(confirm.request.body).toEqual(expect.objectContaining({
        cliType: 'codex', model: 'gpt-5-codex', thinkingLevel: 'medium',
      }));
      confirm.flush({ success: true, outcome: 'rework', decisionStage: 'pending' });
    });

    it('shows a chosen route change before confirmation and in the receipt', () => {
      click('workbench-decision-rework');
      actionsComponent().updateAgent({ cliType: 'claude', model: 'claude-opus-5', thinkingLevel: 'high' });
      fixture.detectChanges();
      const change = text('workbench-decision-route-change');
      expect(change).toContain('from codex · gpt-5-codex · medium');
      expect(change).toContain('to claude · claude-opus-5 · high');

      const confirm = confirmRework();
      expect(confirm.request.body).toEqual(expect.objectContaining({
        cliType: 'claude', model: 'claude-opus-5', thinkingLevel: 'high',
      }));
      const operationId = confirm.request.body.operationId;
      confirm.flush({ success: true, outcome: 'rework', decisionStage: 'pending' });

      fixture.componentRef.setInput('document', {
        ...CODEX_DOCUMENT,
        workbench: {
          ...CODEX_DOCUMENT.workbench,
          status: 'decision-pending',
          decision: {
            outcome: 'rework', action: 'rework-requested', state: 'pending', operationId,
            sourceRevision: 'c'.repeat(40), sourceFingerprint: 'b'.repeat(64),
            preparedAt: '2026-11-15T09:00:00Z', preparedBy: 'Operator',
            confirmedAt: '2026-11-15T09:00:00Z', confirmedBy: 'Operator', decidedAt: null,
            reason: null, failure: null, spawnedTaskKeys: [], responses: RESPONSES, taskDraft: null,
            cliType: 'claude', model: 'claude-opus-5', thinkingLevel: 'high',
            request: 'Add a privacy section.', revisionTaskKey: 'AGT-2300',
            routeChangedFrom: { cliType: 'codex', model: 'gpt-5-codex', thinkingLevel: 'medium' },
          },
        },
      });
      fixture.detectChanges();
      expect(text('workbench-decision-route-change-receipt')).toContain(
        'Agent changed from codex · gpt-5-codex · medium to claude · claude-opus-5 · high');
    });

    it('shows a refused rework route as requested, without claiming a route change', () => {
      fixture.componentRef.setInput('document', {
        ...CODEX_DOCUMENT,
        revisionRound: { status: 'failed', taskKey: 'AGT-2300', title: 'Concept: routing policy',
          queueReason: null, detail: 'Continue was refused before admission.' },
        workbench: {
          ...CODEX_DOCUMENT.workbench,
          status: 'decision-pending',
          decision: {
            outcome: 'rework', action: 'rework-requested', state: 'pending', operationId: 'refused-round',
            sourceRevision: 'c'.repeat(40), sourceFingerprint: 'b'.repeat(64),
            preparedAt: '2026-11-15T09:00:00Z', preparedBy: 'Operator',
            confirmedAt: '2026-11-15T09:00:00Z', confirmedBy: 'Operator', decidedAt: null,
            reason: null, failure: null, spawnedTaskKeys: [], responses: RESPONSES, taskDraft: null,
            cliType: 'claude', model: 'claude-opus-5', thinkingLevel: 'high',
            request: 'Add a privacy section.', revisionTaskKey: 'AGT-2300',
          },
        },
      });
      fixture.detectChanges();
      expect(text('workbench-decision-agent-receipt')).toContain('claude · claude-opus-5 · high');
      expect(fixture.nativeElement.querySelector('[data-testid="workbench-decision-route-change-receipt"]'))
        .toBeNull();
      expect(text('workbench-decision-revision-round')).toContain('Continue was refused before admission.');
    });

    it('returns to the browser default for a combined task after a cancelled rework', () => {
      click('workbench-decision-rework');
      expect(actionsComponent().cliType()).toBe('codex');
      const form = fixture.nativeElement.querySelector(
        '[data-testid="workbench-decision-rework-confirmation"]') as HTMLFormElement;
      form.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
      fixture.detectChanges();
      const actions = actionsComponent();
      expect([actions.cliType(), actions.model(), actions.thinkingLevel()])
        .toEqual(['claude', 'claude-opus-5', 'high']);
    });

    function confirmRework() {
      setValue('workbench-decision-rework-request', 'Add a privacy section.');
      click('workbench-decision-confirm-rework');
      const prepare = http.expectOne(
        '/api/projects/Agent%20Studio/workbenches/routing-policy/decisions/prepare');
      prepare.flush({
        success: true, errorCode: null, error: null, workbenchId: 'routing-policy',
        operationId: prepare.request.body.operationId, outcome: 'rework', decisionStage: 'prepared',
        revision: 'c'.repeat(40), fingerprint: 'b'.repeat(64), spawnedTaskKeys: [],
        responses: RESPONSES, idempotent: false,
      });
      return http.expectOne(
        '/api/projects/Agent%20Studio/workbenches/routing-policy/decisions/confirm');
    }
  });

  function actionsComponent(): WorkbenchDecisionActionsComponent {
    return fixture.debugElement.query(By.directive(WorkbenchDecisionActionsComponent)).componentInstance;
  }

  function present(testId: string): boolean {
    return fixture.nativeElement.querySelector(`[data-testid="${testId}"]`) !== null;
  }

  function click(testId: string): void {
    (fixture.nativeElement.querySelector(`[data-testid="${testId}"]`) as HTMLButtonElement).click();
    fixture.detectChanges();
  }

  function setValue(testId: string, value: string): void {
    const field = fixture.nativeElement.querySelector(`[data-testid="${testId}"]`) as HTMLInputElement;
    field.value = value;
    field.dispatchEvent(new Event('input'));
    fixture.detectChanges();
  }

  function valueOf(testId: string): string {
    return (fixture.nativeElement.querySelector(
      `[data-testid="${testId}"]`,
    ) as HTMLInputElement).value;
  }

  function text(testId: string): string {
    return (fixture.nativeElement.querySelector(`[data-testid="${testId}"]`) as HTMLElement)
      .textContent ?? '';
  }
});

describe('decision panel status tones', () => {
  it('maps decision stages and outcomes to tones', () => {
    expect(decisionStageTone('prepared', false)).toBe('info');
    expect(decisionStageTone('pending', false)).toBe('running');
    expect(decisionStageTone('failed', false)).toBe('danger');
    expect(decisionStageTone('succeeded', false)).toBe('success');
    expect(decisionStageTone('archived', false)).toBe('neutral');
    expect(decisionStageTone(null, false)).toBe('info');
    expect(decisionStageTone('failed', true)).toBe('success');
    expect(decisionStageTone('later', false)).toBe('neutral');
    expect(decisionOutcomeTone('feature-spawn')).toBe('success');
    expect(decisionOutcomeTone('archive')).toBe('neutral');
    expect(decisionOutcomeTone('rework')).toBe('success');
    expect(decisionOutcomeTone('rework', 'succeeded')).toBe('success');
    expect(decisionOutcomeTone('rework', 'failed')).toBe('danger');
    expect(decisionOutcomeTone('feature-spawn', 'pending')).toBe('running');
    expect(decisionOutcomeTone(null)).toBe('neutral');
  });
});
