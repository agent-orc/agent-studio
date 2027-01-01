import { describe, expect, it } from 'vitest';
import { questionReply } from './chat-question';
import type { OrchestratorChatTurn } from './models/orchestrator.model';
import { buildOrchestratorConversationEvents } from './components/orchestrator-side-sheet/orchestrator-side-sheet.util';

const reply: OrchestratorChatTurn = {
  id: 'reply-1',
  ts: '2026-12-21T10:00:01Z',
  role: 'orchestrator',
  text: 'Two targets fit.',
  question: {
    id: 'deploy-target',
    question: 'Where should it run?',
    options: [
      { id: 'staging', label: 'Staging', detail: 'Safe first stop.', recommended: true },
      { id: 'production', label: 'Production', detail: null, recommended: false },
    ],
    allowOther: true,
  },
};
const asked: OrchestratorChatTurn = { id: 'user-1', ts: '2026-12-21T10:00:00Z', role: 'user', text: 'Deploy it' };

function questionEvents(turns: OrchestratorChatTurn[]) {
  return buildOrchestratorConversationEvents(turns, [], [], 'demo', 'project:demo')
    .filter(event => event.kind === 'question.options');
}

describe('chat question (CH-9)', () => {
  it('renders a stored question as a question.options block right after its reply', () => {
    const events = buildOrchestratorConversationEvents([asked, reply], [], [], 'demo', 'project:demo');

    expect(events.map(event => event.id)).toEqual(['user-1', 'reply-1', 'reply-1:question']);
    const [question] = questionEvents([asked, reply]);
    expect(question).toMatchObject({
      kind: 'question.options',
      question: 'Where should it run?',
      allowFreeText: true,
      answer: null,
      options: [
        { id: 'staging', label: 'Staging', description: 'Safe first stop.', recommended: true },
        { id: 'production', label: 'Production', recommended: false },
      ],
    });
    expect(question.kind === 'question.options' && 'description' in question.options[1]).toBe(false);
  });

  it('shows the answer recorded on a later user turn after a reload', () => {
    const answered: OrchestratorChatTurn = {
      id: 'user-2', ts: '2026-12-21T10:00:05Z', role: 'user',
      text: 'Answer to question `deploy-target`: Staging (option `staging`)',
      answer: { questionId: 'deploy-target', optionId: 'staging' },
    };
    const freeText: OrchestratorChatTurn = {
      ...answered, id: 'user-3', answer: { questionId: 'deploy-target', text: 'Canary first' },
    };

    expect(questionEvents([asked, reply, answered])[0]).toMatchObject({ answer: { optionId: 'staging' } });
    expect(questionEvents([asked, reply, freeText])[0]).toMatchObject({ answer: { text: 'Canary first' } });
    // An answer to another question, or one stored before the reply, does not count.
    const other = { ...answered, answer: { questionId: 'other', optionId: 'staging' } };
    expect(questionEvents([asked, reply, other])[0]).toMatchObject({ answer: null });
    expect(questionEvents([answered, reply])[0]).toMatchObject({ answer: null });
  });

  it('builds the next user message with the structured answer for an option and for free text', () => {
    expect(questionReply([reply], { id: 'reply-1:question', optionId: 'staging' })).toEqual({
      message: {
        id: 'answer:reply-1:question',
        text: 'Answer to question `deploy-target`: Staging (option `staging`)',
        attachments: [],
      },
      answer: { questionId: 'deploy-target', optionId: 'staging' },
    });
    expect(questionReply([reply], { id: 'reply-1:question', text: '  Canary first ' })).toMatchObject({
      message: { text: 'Answer to question `deploy-target`: Canary first' },
      answer: { questionId: 'deploy-target', text: 'Canary first' },
    });
  });

  it('refuses a choice that matches no question, no option, or free text the question does not allow', () => {
    expect(questionReply([reply], { id: 'reply-1', optionId: 'staging' })).toBeNull();
    expect(questionReply([reply], { id: 'missing:question', optionId: 'staging' })).toBeNull();
    expect(questionReply([reply], { id: 'reply-1:question', optionId: 'unknown' })).toBeNull();
    const closed = { ...reply, question: { ...reply.question!, allowOther: false } };
    expect(questionReply([closed], { id: 'reply-1:question', text: 'Mine' })).toBeNull();
  });
});
