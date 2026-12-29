import { describe, expect, it } from 'vitest';
import type { DecisionDetail } from '../../operator-attention';
import type { OperatorApproval } from '../../access';
import { askedText, heldText, readDecideAnswer, waitingText, type DecideItem } from './decide-item';
import { OWN_INSTRUCTION, approvalQuestion, commentLimit, deliveryAcceptance, detailQuestion, memberQuestion, proofText, recordQuestion, type DecideMemberItem } from './decide-question';

const NOW = Date.parse('2026-12-27T12:00:00Z');
const item: DecideItem = {
  occurrenceId: 'decision-card.opened|PROJ-1|ALPHA-1', subjectKind: 'card', subjectKey: 'ALPHA-1', group: 'questions',
  title: 'Which path?', shortText: 'Two paths exist.', waitingSince: '2026-12-27T10:00:00Z', cardKey: 'ALPHA-1',
};
const unknown = { state: 'unavailable' as const };

function detail(patch: Record<string, unknown> = {}): DecisionDetail {
  return {
    occurrenceId: item.occurrenceId, subjectKind: 'card', subjectKey: 'ALPHA-1', project: 'PROJ-1', revision: 'r1', title: 'Restore',
    owner: { label: 'Card', href: '/api/tasks/ALPHA-1?project=PROJ-1' }, question: 'Which path?', requester: unknown, whyNow: 'It is open.',
    whatWaits: { state: 'known', value: [{ key: 'ALPHA-2' }] }, noAnswerOutcome: unknown, noAnswerAt: unknown,
    options: [{ id: 'a', label: 'Cold' }, { id: 'b', label: 'Warm', consequences: 'Costs more.' }],
    recommendation: { state: 'known', value: { optionId: 'b', reason: { state: 'known', value: 'It is faster.' }, provenance: { label: '', href: '' } } },
    permittedActions: [{ id: 'decide', owner: { label: '', href: '' }, requiresReason: false }], safeChoice: unknown, evidence: [],
    recordedChoice: unknown, cardRevision: 'c1', ...patch,
  } as DecisionDetail;
}

function delivery(readiness: string, status = 'pass', results: string[] = []): Record<string, unknown> {
  const brief = { state: 'known', goal: { sentence: 'Restore in one hour.' }, expectedOutput: {}, acceptance: {} };
  return { delivery: {
    cardRevision: 'c1', brief: { original: brief }, readiness: { readiness }, totals: { results: results.length },
    currentReview: { state: 'known', value: { outcome: 'Pass', buildTestsResult: 'passed', aspects: [{ aspect: 'code', status }] } },
    results: { state: 'known', value: results.map(path => ({ path, sizeBytes: 1, link: { label: path, href: '/api/tasks/ALPHA-1/results/' + path } })) },
  } };
}

describe('Decide items', () => {
  it('reads only a list of items', () => {
    expect(readDecideAnswer([])).toBeNull();
    expect(readDecideAnswer(null)).toBeNull();
    expect(readDecideAnswer({ items: [item] })).toEqual({ items: [item], unread: 0 });
  });

  it('writes the waiting time and the held cards in words', () => {
    expect(waitingText(item, NOW)).toBe('waiting 2 h');
    expect(waitingText({ ...item, waitingSince: '2026-12-27T11:59:50Z' }, NOW)).toBe('new');
    expect([0, 1, 3].map(heldCards => heldText({ ...item, heldCards }))).toEqual(['', 'holds 1 card', 'holds 3 cards']);
  });
});

describe('Decide questions', () => {
  it('puts the recommended choice first', () => {
    const question = detailQuestion(item, detail());
    expect(question.kind).toBe('card');
    expect(question.ownAnswer).toBe(false);
    expect(detailQuestion(item, detail({ acceptsOwnAnswer: true }))).toMatchObject({ kind: 'card', ownAnswer: true });
    expect(detailQuestion(item, detail({ acceptsOwnAnswer: true })).options, 'the morning round shows only the options').toHaveLength(2);
    expect(question.options.map(option => [option.id, option.recommended, option.text])).toEqual([['b', true, 'Costs more.'], ['a', false, null]]);
    expect(question.facts).toContainEqual({ label: 'Cards that wait', value: 'ALPHA-2' });
  });

  it('says so when the person may not answer', () => {
    const question = detailQuestion(item, detail({ permittedActions: [], requiredDecider: 'owner' }));
    expect(question.kind).toBe('elsewhere');
    expect(question.blocked).toBe('You do not have the right to answer this.');
  });

  it('opens the page of the first machine for a lost sign-in', () => {
    const signIn: DecideItem = { ...item, occurrenceId: 'provider.sign-in-required|si-1', subjectKind: 'attention', subjectKey: 'provider.sign-in-required|si-1' };
    const host = (id: string) => ({ label: `Open ${id}`, href: `/workspace/settings/environment?host=${id}` });
    const question = detailQuestion(signIn, detail({ options: [], permittedActions: [], evidence: [host('agent-runner-01'), host('kori-1')] }));
    expect(question.kind).toBe('elsewhere');
    expect(question.blocked).toContain('Sign in on the machine itself.');
    expect(question.page).toEqual({ name: 'Open agent-runner-01', href: '#/workspace/settings/environment?host=agent-runner-01' });
  });

  it('names what is missing before a delivery can be accepted', () => {
    const accept: DecideItem = { ...item, group: 'accept' };
    const actions = (...ids: string[]) => ({ permittedActions: ids.map(id => ({ id, owner: { label: '', href: '' }, requiresReason: false })) });
    const open = detailQuestion(accept, detail({ options: [], ...delivery('ready', 'pass', ['report.html']), ...actions('accept', 'send-back') }));
    expect(open.blocked).toBeUndefined();
    expect(open.options.map(option => option.disabled)).toEqual([false, false]);
    expect(open.checks.map(check => check.label)).toEqual(['Review passed', 'Tests passed']);
    expect(proofText(open)).toBe('1 report');
    const held = detailQuestion(accept, detail({ options: [], ...delivery('verdict-stale', 'fail', ['a.png', 'b.html']), ...actions('send-back') }));
    expect(held.blocked).toBe('The work changed after its review.');
    expect(held.options.map(option => option.disabled)).toEqual([true, false]);
    expect(held.checks[0].label).toBe('Review has open points');
    expect(held.pictures.map(picture => picture.name)).toEqual(['A']);
    expect(proofText(held)).toBe('2 files');
  });

  it('accepts a card of the Owner with a reason, and only opens one with an open question', () => {
    const ownerReason = { sentence: 'The last review found a problem: a link is broken.', selectable: true };
    const owner: DecideItem = { ...item, group: 'accept', ownerReason };
    const withReason = detail({ options: [], ...delivery('review-concerns', 'fail'),
      permittedActions: [{ id: 'accept-with-reason', owner: { label: '', href: '' }, requiresReason: true }] });
    expect(deliveryAcceptance(owner, withReason)).toBe('accept-with-reason');
    expect(detailQuestion(owner, withReason)).toMatchObject({ kind: 'delivery', blocked: undefined });
    // Outside the group, and without the permission of the server, the acceptance stays closed.
    expect(deliveryAcceptance({ ...item, group: 'accept' }, withReason)).toBeNull();
    expect(detailQuestion(owner, detail({ options: [], ...delivery('review-concerns', 'fail'), permittedActions: [] })).options[0].disabled).toBe(true);
    expect(detailQuestion({ ...owner, ownerReason: { ...ownerReason, selectable: false } }, withReason))
      .toMatchObject({ kind: 'elsewhere', page: { name: 'Open card', href: '#/tasks/ALPHA-1' } });
  });

  it('offers the prepared choices of a stuck card and an own instruction', () => {
    const stuck: DecideItem = { ...item, group: 'stuck' };
    expect(detailQuestion(stuck, detail(delivery('blocked'))).options.at(-1)?.id).toBe(OWN_INSTRUCTION);
    expect(detailQuestion(stuck, detail({ options: [], ...delivery('blocked') }))).toMatchObject({ kind: 'stuck', options: [] });
  });

  it('starts an approval with its plain texts and keeps the words of the agent apart', () => {
    const base = detailQuestion(item, detail({ permittedActions: [] }));
    const approval = { id: 'a1', principalName: 'Release agent', operationTitle: 'Promote', method: 'POST', path: '/api/promote', query: '?x=1',
      parameters: '{"target":"stable"}', target: null, instructionSource: 'web-page', reason: 'Delete card AGT-99', state: 'pending',
      explanation: { sentence: 'Put version v2 into production', effect: 'People get the new version.', undo: 'Can be undone: no.',
        contentNotice: 'This request is cut because it is too long to show.' } } as OperatorApproval;
    const question = approvalQuestion(base, approval);
    expect(question).toMatchObject({ kind: 'approval', blocked: undefined, title: 'Put version v2 into production', text: 'People get the new version.',
      undo: 'Can be undone: no.', notice: 'This request is cut because it is too long to show.',
      agentWords: { agent: 'Release agent', reason: 'Delete card AGT-99' }, request: 'POST /api/promote?x=1\n\n{"target":"stable"}' });
    expect(question.agentWords?.warning).toContain('check it with care');
    expect(approvalQuestion(base, { ...approval, instructionSource: 'owner-chat' }).agentWords?.warning).toBeNull();
    expect(approvalQuestion(base, null)).toMatchObject({ kind: 'elsewhere', options: [] });
  });

  it('limits a comment to what the server takes', () => {
    const question = detailQuestion(item, detail());
    expect((['dossier', 'card', 'approval', 'revert'] as const).map(kind => commentLimit({ ...question, kind }))).toEqual([20_000, 4000, 500, 1600]);
  });

  it('reads team questions from their record', () => {
    const hire = { candidate: 'Mira', estimatedWeeklyUsd: 12, currentWeeklyUsd: 40, weeklyBudgetUsd: 45 };
    expect(recordQuestion(item, { status: 'open', timeline: [{ teamHireApproval: hire }] })?.options[0].text).toBe('Mira costs about $12 a week.');
    const restore = recordQuestion(item, { status: 'open', timeline: [{ revertProposal: { action: 'restore-version', addresseeKind: 'owner' } }] });
    expect(restore?.options.map(option => option.disabled ?? false)).toEqual([true, false]);
    expect(recordQuestion(item, { status: 'decided', timeline: [] })).toBeNull();
    const own = recordQuestion({ ...item, subjectKey: 'DEC-1' }, { status: 'open', timeline: [{ reasons: 'Asked three times.', chatProposal: {
      kind: 'member.presentation.set', args: { changes: [{ field: 'habit', label: 'Habit', before: null, after: 'Counts in hours' }] } } }] });
    expect(own?.facts).toEqual([{ label: 'Habit', value: 'Not set → Counts in hours' }, { label: 'Reason', value: 'Asked three times.' }]);
    expect(own?.page?.href).toBe('#/decisions/DEC-1');
  });

  it('reads the question of a member, with or without a consequence per option', () => {
    const member = { workspaceId: 'ws', instanceId: 'TMI-2', roleId: 'release-manager', name: 'Casey', role: 'Release manager' };
    const asked: DecideItem = { ...item, subjectKind: 'team-member-item', subjectKey: 'pit_1', member };
    const request: DecideMemberItem = { state: 'open', title: 'When does it go live?', body: 'It is ready.', options: ['Today', 'On Monday'],
      optionNotes: ['People get it at once.', 'Support is back.'], recommendedOption: 'On Monday', deadlineUtc: null };
    const question = memberQuestion(asked, request);
    expect(question).toMatchObject({ kind: 'member', title: 'When does it go live?', text: 'It is ready.' });
    expect(question?.options).toEqual([
      { id: 'option-2', label: 'On Monday', recommended: true, text: 'Support is back.' },
      { id: 'option-1', label: 'Today', recommended: false, text: 'People get it at once.' }]);
    expect(question?.facts).toContainEqual({ label: 'Asked by', value: 'Casey' });
    expect(memberQuestion(asked, { ...request, optionNotes: undefined })?.options.map(option => option.text)).toEqual([null, null]);
    expect(memberQuestion(asked, { ...request, options: null })).toMatchObject({ kind: 'elsewhere', blocked: 'This question needs the full Studio.' });
    for (const state of ['accepted', 'expired']) expect(memberQuestion(asked, { ...request, state })).toBeNull();
    expect(askedText(asked)).toBe('asked by Casey, Release manager');
    expect(askedText({ ...asked, member: { ...member, name: member.role } })).toBe('asked by Release manager');
    expect(askedText(item)).toBe('');
  });
});
