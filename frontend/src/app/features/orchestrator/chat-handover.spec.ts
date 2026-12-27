import { describe, expect, it } from 'vitest';
import { handoverReply } from './chat-handover';
import type { ChatHandover, OrchestratorChatTurn } from './models/orchestrator.model';
import { buildOrchestratorConversationEvents } from './components/orchestrator-side-sheet/orchestrator-side-sheet.util';

const handover: ChatHandover = {
  fromInstanceId: 'quality', toInstanceId: 'reliability',
  reason: 'The failing check is a deploy probe.', summary: 'The probe times out on staging.',
  fromHandle: '@quinn-alpha', fromName: 'Quinn', toHandle: '@rhea-alpha', toName: 'Rhea',
};
const asked: OrchestratorChatTurn = { id: 'user-1', ts: '2026-12-21T10:00:00Z', role: 'user', text: 'Why does it fail?' };
const offered: OrchestratorChatTurn = {
  id: 'reply-1', ts: '2026-12-21T10:00:01Z', role: 'orchestrator', text: 'Reliability owns the probe.',
  memberInstanceId: 'quality', memberHandle: '@quinn-alpha', memberName: 'Quinn', handover,
};
const confirmedTurn: OrchestratorChatTurn = {
  id: 'user-2', ts: '2026-12-21T10:00:02Z', role: 'user', text: 'Continue with @rhea-alpha.', handover,
};
const answered: OrchestratorChatTurn = {
  id: 'reply-2', ts: '2026-12-21T10:00:03Z', role: 'orchestrator', text: 'I take over.',
  memberInstanceId: 'reliability', memberHandle: '@rhea-alpha', memberName: 'Rhea',
};

function events(turns: OrchestratorChatTurn[]) {
  return buildOrchestratorConversationEvents(turns, [], [], 'demo', 'project:demo');
}

describe('chat handover (AGT-5102)', () => {
  it('offers Continue with @to and the reason below the member reply', () => {
    const projected = events([asked, offered]);
    expect(projected.map(event => event.id)).toEqual(['user-1', 'reply-1', 'reply-1:handover-offer']);
    expect(projected[2]).toMatchObject({
      kind: 'question.options',
      question: '@quinn-alpha proposes a handover: The failing check is a deploy probe.',
      options: [{ id: 'continue', label: 'Continue with @rhea-alpha', recommended: true }],
      allowFreeText: false,
      answer: null,
    });
  });

  it('renders the divider after the confirming turn and shows the offer as taken', () => {
    const projected = events([asked, offered, confirmedTurn, answered]);
    expect(projected.map(event => event.id))
      .toEqual(['user-1', 'reply-1', 'reply-1:handover-offer', 'user-2', 'user-2:handover', 'reply-2']);
    expect(projected[2]).toMatchObject({ answer: { optionId: 'continue' } });
    expect(projected[4]).toMatchObject({
      kind: 'conversation.handover',
      from: { id: 'quality', handle: 'quinn-alpha', name: 'Quinn', kind: 'agent' },
      to: { id: 'reliability', handle: 'rhea-alpha', name: 'Rhea', kind: 'agent' },
      reason: 'The failing check is a deploy probe.',
      summary: 'The probe times out on staging.',
    });
  });

  it('drops an offer once a later answer exists without a confirmation', () => {
    const later: OrchestratorChatTurn = { ...answered, memberInstanceId: 'quality' };
    expect(events([asked, offered, { ...asked, id: 'user-3' }, later]).map(event => event.id))
      .not.toContain('reply-1:handover-offer');
  });

  it('keeps the offer open after a second opinion on the same question (AGT-5103)', () => {
    const opinion: OrchestratorChatTurn = { ...answered, opinion: { role: 'second-opinion', questionTurnId: 'user-1', turns: 2 } };
    expect(events([asked, offered, opinion]).find(event => event.id === 'reply-1:handover-offer'))
      .toMatchObject({ answer: null });
  });

  it('names the retired member when the offer went to its successor', () => {
    const successor = { ...offered, handover: { ...handover, retiredHandle: '@mara-alpha' } };
    expect(events([asked, successor])[2]).toMatchObject({
      question: '@quinn-alpha proposes a handover: The failing check is a deploy probe. @mara-alpha is retired; @rhea-alpha took over its role.',
    });
  });

  it('turns the click into a confirming message for the offer turn only', () => {
    expect(handoverReply([asked, offered], { id: 'reply-1:handover-offer', optionId: 'continue' })).toEqual({
      message: { id: 'handover:reply-1', text: 'Continue with @rhea-alpha.', attachments: [] },
      handover: { turnId: 'reply-1' },
    });
    expect(handoverReply([asked, offered], { id: 'reply-1:question', optionId: 'continue' })).toBeNull();
    expect(handoverReply([asked], { id: 'reply-1:handover-offer', optionId: 'continue' })).toBeNull();
  });
});
