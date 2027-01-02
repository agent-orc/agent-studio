import { describe, expect, it } from 'vitest';
import type { DocumentDecisionEntry, WorkbenchDecisionResponse, WorkbenchDocument } from '../../../models/project-docs.model';
import {
  addedNote, allConfirmed, canConfirm, changedQuestion, choiceLabels, confirmationResponses, decisionCounts, decisionStates,
  documentSettled, extendNote, markedQuestions, progressSummary, reportResponses, withChoice,
} from './decision-state.model';

const HTML = `<!DOCTYPE html><html><body>
  <h1>Export retention</h1>
  <section data-decision-id="window" data-decision-kind="single" data-decision-label="Retention window">
    <p>Which window becomes the default?</p>
    <label data-option-id="window-7"><input type="radio" name="w">7 days</label>
    <label data-option-id="window-30"><input type="radio" name="w" checked>30 days</label>
  </section>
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
  html = HTML): WorkbenchDocument {
  return {
    workbench: {
      id: 'export-retention', key: 'DEMO-W2', title: 'Export retention', entryPath: 'docs/export-retention/index.html',
      entryFormat: 'html', decisionEntries: entries, recordedResponses: recorded,
    },
    html, branch: 'main', revision: 'a'.repeat(40), workingTreeModified: false, fingerprint: 'f'.repeat(64),
  } as unknown as WorkbenchDocument;
}

const own = (decisionId: string, selectedOptionIds: string[], comment: string | null = null): WorkbenchDecisionResponse =>
  ({ decisionId, kind: 'single', selectedOptionIds, comment });

describe('dossier decision states', () => {
  it('reads one state per question with question, options, recommendation and reason', () => {
    const [window, proof] = decisionStates(doc());

    expect([window.questionId, proof.questionId]).toEqual(['window', 'ER-D2']);
    expect(window.inline).toBe(true);
    expect(proof.inline).toBe(false);
    expect(window.question).toBe('Which window becomes the default?');
    expect(window.options.map(option => [option.id, option.recommended])).toEqual([['window-7', false], ['window-30', true]]);
    expect(window.recommendation).toBe('30 days covers a monthly reporting cycle.');
    expect(window.reason).toBe('Customers download monthly reports.');
    expect(proof.recommended).toEqual(['A']);
  });

  it('keeps a preselected recommendation open: recommended is not confirmed (0 of 2)', () => {
    const states = decisionStates(doc());

    expect(states.map(item => [item.status, item.choice])).toEqual([['open', ['window-30']], ['open', ['A']]]);
    expect(decisionCounts(states)).toEqual({ total: 2, confirmed: 0, marked: 0, open: 2 });
    expect(allConfirmed(states)).toBe(false);
    expect(states.every(canConfirm)).toBe(true);
  });

  it('marks an own choice until it is confirmed and reads a recorded answer as confirmed', () => {
    const marked = decisionStates(doc(), [own('window', ['window-7'])]);
    expect(marked[0]).toMatchObject({ status: 'marked', choice: ['window-7'], confirmed: null });

    const recorded = decisionStates(doc([ENTRY, PROOF], [own('window', ['window-7'], 'Short is enough.')]),
      [own('window', ['window-7'], 'Short is enough.')]);
    expect(recorded[0]).toMatchObject({ status: 'confirmed', confirmed: ['window-7'], confirmedBy: 'Owner', note: 'Short is enough.' });
    expect(canConfirm(recorded[0])).toBe(false);
    expect(decisionCounts(recorded)).toEqual({ total: 2, confirmed: 1, marked: 0, open: 1 });
  });

  it('reopens a confirmed question as marked when the own choice or note changes after confirming', () => {
    const recorded = [own('window', ['window-30'])];
    const changed = decisionStates(doc([ENTRY, PROOF], recorded), [own('window', ['window-7'])]);
    const noted = decisionStates(doc([ENTRY, PROOF], recorded), [own('window', ['window-30'], 'Ask legal.')]);

    expect(changed[0]).toMatchObject({ status: 'marked', choice: ['window-7'], confirmed: ['window-30'] });
    expect(choiceLabels(changed[0], changed[0].confirmed!)).toBe('30 days');
    expect(noted[0].status).toBe('marked');
  });

  it('confirms every question only with all states confirmed and keeps earlier confirmations in the answer set', () => {
    const states = decisionStates(doc([ENTRY, PROOF], [own('window', ['window-7'], 'Short is enough.')]), [own('ER-D2', ['B'])]);

    expect(confirmationResponses(states, ['ER-D2'])).toEqual([
      own('window', ['window-7'], 'Short is enough.'),
      own('ER-D2', ['B']),
    ]);
    const all = decisionStates(doc([ENTRY, PROOF], [own('window', ['window-30']), own('ER-D2', ['A'])]));
    expect(allConfirmed(all)).toBe(true);
  });

  it('drops superseded entries and reads a decided entry as confirmed', () => {
    const states = decisionStates(doc([
      { ...ENTRY, status: 'superseded' },
      { ...PROOF, status: 'decided', selectedOption: 'B', confirmedBy: 'Lead' },
    ]));

    expect(states.map(item => item.questionId)).toEqual(['window', 'ER-D2']);
    expect(states[0].recommendation).toBeNull();
    expect(states[1]).toMatchObject({ status: 'confirmed', confirmed: ['B'], confirmedBy: 'Lead' });
  });

  it('changes one question in the own answer set and keeps a single choice single', () => {
    const states = decisionStates(doc());

    expect(withChoice(states, 'window', { optionIds: ['window-7', 'window-30', 'nope'] })).toEqual([
      own('window', ['window-7']), own('ER-D2', ['A']),
    ]);
    expect(withChoice(states, 'ER-D2', { note: 'Ask support.' })[1]).toEqual(own('ER-D2', ['A'], 'Ask support.'));
  });

  it('keeps a comment without a choice open and reads a chosen recommendation as an own choice', () => {
    expect(decisionStates(doc(), [own('window', ['window-30'], 'Ask legal.')])[0]).toMatchObject({ status: 'open', note: 'Ask legal.' });
    const states = decisionStates(doc(), [own('window', ['window-30'])], ['window']);
    expect(states.map(item => item.status)).toEqual(['marked', 'open']);
    expect(markedQuestions(states)).toEqual(['window']);
  });

  it('keeps the space the person has just written and sends the comment without it', () => {
    const states = decisionStates(doc(), [own('window', ['window-7'], 'Ask ')]);
    expect(states[0].note).toBe('Ask ');
    expect(confirmationResponses(states, ['window'])).toEqual([own('window', ['window-7'], 'Ask')]);
    const recorded = doc([ENTRY], [own('window', ['window-7'], 'Short.')]);
    expect(addedNote(decisionStates(recorded, [own('window', ['window-7'], 'Short.\n\nUntil ')])[0])).toBe('Until ');
  });

  it('never lets an own draft change the recorded comment and shows what it adds', () => {
    const recorded = doc([ENTRY], [{ ...own('window', ['window-7'], 'Short is enough.'),
      commentEntries: [{ text: 'Short is enough.', by: 'Ada Owner', at: '2027-01-19T08:00:00Z' }] }]);
    const changed = decisionStates(recorded, [own('window', ['window-7'], 'Short is not enough.')])[0];
    expect(changed).toMatchObject({ status: 'confirmed', note: 'Short is enough.' });
    expect(changed.comments).toEqual([{ text: 'Short is enough.', by: 'Ada Owner', at: '2027-01-19T08:00:00Z' }]);

    const added = decisionStates(recorded, [own('window', ['window-7'], extendNote('Short is enough.', 'Until June.'))])[0];
    expect(added.status).toBe('marked');
    expect(addedNote(added)).toBe('Until June.');
  });

  it('reads the answers of a settled document from its decision', () => {
    const settled = doc([ENTRY]);
    Object.assign(settled.workbench, { status: 'decided', decision: { state: 'succeeded', outcome: 'feature-spawn', confirmedBy: 'Ada', responses: [own('window', ['window-7'])] } });
    expect(documentSettled(settled)).toBe(true);
    expect(documentSettled(doc())).toBe(false);
    expect(decisionStates(settled)[0]).toMatchObject({ status: 'confirmed', confirmedBy: 'Ada' });
  });

  it('sends only inline questions to the report and finds the question a report change touched', () => {
    const states = decisionStates(doc());
    const before = reportResponses(states);

    expect(before).toEqual([own('window', ['window-30'])]);
    expect(changedQuestion(before, [own('window', ['window-7'])])).toBe('window');
    expect(changedQuestion(before, [own('window', ['window-30'], 'Note')])).toBe('window');
    expect(changedQuestion(before, before)).toBeNull();
  });

  it('carries the progress of an answer and never claims that an answer with cards has none', () => {
    const progress = { step: 'in-work' as const, cards: [{ key: 'AGT-12', live: null }], heldBy: null };
    const answers = [own('window', ['window-7']), own('ER-D2', ['A'])];
    const known = decisionStates(doc([{ ...ENTRY, progress }, PROOF], answers));
    expect(known.map(item => item.progress)).toEqual([progress, { step: 'decided', cards: [], heldBy: null }]);
    expect(progressSummary(known)).toBe('2 decided, 1 in work, 0 live');

    // A server without the field sends the cards of the option only.
    const unknown = decisionStates(doc([{ ...ENTRY, optionCards: { 'window-7': [{ key: 'AGT-12' }] } }, PROOF], [answers[0]]));
    expect(unknown.map(item => item.progress)).toEqual([null, null]);
    expect(progressSummary(unknown)).toBe('1 decided, 0 in work, 0 live');
  });

  it('names the responsible member for an answer that stands only in the page', () => {
    const page = doc([PROOF], [own('window', ['window-7']), own('ER-D2', ['A'])]);
    page.workbench.plannedBy = 'Harper';
    const [window, proof] = decisionStates(page);
    expect(window.progress).toEqual({ step: 'decided', cards: [], heldBy: null, plannedBy: 'Harper' });
    // An entry carries its own progress; the field of the document says nothing about it.
    expect(proof.progress?.plannedBy).toBeUndefined();
  });
});
