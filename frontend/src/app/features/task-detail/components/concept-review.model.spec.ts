import { describe, expect, it } from 'vitest';
import type { DocumentDecisionEntry, WorkbenchDecisionResponse, WorkbenchDocument } from '../../../models/project-docs.model';
import { TaskState, type TaskInfo } from '../../../models/task.model';
import { decisionStates } from '../../dossier-reader';
import {
  approvalNote, canApproveConcept, documentSections, followUpPrompt, pendingComments, showsConceptTab,
} from './concept-review.model';

const HTML = `<!DOCTYPE html><html><body>
  <h1>Export retention</h1>
  <p>Rendered exports are copies of customer data.</p>
  <h2>Alternatives</h2>
  <section data-decision-id="window" data-decision-kind="single" data-decision-label="Retention window">
    <h3>Which window becomes the default?</h3>
    <label data-option-id="window-7"><input type="radio" name="w">7 days</label>
    <label data-option-id="window-30"><input type="radio" name="w" checked>30 days</label>
  </section>
  <h2>Evidence</h2><h3>Evidence</h3>
</body></html>`;

const ENTRY: DocumentDecisionEntry = {
  id: 'ER-D1', decisionId: 'window', title: 'Retention window', question: 'Which window becomes the default?',
  options: { 'window-7': '7 days', 'window-30': '30 days' }, recommended: 'window-30', status: 'open',
};
const PROOF: DocumentDecisionEntry = {
  id: 'ER-D2', title: 'Deletion proof', question: 'Do we owe a customer proof of deletion?',
  options: { A: 'A receipt per export', B: 'No proof' }, recommended: 'A', status: 'open',
};

function doc(recorded: WorkbenchDecisionResponse[] = [], html = HTML, entryFormat: 'html' | 'markdown' = 'html'): WorkbenchDocument {
  return {
    workbench: {
      id: 'export-retention', key: 'DEMO-W2', title: 'Export retention', entryPath: 'docs/export-retention/index.html',
      entryFormat, decisionEntries: [ENTRY, PROOF], recordedResponses: recorded,
    },
    html, branch: 'main', revision: 'a'.repeat(40), workingTreeModified: false, fingerprint: 'f'.repeat(64),
  } as unknown as WorkbenchDocument;
}

function card(state: string = TaskState.HumanReview, mode: TaskInfo['mode'] = 'concept'): TaskInfo {
  return {
    id: 'concept-card', key: 'DEMO-40', state, mode, projectName: 'Demo App',
    dossier: { path: 'docs/export-retention/index.html' },
  } as unknown as TaskInfo;
}

const BOTH: WorkbenchDecisionResponse[] = [
  { decisionId: 'window', kind: 'single', selectedOptionIds: ['window-30'], comment: null },
  { decisionId: 'ER-D2', kind: 'single', selectedOptionIds: ['A'], comment: null },
];

describe('concept review', () => {
  it('approves only a concept in Human review whose every decision is confirmed, not merely recommended', () => {
    const recommended = decisionStates(doc());
    const confirmed = decisionStates(doc(BOTH));
    const reopened = decisionStates(doc(BOTH), [{ decisionId: 'window', kind: 'single', selectedOptionIds: ['window-7'], comment: null }]);

    expect(canApproveConcept(card(), recommended)).toBe(false);
    expect(canApproveConcept(card(), confirmed)).toBe(true);
    expect(canApproveConcept(card(), reopened)).toBe(false);
    expect(canApproveConcept(card(TaskState.Completed), confirmed)).toBe(false);
    expect(canApproveConcept(card(), [])).toBe(true);
    expect(approvalNote(doc(BOTH), confirmed, ['DEMO-41', 'DEMO-42']))
      .toBe('Concept approved on the card by the owner. Workbench decision DEMO-W2: window=window-30, ER-D2=A. '
        + 'Implementation cards: DEMO-41, DEMO-42.');
  });

  it('shows the Concept tab only on a concept card with a workbench', () => {
    expect(showsConceptTab(card())).toBe(true);
    expect(showsConceptTab(card(TaskState.HumanReview, 'coding'))).toBe(false);
    expect(showsConceptTab({ ...card(), dossier: null } as unknown as TaskInfo)).toBe(false);
    expect(showsConceptTab(null)).toBe(false);
  });

  it('names the report sections a comment can point at, once each and without decision markup', () => {
    expect(documentSections(doc())).toEqual(['Export retention', 'Alternatives', 'Evidence']);
    expect(documentSections(doc([], '# Retention\n\nText.\n\n## Proof\n#### Too deep', 'markdown'))).toEqual(['Retention', 'Proof']);
  });

  it('turns the comments into one follow-up prompt that names each section', () => {
    const comments = pendingComments([
      { id: 1, section: 'Alternatives', text: ' Name the data classes. ' },
      { id: 2, section: null, text: '   ' },
      { id: 3, section: null, text: 'Link the proof card.' },
    ]);
    const prompt = followUpPrompt(doc(), comments);

    expect(comments.map(item => item.id)).toEqual([1, 3]);
    expect(prompt).toContain('on top of the current delivery at `docs/export-retention/index.html`');
    expect(prompt).toContain('Section: Alternatives\n\nComment: Name the data classes.');
    expect(prompt).toContain('Section: the whole document\n\nComment: Link the proof card.');
  });
});
