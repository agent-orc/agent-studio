import { describe, expect, it } from 'vitest';
import type { ChatRecipientResponse, LiveChatTurn, OrchestratorChatTurn } from '../../../orchestrator';
import { EXCERPT_LIMIT, askBody, cannotAnswer, pageExcerpt, projectChat, storedAnswer, writtenSoFar } from './round-ask';
import type { RoundProject } from './round-project';

const project = { id: 'P-1', name: 'My project', segment: 'my-project' } as RoundProject;
const member = { id: 'TMI-1', name: 'Jordan', roleId: 'quality-lead', roleTitle: 'Quality lead' };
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
