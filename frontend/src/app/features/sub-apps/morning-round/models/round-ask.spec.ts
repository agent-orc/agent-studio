import { describe, expect, it } from 'vitest';
import type { ChatRecipientResponse, LiveChatTurn, OrchestratorChatTurn } from '../../../orchestrator';
import { EXCERPT_LIMIT, askBody, cannotAnswer, pageExcerpt, projectChat, storedAnswer, teamAsked, teamExcerpt, writtenSoFar } from './round-ask';
import type { RoundDay, RoundDayText } from './round-day';
import type { RoundProject } from './round-project';
import { ROUND_ROLES } from './round-role';
import type { RoundSeat } from './round-seat';

const project = { id: 'P-1', name: 'My project', segment: 'my-project' } as RoundProject;
const member = { id: 'TMI-1', name: 'Jordan', page: 'quality-lead', pageTitle: 'Morning round: Jordan, Quality lead' };
const person = (instanceId: string) => ({ instanceId, handle: '@x', name: 'X', role: 'x' });

describe('a question to a member', () => {
  it('goes to the project chat with its member and what the page shows', () => {
    expect(projectChat(project)).toBe('project:My project');
    expect(askBody('  Why? \n', member, project, 'Said')).toEqual({
      text: 'Why?', recipient: { instanceId: 'TMI-1' },
      navigationContext: { pageRef: 'apps/morning-round/my-project/quality-lead', pageTitle: 'Morning round: Jordan, Quality lead', pageExcerpt: 'Said' },
    });
  });

  it('keeps the excerpt inside its limit and drops the oldest opened questions first', () => {
    const opened = [1, 2, 3].map(index => ({ question: `Question ${index}?`, answer: 'a'.repeat(1_500) }));
    const excerpt = pageExcerpt('Jordan', 'All is well.', opened);
    expect(excerpt.length).toBeLessThanOrEqual(EXCERPT_LIMIT);
    expect(excerpt).toMatch(/^Jordan says: All is well\.\nOpened question: Question 2\?/);
    expect(excerpt).toContain('Question 3?');
    expect(pageExcerpt('Jordan', 'x'.repeat(9_000), opened)).toHaveLength(EXCERPT_LIMIT);
    expect(pageExcerpt('Jordan', ' ', [])).toBe('');
  });
});

describe('a question to the team', () => {
  const now = new Date('2026-12-28T09:00:00');
  const seats = ROUND_ROLES.map((role, index) => ({
    role, figure: { state: 'loading' }, member: { state: 'ready', value: index === 1 ? null : { id: `TMI-${index}`, name: `N${index}`, report: { state: 'loading' } } },
  })) as RoundSeat[];
  const text = (more: Partial<RoundDayText> = {}): RoundDayText => ({
    writtenAtUtc: '2026-12-28T06:00:00Z', say: '{f:n} wait.', mark: 'proven', facts: [{ id: 'n', value: '2', form: 'count' }],
    sources: [{ kind: 'card', ref: 'FIX-1' }, { kind: 'goal', ref: 'GOAL-1' }], ...more,
  });
  const day = (texts: readonly (RoundDayText | null)[], date = '2026-12-28') => ({ state: 'ready' as const, value: {
    date, members: texts.map((value, index) => ({ roleId: ROUND_ROLES[index].id, instanceId: `TMI-${index}`, state: 'written', text: value })),
  } as RoundDay });

  it('goes to the chief of staff on the start page, or to the Studio chat', () => {
    expect(askBody('Why?', teamAsked({ id: 'TMI-0', name: 'N0' }), project, 'x')).toMatchObject({
      recipient: { instanceId: 'TMI-0' }, navigationContext: { pageRef: 'apps/morning-round/my-project/all' },
    });
    expect(askBody('Why?', teamAsked(null), project, 'x').recipient).toEqual({ instanceId: null });
  });

  it('carries the sentences, the marks and the sources of today', () => {
    expect(teamExcerpt(day([text({ report: { title: 'Two things.' } }), text({ mark: 'unknown', sources: [] }), null]), seats, now)).toBe(
      'N0, Chief of staff: Two things. 2 wait. (proven; sources: card FIX-1, goal GOAL-1)\nRelease manager: 2 wait. (unknown)');
  });

  it('keeps every member inside the limit and cuts no source in half', () => {
    const long = text({ sources: Array.from({ length: 9 }, (_, index) => ({ kind: 'report', ref: `${index}`.repeat(190) })) });
    const excerpt = teamExcerpt(day(ROUND_ROLES.map(() => long)), seats, now)!;
    expect(excerpt.length).toBeLessThanOrEqual(EXCERPT_LIMIT);
    expect(excerpt.split('\n')).toHaveLength(6);
    for (const line of excerpt.split('\n')) expect(line).toMatch(/report 0{190}, report 1{190}\)$|report 0{190}, report 1{190}, report 2{190}\)$/);
  });

  it('says when there is no round of today, and nothing while it loads', () => {
    expect(teamExcerpt(day([text()], '2026-12-27'), seats, now)).toBe('No member wrote a text for a round of today.');
    expect(teamExcerpt({ state: 'ready', value: null }, seats, now)).toBe('No member wrote a text for a round of today.');
    expect(teamExcerpt({ state: 'failed' }, seats, now)).toBe("Today's round could not be read.");
    expect(teamExcerpt({ state: 'loading' }, seats, now)).toBeNull();
  });
});

describe('cannotAnswer', () => {
  const preview = (more: Partial<ChatRecipientResponse>): ChatRecipientResponse => ({ recipient: null, reason: 'multiple', candidates: [], unavailable: [], ...more });
  const words = (reason: string) => reason === 'paused' ? 'Paused' : 'Not active';

  it('trusts the preview: a candidate answers, an unavailable member does not, with the reason', () => {
    expect(cannotAnswer(preview({ candidates: [person('TMI-1')] }), member, words)).toBeNull();
    expect(cannotAnswer(preview({ unavailable: [{ member: person('TMI-1'), reason: 'paused' }] }), member, words)).toBe('Jordan cannot answer here: paused.');
    expect(cannotAnswer(preview({ candidates: [person('TMI-2')], unavailable: null }), member, words)).toBe('Jordan is not in the chat of this project.');
  });
});

describe('storedAnswer', () => {
  const at = (minute: number) => `2026-12-28T08:${String(minute).padStart(2, '0')}:00Z`;
  const turn = (id: string, role: 'user' | 'orchestrator', text: string, minute: number, userTurnId?: string) =>
    ({ id, role, text, ts: at(minute), ...(userTurnId ? { contextReceipt: { userTurnId } } : {}) }) as OrchestratorChatTurn;

  it('finds the answer of the question that waited, not of an earlier one with the same words', () => {
    const turns = [turn('u1', 'user', 'Why?', 1), turn('a1', 'orchestrator', 'Old', 2)];
    expect(storedAnswer(turns, 'Why?', at(3))).toBeNull();
    turns.push(turn('u2', 'user', 'Why?', 4), turn('x', 'orchestrator', 'A second opinion', 5, 'u1'), turn('a2', 'orchestrator', 'New', 6, 'u2'));
    expect(storedAnswer(turns, 'Why?', at(3))?.id).toBe('a2');
  });

  it('finds a question the chat sent now, with words before it', () => {
    expect(storedAnswer([turn('u', 'user', 'I stopped your answer.\nNew message:\nWhy?', 4), turn('a', 'orchestrator', 'So', 5)], 'Why?', at(3))?.id).toBe('a');
  });
});

it('joins finished messages with the one being written', () => {
  expect(writtenSoFar(null)).toBe('');
  expect(writtenSoFar({ messages: ['One.', ' '], draft: 'Tw' } as unknown as LiveChatTurn)).toBe('One.\n\nTw');
});
