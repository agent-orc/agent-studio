import { describe, expect, it } from 'vitest';
import type { DocumentDecisionEntry, WorkbenchDecisionResponse, WorkbenchDocument, WorkbenchListItem } from '../../../../../models/project-docs.model';
import { decisionStates } from '../../../../dossier-reader/models/decision-state.model';
import { readingQuestions } from './reading-questions';

const entry = (id: string, change: Partial<DocumentDecisionEntry> = {}): DocumentDecisionEntry =>
  ({ id, title: `**Title** ${id}`, options: { a: 'First', b: 'Second' }, recommended: 'a', rationale: 'It is safe. More text.', status: 'open', ...change });

function document(workbench: Partial<WorkbenchListItem>, html = ''): WorkbenchDocument {
  return { workbench: { id: 'doc', status: 'decision-pending', openDecisionCount: 1, sourceTaskKeys: [], ...workbench }, html } as unknown as WorkbenchDocument;
}

function questions(doc: WorkbenchDocument, answered: string[] = [], draft: WorkbenchDecisionResponse[] | null = null) {
  return readingQuestions(doc, decisionStates(doc, draft), new Set(answered));
}

const INLINE = `<section data-decision-id="one" data-decision-kind="single"><h3>One?</h3><p data-option-id="a">First</p></section>
  <section data-decision-id="two" data-decision-kind="multi" data-decision-status="decided"><h3>Two?</h3><p data-option-id="a">First</p></section>`;

describe('readingQuestions', () => {
  it('names the recommended option and its reason, but does not count it as an answer', () => {
    const doc = document({ decisionEntries: [entry('D1')] });
    expect(questions(doc)).toEqual([{
      id: 'D1', text: 'Title D1', several: false, choice: [],
      options: [{ id: 'a', label: 'First', recommended: true, note: 'It is safe.' }, { id: 'b', label: 'Second', recommended: false, note: '' }],
    }]);
    expect(questions(doc, ['D1'])[0].choice, 'the person chose the recommendation').toEqual(['a']);
    expect(questions(doc, [], [{ decisionId: 'D1', kind: 'single', selectedOptionIds: ['b'], comment: null }])[0].choice).toEqual(['b']);
  });

  it('asks nothing in a settled document and nothing that is answered already', () => {
    expect(questions(document({ status: 'documented', decisionEntries: [entry('D1')] }))).toEqual([]);
    expect(questions(document({ openDecisionCount: 0, decisionEntries: [entry('D1')] }))).toEqual([]);
    expect(questions(document({
      decisionEntries: [entry('D1'), entry('D2'), entry('D3', { status: 'decided', selectedOption: 'a' })],
      recordedResponses: [{ decisionId: 'D1', kind: 'single', selectedOptionIds: ['b'], comment: null }],
    })).map(question => question.id)).toEqual(['D2']);
  });

  it('reads questions that stand only in the text and skips a decided one', () => {
    expect(questions(document({}, INLINE)).map(question => [question.id, question.text])).toEqual([['one', 'One?']]);
  });

  it('keeps a question without options, so the person learns where to answer it', () => {
    expect(questions(document({ decisionEntries: [entry('D1', { options: {}, question: 'Why?' })] })))
      .toEqual([{ id: 'D1', text: 'Why?', several: false, options: [], choice: [] }]);
  });
});
