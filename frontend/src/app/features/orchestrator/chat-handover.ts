import type { ChatParticipant, ConversationHandoverEvent, QuestionOptionsEvent, RawLineRange } from 'coding-agent-chat/core';
import { questionReply, type QuestionChoice } from './chat-question';
import { memberParticipant } from './chat-recipient';
import type { ChatHandover, ChatQuestionAnswer, OrchestratorChatTurn } from './models/orchestrator.model';

/** Event id suffixes of the offer block after a member reply and the divider after the confirming user turn. */
const OFFER_EVENT_SUFFIX = ':handover-offer';
const DIVIDER_EVENT_SUFFIX = ':handover';
const CONTINUE_OPTION = 'continue';

function handoverParticipant(instanceId: string, handle: string | null | undefined, name: string | null | undefined): ChatParticipant {
  return memberParticipant({ instanceId, handle: handle ?? '', name: name ?? handle ?? 'Team member', role: '' });
}

/** True when a later user turn confirmed this offer. */
function confirmed(turn: OrchestratorChatTurn, laterTurns: readonly OrchestratorChatTurn[]): boolean {
  const offer = turn.handover;
  return !!offer && laterTurns.some(later => later.role === 'user'
    && later.handover?.fromInstanceId === offer.fromInstanceId && later.handover.toInstanceId === offer.toInstanceId);
}

/**
 * AGT-5102: a member's handover offer as one option `Continue with @to` with
 * the reason, below its reply. Only the latest answer's offer can be taken;
 * a confirmed offer shows the choice read-only, an outdated one is dropped.
 */
export function handoverOfferEvent(
  turn: OrchestratorChatTurn,
  laterTurns: readonly OrchestratorChatTurn[],
  rawRange: RawLineRange,
): QuestionOptionsEvent | null {
  const offer = turn.handover;
  if (turn.role !== 'orchestrator' || !offer) return null;
  const taken = confirmed(turn, laterTurns);
  const answeredLater = laterTurns.some(later => later.role === 'orchestrator' && later.text.trim());
  if (!taken && answeredLater) return null;
  const from = offer.fromHandle ?? turn.memberHandle ?? 'The member';
  const to = offer.toHandle ?? 'the next member';
  const retired = offer.retiredHandle ? ` ${offer.retiredHandle} is retired; ${to} took over its role.` : '';
  return {
    id: `${turn.id}${OFFER_EVENT_SUFFIX}`,
    kind: 'question.options',
    timestamp: turn.ts,
    rawRange,
    question: `${from} proposes a handover: ${offer.reason}${retired}`,
    options: [{ id: CONTINUE_OPTION, label: `Continue with ${to}`, recommended: true }],
    allowFreeText: false,
    answer: taken ? { optionId: CONTINUE_OPTION } : null,
  };
}

/** AGT-5102: the library `conversation.handover` divider after the user turn that confirmed a handover. */
export function handoverDividerEvent(turn: OrchestratorChatTurn, rawRange: RawLineRange): ConversationHandoverEvent | null {
  const handover = turn.handover;
  if (turn.role !== 'user' || !handover) return null;
  return {
    id: `${turn.id}${DIVIDER_EVENT_SUFFIX}`,
    kind: 'conversation.handover',
    timestamp: turn.ts,
    rawRange,
    from: handoverParticipant(handover.fromInstanceId, handover.fromHandle, handover.fromName),
    to: handoverParticipant(handover.toInstanceId, handover.toHandle, handover.toName),
    reason: handover.reason,
    ...(handover.summary?.trim() ? { summary: handover.summary } : {}),
  };
}

/** A click on `Continue with @to` as the next user message and the offer it confirms. */
export interface HandoverReply {
  message: { id: string; text: string; attachments: [] };
  handover: { turnId: string };
}

/** The confirming message for an offer choice, or null when the choice is not an open handover offer. */
export function handoverReply(turns: readonly OrchestratorChatTurn[], choice: { id: string; optionId?: string }): HandoverReply | null {
  if (!choice.id.endsWith(OFFER_EVENT_SUFFIX) || choice.optionId !== CONTINUE_OPTION) return null;
  const turnId = choice.id.slice(0, -OFFER_EVENT_SUFFIX.length);
  const offer: ChatHandover | null | undefined = turns.find(turn => turn.id === turnId)?.handover;
  if (!offer) return null;
  return {
    message: { id: `handover:${turnId}`, text: `Continue with ${offer.toHandle ?? 'the proposed member'}.`, attachments: [] },
    handover: { turnId },
  };
}

/** What an option click adds to the send body: a question answer (CH-9) or a handover confirmation. */
export interface ChoiceBody {
  answer?: ChatQuestionAnswer;
  handover?: HandoverReply['handover'];
}

/** The next user message for an option click on a handover offer or a question, or null when it matches neither. */
export function chosenReply(
  turns: readonly OrchestratorChatTurn[],
  choice: QuestionChoice,
): { message: HandoverReply['message']; body: ChoiceBody } | null {
  const handover = handoverReply(turns, choice);
  if (handover) return { message: handover.message, body: { handover: handover.handover } };
  const reply = questionReply(turns, choice);
  return reply ? { message: { ...reply.message, attachments: [] }, body: { answer: reply.answer } } : null;
}
