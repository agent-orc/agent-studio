import { describe, expect, it } from 'vitest';
import type { DecideItem, DecideQuestion } from '../../../decide';
import { consequenceText, isRoundQuestion, isSendable, isUnanswered, minutesTitle, notesFor, roleOfQuestion, sameQuestion, type NoteAuthor, type RoundResult, type RoundRow } from './round-question';
import { ROUND_ROLES } from './round-role';

const PROJECT = { id: 'P-1', name: 'Alpha', shortCode: 'A', workspaceId: 'ws', workspaceName: 'W', segment: 'alpha' };

function item(occurrenceId: string, title: string, more: Partial<DecideItem> = {}): DecideItem {
  return { occurrenceId, subjectKind: 'card', subjectKey: 'A-1', group: 'questions', title, shortText: '', waitingSince: '2026-12-28T05:00:00Z', project: 'P-1', ...more };
}

const QUESTION: DecideQuestion = {
  item: item('card|A-1', 'Which one?'), kind: 'card', title: 'Which one?', text: 'Both work.', facts: [], checks: [], pictures: [], files: [], fileCount: 0,
  options: [{ id: 'a', label: 'One', text: 'It is fast.', recommended: true }, { id: 'b', label: 'Two', text: ' ' }],
};

const WAITS: RoundResult = { kind: 'waits', target: { action: 'operator-approval.decide', method: 'POST', url: '/api/a', body: {}, sentence: 'You confirm.' } };
const MEMBER = { workspaceId: 'ws', instanceId: 'TMI-4', roleId: 'quality-lead', name: 'Jordan', role: 'Quality lead' };

function row(more: Partial<RoundRow> = {}): RoundRow {
  return { id: 'card|A-1', item: QUESTION.item, role: 'chief-of-staff', question: QUESTION, read: 'ready', chosen: [], result: null, waiting: true, ...more };
}

describe('roleOfQuestion', () => {
  it.each([
    ['operator-approval.pending|ap-1', 'Put version v2.4 of project Alpha into production', 'release-manager'],
    ['operator-approval.pending|ap-2', 'Deploy release 41 to Staging', 'release-manager'],
    ['operator-approval.pending|ap-3', 'Record a deployment of Alpha', 'release-manager'],
    ['release.pending|r-1', 'Version 2.5 is ready', 'release-manager'],
    ['decision-card.opened|P-1|A-1', 'Does the next release wait for the new sign-in?', 'release-manager'],
    ['dossier|plan|roll', 'Which rollback should we use?', 'release-manager'],
    ['environment.incident-open|e-1', 'Demo stopped after the last deploy', 'deployment-hosting'],
    ['operator-approval.pending|ap-4', 'Archive card A-7', 'chief-of-staff'],
    ['decision-card.opened|P-1|A-2', 'Should both servers form one cluster?', 'chief-of-staff'],
    ['provider.sign-in-required|s-1', 'Sign in again on two machines', 'chief-of-staff'],
  ])('%s "%s" goes to %s', (id, title, role) => {
    expect(roleOfQuestion(item(id, title), new Map())).toBe(role);
    expect(ROUND_ROLES.map(({ id: known }) => known)).toContain(role);
  });

  it('puts the question of a member on its own page, whatever its title says', () => {
    const asked = item('team-member-item|pit_1', 'Does the next release wait?', { subjectKind: 'team-member-item', member: MEMBER });
    expect(roleOfQuestion(asked, new Map([['quality-lead', 'TMI-4']]))).toBe('quality-lead');
    expect(roleOfQuestion(asked, new Map([['quality-lead', 'TMI-9']])), 'another member stands on that page').toBe('chief-of-staff');
    expect(roleOfQuestion(asked, new Map([['quality-lead', null]]))).toBe('chief-of-staff');
  });
});

describe('questions of the round', () => {
  it('are the open questions of the project and of the whole workspace', () => {
    expect(isRoundQuestion(item('a', 'A'), PROJECT)).toBe(true);
    expect(isRoundQuestion(item('a', 'A', { project: undefined }), PROJECT)).toBe(true);
    expect(isRoundQuestion(item('a', 'A', { project: 'P-2' }), PROJECT)).toBe(false);
    expect(isRoundQuestion(item('a', 'A', { group: 'accept' }), PROJECT)).toBe(false);
    expect(isRoundQuestion(item('a', 'A', { project: undefined, member: MEMBER }), PROJECT)).toBe(true);
    expect(isRoundQuestion(item('a', 'A', { project: undefined, member: { ...MEMBER, workspaceId: 'ws-2' } }), PROJECT)).toBe(false);
  });

  it('count as unanswered until something is chosen, and again when it was not taken', () => {
    const chosen = [QUESTION.options[0]];
    expect(isUnanswered(row())).toBe(true);
    expect(isUnanswered(row({ chosen }))).toBe(false);
    expect(isUnanswered(row({ chosen, result: WAITS }))).toBe(false);
    expect(isUnanswered(row({ chosen, result: { kind: 'failed', message: 'No.' } }))).toBe(true);
    expect(isUnanswered(row({ result: { kind: 'changed' } }))).toBe(true);
    expect(isUnanswered(row({ waiting: false }))).toBe(false);
  });

  it('are sent once: not without an answer, not twice, and not before the confirmation', () => {
    const chosen = [QUESTION.options[0]];
    expect(isSendable(row())).toBe(false);
    expect(isSendable(row({ chosen }))).toBe(true);
    expect(isSendable(row({ chosen, result: { kind: 'failed', message: 'No.' } }))).toBe(true);
    for (const result of [{ kind: 'sending' }, { kind: 'sent' }, WAITS] as const) expect(isSendable(row({ chosen, result }))).toBe(false);
  });

  it('are the same while text and options are the same, whatever the revision', () => {
    expect(sameQuestion(QUESTION, { ...QUESTION, facts: [{ label: 'Revision', value: '2' }] })).toBe(true);
    expect(sameQuestion(QUESTION, { ...QUESTION, text: 'Only one works.' })).toBe(false);
    expect(sameQuestion(QUESTION, { ...QUESTION, options: [{ ...QUESTION.options[0], text: 'It is slow.' }, QUESTION.options[1]] })).toBe(false);
  });

  it('say what the chosen options lead to when the question has it', () => {
    expect(consequenceText(row({ chosen: QUESTION.options }))).toBe('It is fast.');
    expect(consequenceText(row({ chosen: [QUESTION.options[1]] }))).toBe('');
  });

  it('give the minutes their headline', () => {
    const chosen = [QUESTION.options[0]];
    const sent = row({ chosen, result: { kind: 'sent' }, waiting: false });
    expect(minutesTitle([])).toBe('No decision waits for you.');
    expect(minutesTitle([row()])).toBe('0 of 1 decision answered.');
    expect(minutesTitle([row({ chosen }), row()])).toBe('1 of 2 decisions answered.');
    expect(minutesTitle([sent, row()])).toBe('1 sent, 1 still open.');
    expect(minutesTitle([sent, sent])).toBe('All sent. Have a good day.');
  });
});

describe('notesFor', () => {
  const author = (name: string, subjectKey: string, optionId: string, consequence: string) =>
    ({ name, text: { facts: [{ id: 'n', value: '3' }], decisionNotes: [{ subjectKey, optionId, consequence }] } as unknown as NoteAuthor['text'] });

  it('gives each option the note of the first author, with the values filled in', () => {
    const authors = [author('Rowan', 'A-1', 'b', '{f:n} cards wait.'), author('Sam', 'A-1', 'b', 'Other.'), author('Sam', 'A-1', 'a', 'Fast.'), author('Sam', 'A-2', 'a', 'No.')];
    expect(notesFor(row(), [row()], authors)).toEqual([
      { optionId: 'b', name: 'Rowan', consequence: '3 cards wait.' }, { optionId: 'a', name: 'Sam', consequence: 'Fast.' }]);
  });

  it('gives none when the note could mean another question of the same document', () => {
    const one = row({ id: '1', item: item('dossier|plan|x', 'X?', { subjectKind: 'dossier', subjectKey: 'plan' }) });
    const two = row({ id: '2', item: item('dossier|plan|y', 'Y?', { subjectKind: 'dossier', subjectKey: 'plan' }) });
    expect(notesFor(one, [one], [author('Rowan', 'plan', 'a', 'Fast.')])).toHaveLength(1);
    expect(notesFor(one, [one, two], [author('Rowan', 'plan', 'a', 'Fast.')])).toEqual([]);
  });
});
