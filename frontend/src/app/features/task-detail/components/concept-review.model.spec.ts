import { describe, expect, it } from 'vitest';
import type { DocumentDecisionEntry, WorkbenchDecisionResponse, WorkbenchDocument } from '../../../models/project-docs.model';
import { TaskState, type TaskInfo } from '../../../models/task.model';
import {
  allBlocksDecided, approvalNote, canApproveConcept, conceptBlocks, decidedCount, documentParagraphs,
  followUpPrompt, initialSelection, pendingComments, responsesWithChoice, showsConceptTab,
} from './concept-review.model';

const HTML = `<!DOCTYPE html><html><body>
  <h1>Export retention</h1>
  <p>Rendered exports are copies of customer data.</p>
  <ul><li>Seven days is the smallest copy surface.</li></ul>
  <section data-decision-id="window" data-decision-kind="single" data-decision-label="Retention window">
    <p>Which window becomes the default?</p>
    <label data-option-id="window-7"><input type="radio" name="w">7 days</label>
    <label data-option-id="window-30"><input type="radio" name="w" checked>30 days</label>
  </section>
  <p>The proof of deletion is a separate question.</p>
</body></html>`;

const ENTRY: DocumentDecisionEntry = {
  id: 'ER-D1', decisionId: 'window', title: 'Retention window', question: 'Which window becomes the default?',
  options: { 'window-7': '7 days', 'window-30': '30 days' }, recommended: 'window-30',
  recommendation: '30 days covers a monthly reporting cycle.', rationale: 'Customers download monthly reports.',
  status: 'open',
};

const PROOF: DocumentDecisionEntry = {
  id: 'ER-D2', title: 'Deletion proof', question: 'Do we owe a customer proof of deletion?',
  options: { A: 'A receipt per export', B: 'No proof' }, recommended: 'A', status: 'open',
};

function doc(entries: DocumentDecisionEntry[] = [ENTRY, PROOF], recorded: WorkbenchDecisionResponse[] = [],
  html = HTML, entryFormat: 'html' | 'markdown' = 'html'): WorkbenchDocument {
  return {
    workbench: {
      id: 'export-retention', key: 'DEMO-W2', title: 'Export retention', entryPath: 'docs/export-retention/index.html',
      entryFormat, decisionEntries: entries, recordedResponses: recorded,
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

describe('concept review blocks', () => {
  it('shows one block per open workbench decision with question, options, recommendation and reason', () => {
    const blocks = conceptBlocks(doc());

    expect(blocks.map(block => block.id)).toEqual(['window', 'ER-D2']);
    const [window, proof] = blocks;
    expect(window.question).toBe('Which window becomes the default?');
    expect(window.options.map(option => [option.id, option.recommended])).toEqual([['window-7', false], ['window-30', true]]);
    expect(window.recommendation).toBe('30 days covers a monthly reporting cycle.');
    expect(window.reason).toBe('Customers download monthly reports.');
    expect(proof.options.find(option => option.recommended)?.id).toBe('A');
    expect(initialSelection(window)).toEqual(['window-30']);
    expect(decidedCount(blocks)).toBe(0);
  });

  it('marks a block decided by the owner once the workbench holds its answer', () => {
    const blocks = conceptBlocks(doc([ENTRY, PROOF], [
      { decisionId: 'window', kind: 'single', selectedOptionIds: ['window-7'], comment: null },
    ]));

    expect(blocks[0].decision).toEqual({ optionIds: ['window-7'], decidedBy: 'Owner', comment: null });
    expect(blocks[1].decision).toBeNull();
    expect(decidedCount(blocks)).toBe(1);
    expect(allBlocksDecided(blocks)).toBe(false);
  });

  it('keeps every earlier answer when a block is decided', () => {
    const blocks = conceptBlocks(doc([ENTRY, PROOF], [
      { decisionId: 'window', kind: 'single', selectedOptionIds: ['window-7'], comment: 'Short is enough.' },
    ]));

    expect(responsesWithChoice(blocks, 'ER-D2', ['B'])).toEqual([
      { decisionId: 'window', kind: 'single', selectedOptionIds: ['window-7'], comment: 'Short is enough.' },
      { decisionId: 'ER-D2', kind: 'single', selectedOptionIds: ['B'], comment: null },
    ]);
  });

  it('drops superseded entries and reads a decided entry as decided', () => {
    const blocks = conceptBlocks(doc([
      { ...ENTRY, status: 'superseded' },
      { ...PROOF, status: 'decided', selectedOption: 'B', confirmedBy: 'Owner' },
    ]));

    expect(blocks.map(block => block.id)).toEqual(['window', 'ER-D2']);
    expect(blocks[0].recommendation).toBeNull();
    expect(blocks[1].decision?.optionIds).toEqual(['B']);
  });

  it('enables approval only for a concept in Human review whose every block is decided', () => {
    const open = conceptBlocks(doc());
    const decided = conceptBlocks(doc([ENTRY, PROOF], [
      { decisionId: 'window', kind: 'single', selectedOptionIds: ['window-30'], comment: null },
      { decisionId: 'ER-D2', kind: 'single', selectedOptionIds: ['A'], comment: null },
    ]));

    expect(canApproveConcept(card(), open)).toBe(false);
    expect(canApproveConcept(card(), decided)).toBe(true);
    expect(canApproveConcept(card(TaskState.Completed), decided)).toBe(false);
    expect(approvalNote(doc(), decided, ['DEMO-41', 'DEMO-42']))
      .toBe('Concept approved on the card by the owner. Workbench decision DEMO-W2: window=window-30, ER-D2=A. '
        + 'Implementation cards: DEMO-41, DEMO-42.');
  });

  it('shows the Concept tab only on a concept card with a workbench', () => {
    expect(showsConceptTab(card())).toBe(true);
    expect(showsConceptTab(card(TaskState.HumanReview, 'coding'))).toBe(false);
    expect(showsConceptTab({ ...card(), dossier: null } as unknown as TaskInfo)).toBe(false);
    expect(showsConceptTab(null)).toBe(false);
  });
});

describe('concept review document', () => {
  it('reads paragraphs in order and leaves decision markup to the blocks', () => {
    expect(documentParagraphs(doc()).map(paragraph => [paragraph.kind, paragraph.text])).toEqual([
      ['heading', 'Export retention'],
      ['paragraph', 'Rendered exports are copies of customer data.'],
      ['paragraph', 'Seven days is the smallest copy surface.'],
      ['paragraph', 'The proof of deletion is a separate question.'],
    ]);
  });

  it('reads a markdown entry by blank-line blocks', () => {
    const paragraphs = documentParagraphs(doc([], [], '# Retention\n\nFirst paragraph\ncontinues.\n\nSecond one.', 'markdown'));
    expect(paragraphs.map(paragraph => [paragraph.kind, paragraph.text])).toEqual([
      ['heading', 'Retention'], ['paragraph', 'First paragraph continues.'], ['paragraph', 'Second one.'],
    ]);
  });

  it('turns the comments into one follow-up prompt that quotes each paragraph', () => {
    const paragraphs = documentParagraphs(doc());
    const comments = pendingComments(paragraphs, { 1: 'Name the data classes.', 3: ' Link the proof card. ', 2: '  ' });
    const prompt = followUpPrompt(doc(), comments);

    expect(comments.map(item => item.paragraph.index)).toEqual([1, 3]);
    expect(prompt).toContain('on top of the current delivery at `docs/export-retention/index.html`');
    expect(prompt).toContain('> Rendered exports are copies of customer data.\n\nComment: Name the data classes.');
    expect(prompt).toContain('> The proof of deletion is a separate question.\n\nComment: Link the proof card.');
    expect(prompt).not.toContain('Seven days');
  });
});
