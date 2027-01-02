import type { CardFocus } from '../../../../models/card-focus.model';
import { buildChatNavigationContext } from '../../chat-navigation-context';
import { buildOrchestratorContextEnvelope } from '../../orchestrator-context-envelope';
import type { OrchestratorContextReference } from '../../models/orchestrator.model';
import type { FollowUpSendBody } from '../../state/orchestrator-chat-follow-ups.store';

/** What the composer showed when the person sent: read before any await. */
export interface ChatSendSnapshot {
  contextKey: string;
  text: string;
  /** CH-9: the structured answer to an earlier question, when the message is an option choice. */
  answer?: FollowUpSendBody['answer'];
  capturedAt: Date;
  /** Null when project scope leaves the automatic context out once. */
  navigation: Omit<Parameters<typeof buildChatNavigationContext>[0], 'now'> | null;
  explicitReferences: OrchestratorContextReference[];
  cliType: string | null;
  model: string | null;
  thinkingLevel: FollowUpSendBody['thinkingLevel'];
  selectionSource: FollowUpSendBody['selectionSource'];
  /** TM-5: the recipient chosen in the composer for this message; absent lets the backend resolve it. */
  recipient?: FollowUpSendBody['recipient'];
  /** AGT-5102: the handover offer this message confirms; the offered member answers instead of the recipient. */
  handover?: FollowUpSendBody['handover'];
  /** AGT-5860: the part of the open card the message is about. */
  focus?: CardFocus | null;
  /** AGT-5437: the message was sent with the Artifact switch on. */
  artifact?: boolean;
}

/**
 * One send body for the turns route and the follow-up queue (CH-6). MC-2:
 * the body is routed to the current context thread, so a task page's turns
 * accumulate in, and read back from, their own history.
 */
export function buildChatSendBody(snapshot: ChatSendSnapshot): FollowUpSendBody {
  const now = () => snapshot.capturedAt;
  const navigationContext = snapshot.navigation ? buildChatNavigationContext({ ...snapshot.navigation, now }) : null;
  return {
    text: snapshot.text,
    navigationContext,
    contextEnvelope: buildOrchestratorContextEnvelope(snapshot.contextKey, navigationContext,
      snapshot.explicitReferences, now, snapshot.focus),
    cliType: snapshot.cliType,
    model: snapshot.model,
    thinkingLevel: snapshot.thinkingLevel,
    selectionSource: snapshot.selectionSource,
    ...(snapshot.artifact ? { artifact: true } : {}),
    ...(snapshot.answer ? { answer: snapshot.answer } : {}),
    ...(snapshot.handover ? { handover: snapshot.handover }
      : snapshot.recipient ? { recipient: snapshot.recipient } : {}),
  };
}
