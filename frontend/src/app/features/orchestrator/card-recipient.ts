import type { ChatParticipant } from 'coding-agent-chat/core';
import { memberParticipant } from './chat-recipient';
import type { ChatRecipientResponse } from './models/orchestrator.model';

/** AGT-5860: the card's own worker. Its messages go to the run of the card, never into the conversation. */
export const AGENT_RECIPIENT: ChatParticipant = {
  id: 'card-agent', name: 'Agent', role: 'Builds this card', kind: 'agent', avatar: { initials: 'A', colorIndex: 1 },
};

/** A team member with the role id a tab addresses. */
export interface CardMember {
  participant: ChatParticipant;
  roleId: string | null;
}

/** The choice of a person for one card: a member, the Agent, or null for the Studio chat. */
export interface CardRecipientChoice {
  participantId: string | null;
}

// The role is named "Review" in the team; the person who leads it answers here.
const ROLE_NAMES: Readonly<Record<string, string>> = { 'review-lead': 'Review lead' };

/**
 * Who can answer about the card: the members that cover it, then the active
 * members whose own scope does not. A question to them is still allowed, so a
 * cost controller answers on the Cost tab.
 */
export function cardMembers(preview: ChatRecipientResponse | null): readonly CardMember[] {
  if (!preview) return [];
  const askable = (preview.unavailable ?? []).filter(entry => entry.reason === 'not-covering').map(entry => entry.member);
  return [...preview.candidates, ...askable].map(member => {
    const participant = memberParticipant(member);
    const role = ROLE_NAMES[member.roleId ?? ''];
    return { participant: role ? { ...participant, role } : participant, roleId: member.roleId ?? null };
  });
}

/**
 * The recipient beside a card: the person's choice, else the member with the
 * tab's role. Undefined when neither is there, so Studio chooses as elsewhere.
 */
export function cardRecipient(roleId: string, members: readonly CardMember[],
  choice: CardRecipientChoice | undefined): ChatParticipant | null | undefined {
  if (choice?.participantId === null) return null;
  if (choice?.participantId === AGENT_RECIPIENT.id) return AGENT_RECIPIENT;
  const chosen = choice && members.find(member => member.participant.id === choice.participantId);
  return (chosen ?? members.find(member => member.roleId === roleId))?.participant;
}
