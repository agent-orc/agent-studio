import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { aroundEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { withStorageValues } from '../../../../testing/browser-storage';
import { of } from 'rxjs';
import type { WorkbenchDocument } from '../../../models/project-docs.model';
import { WorkbenchDecisionStore } from '../../../services/workbench-decision.store';
import { DossierDecisionStateStore } from './dossier-decision-state.store';
import { WorkbenchDecisionDraftStore } from './workbench-decision-draft.store';

/** The browser drafts of every Dossier; each test starts without any and leaves none behind. */
const DRAFTS = 'atp.workbench-decision-drafts.v1';

const HTML = `<section data-decision-id="window" data-decision-kind="single" data-decision-label="Retention window">
  <label data-option-id="window-7"><input type="radio">7 days</label>
  <label data-option-id="window-30"><input type="radio" checked>30 days</label></section>`;

const DOCUMENT = {
  workbench: {
    id: 'export-retention', title: 'Export retention', entryPath: 'docs/export-retention/index.html', entryFormat: 'html',
    decisionEntries: [
      { id: 'ER-D1', decisionId: 'window', title: 'Retention window', question: 'Which window?',
        options: { 'window-7': '7 days', 'window-30': '30 days' }, recommended: 'window-30', status: 'open' },
      { id: 'ER-D2', title: 'Deletion proof', question: 'Proof?', options: { A: 'Receipt', B: 'None' }, recommended: 'A', status: 'open' },
    ],
    recordedResponses: [],
  },
  html: HTML, branch: 'main', revision: 'a'.repeat(40), workingTreeModified: false, fingerprint: 'f'.repeat(64),
} as unknown as WorkbenchDocument;

describe('DossierDecisionStateStore', () => {
  let store: DossierDecisionStateStore;
  let drafts: WorkbenchDecisionDraftStore;
  const recordChoices = vi.fn(() => of({ success: true }));

  aroundEach(runTest => withStorageValues(sessionStorage, { [DRAFTS]: null }, () =>
    withStorageValues(localStorage, { [DRAFTS]: null }, runTest)));

  beforeEach(() => {
    recordChoices.mockClear();
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({
      providers: [provideZonelessChangeDetection(), { provide: WorkbenchDecisionStore, useValue: { recordChoices } }],
    });
    store = TestBed.inject(DossierDecisionStateStore);
    drafts = TestBed.inject(WorkbenchDecisionDraftStore);
  });

  it('keeps inline answers in the Documents draft set and rail-only answers apart', () => {
    store.mark('Demo App', DOCUMENT, 'ER-D2', ['B']);

    const draft = drafts.draft('Demo App', 'export-retention')!;
    expect(draft.responses).toEqual([{ decisionId: 'window', kind: 'single', selectedOptionIds: ['window-30'], comment: null }]);
    expect(draft.extraResponses).toEqual([{ decisionId: 'ER-D2', kind: 'single', selectedOptionIds: ['B'], comment: null }]);
    expect(store.states('Demo App', DOCUMENT).map(item => item.status)).toEqual(['open', 'marked']);
  });

  it('takes a report change only when it matches the inline markup and keeps the rail-only answers', () => {
    store.mark('Demo App', DOCUMENT, 'ER-D2', ['B']);

    expect(store.fromReport('Demo App', DOCUMENT, [{ decisionId: 'other', kind: 'single', selectedOptionIds: [], comment: null }])).toBeNull();
    expect(store.fromReport('Demo App', DOCUMENT,
      [{ decisionId: 'window', kind: 'single', selectedOptionIds: ['window-7'], comment: 'Short.' }])).not.toBeNull();

    expect(store.states('Demo App', DOCUMENT).map(item => [item.questionId, item.status, item.choice, item.note])).toEqual([
      ['window', 'marked', ['window-7'], 'Short.'],
      ['ER-D2', 'marked', ['B'], null],
    ]);
  });

  it('confirms the given questions through the workbench routes with the whole answer set', () => {
    store.mark('Demo App', DOCUMENT, 'window', ['window-7']);
    store.confirm('Demo App', DOCUMENT, ['window'], 'Owner').subscribe();

    expect(recordChoices).toHaveBeenCalledWith('Demo App', 'export-retention', expect.objectContaining({
      outcome: 'record-only', actor: 'Owner', expectedRevision: 'a'.repeat(40), expectedFingerprint: 'f'.repeat(64),
      responses: [{ decisionId: 'window', kind: 'single', selectedOptionIds: ['window-7'], comment: null }],
    }));
  });

  it('keeps the recorded comment, takes a paragraph below it and never the edited text of the report', () => {
    const recorded = { ...DOCUMENT, workbench: { ...DOCUMENT.workbench, recordedResponses: [
      { decisionId: 'window', kind: 'single', selectedOptionIds: ['window-7'], comment: 'First.' }] } } as unknown as WorkbenchDocument;
    const published = (comment: string | null) => [{ decisionId: 'window', kind: 'single', selectedOptionIds: ['window-7'], comment }];

    store.fromReport('Demo App', recorded, published('Fir'));
    expect(store.states('Demo App', recorded)[0]).toMatchObject({ status: 'confirmed', note: 'First.', ownNote: null });
    store.fromReport('Demo App', recorded, published('First.\nSecond.'));
    expect(store.states('Demo App', recorded)[0]).toMatchObject({ status: 'marked', note: 'First.\n\nSecond.', ownNote: 'Second.' });

    recordChoices.mockReturnValueOnce(of({ success: true, responses: published('First.\n\nAda:\nThird.') }) as never);
    store.addNote('Demo App', recorded, 'window', 'Third.', 'Ada').subscribe();
    expect(recordChoices).toHaveBeenCalledWith('Demo App', 'export-retention', expect.objectContaining({
      actor: 'Ada', responses: [{ decisionId: 'window', kind: 'single', selectedOptionIds: ['window-7'], comment: 'First.\n\nThird.' }] }));
    // The draft holds what was recorded, so Documents does not call it unsaved.
    expect(drafts.draft('Demo App', 'export-retention')!.responses[0].comment).toBe('First.\n\nAda:\nThird.');
  });

  it('keeps a comment from the rail when the report has no comment field for the question', () => {
    store.note('Demo App', DOCUMENT, 'window', 'Because.');
    store.fromReport('Demo App', DOCUMENT, [{ decisionId: 'window', kind: 'single', selectedOptionIds: ['window-7'], comment: null }]);
    expect(store.states('Demo App', DOCUMENT)[0]).toMatchObject({ choice: ['window-7'], note: 'Because.' });
  });
});
