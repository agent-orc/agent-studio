import {
  participantColorIndex, participantInitials, type ChatMentionCandidate, type ChatParticipant,
} from 'coding-agent-chat/core';
import type { ChatRecipientMember, ChatRecipientResponse, OrchestratorChatTurn } from './models/orchestrator.model';

type ChatContextKind = 'task' | 'workbench' | 'project';

/** What the recipient chip shows for a preview (TM-5, concept cases W1 to W10). */
export interface RecipientChip {
  recipient: ChatParticipant | null;
  reason: string;
  /** Retired or unavailable member named in the draft: the chip takes the warning tone. */
  warning: boolean;
}

const NOUN: Record<ChatContextKind, string> = { task: 'card', workbench: 'Dossier', project: 'project' };

/** The same handle shape the backend resolver reads (`ChatRecipientResolver.HandleMention`). */
const HANDLE_MENTION = /(?<![\w@])@[a-zA-Z0-9][a-zA-Z0-9-]*(?![\w-])/g;

/** Every `@handle` token of a draft, in order. */
export function draftMentions(text: string): string[] {
  return text.match(HANDLE_MENTION) ?? [];
}

/**
 * A team member as a chat participant: name, role and handle without its
 * `@`, with a monogram from the name and one of the eight categorical
 * colours from a stable hash of the instance id (decision TM-D9 option A).
 * The picture of the team file takes the place of the monogram.
 */
export function memberParticipant(member: ChatRecipientMember): ChatParticipant {
  const name = member.name || member.handle;
  return {
    id: member.instanceId,
    name,
    handle: member.handle.replace(/^@/, ''),
    role: member.role || undefined,
    kind: 'agent',
    avatar: { initials: participantInitials(name), colorIndex: participantColorIndex(member.instanceId),
      ...(member.portraitUrl ? { imageUrl: member.portraitUrl } : {}) },
  };
}

/** The member that answered a stored turn, or null for user turns and Studio chat replies. */
export function turnAuthor(turn: OrchestratorChatTurn): ChatParticipant | null {
  if (turn.role !== 'orchestrator' || !turn.memberInstanceId) return null;
  return memberParticipant({
    instanceId: turn.memberInstanceId,
    handle: turn.memberHandle ?? '',
    name: turn.memberName ?? turn.memberHandle ?? 'Team member',
    role: turn.memberRole ?? '',
    portraitUrl: turn.memberPortraitUrl,
  });
}

const UNAVAILABLE: Record<string, (noun: string) => string> = {
  'paused': () => 'Paused',
  'retired': () => 'Retired',
  'inactive': () => 'Not active',
  'out-of-scope': () => 'Does not cover this project',
  'not-covering': noun => `Does not cover this ${noun}`,
};

/** Why a member of {@link ChatRecipientResponse.unavailable} cannot answer in a context of `kind`. */
export function unavailableReason(reason: string, kind: ChatContextKind): string {
  return (UNAVAILABLE[reason] ?? UNAVAILABLE['inactive'])(NOUN[kind]);
}

/**
 * The `@` list: the members covering the context, then the project's other
 * members, disabled with the reason they cannot answer here.
 */
export function recipientMentionCandidates(
  preview: ChatRecipientResponse | null,
  kind: ChatContextKind,
): ChatMentionCandidate[] {
  if (!preview) return [];
  return [
    ...preview.candidates.map(memberParticipant),
    ...(preview.unavailable ?? []).map(entry => ({
      ...memberParticipant(entry.member),
      disabledReason: unavailableReason(entry.reason, kind),
    })),
  ];
}

/** Chip state for a recipient preview of `draft` in a context of `kind`. */
export function recipientChip(
  preview: ChatRecipientResponse | null,
  kind: ChatContextKind,
  draft: string,
): RecipientChip {
  if (!preview) return { recipient: null, reason: '', warning: false };
  const recipient = preview.recipient ? memberParticipant(preview.recipient) : null;
  const chip = (reason: string, warning = false) => ({ recipient, reason, warning });
  const known = new Set([...preview.candidates, ...(preview.unavailable ?? []).map(entry => entry.member)]
    .map(member => member.handle.toLowerCase()));
  const mentions = draftMentions(draft);
  // The handle the draft named: a former handle is nobody's current one.
  const named = (preview.reason === 'alias'
    ? mentions.find(mention => !known.has(mention.toLowerCase()) && mention.toLowerCase() !== preview.aliasOf?.toLowerCase())
    : mentions.find(mention => known.has(mention.toLowerCase()))) ?? mentions[0] ?? 'The named member';
  switch (preview.reason) {
    case 'handle': return chip(`you wrote ${preview.recipient?.handle ?? named}`);
    case 'alias': return chip(`was ${named}`);
    case 'conversation': return chip('continues this conversation');
    case 'coverage': return chip(`covers this ${NOUN[kind]}`);
    case 'multiple': return chip(`${preview.candidates.length} members cover this ${NOUN[kind]}`);
    case 'retired-successor':
      return chip(`${preview.retired?.handle ?? named} is retired · ${preview.successor?.handle ?? ''} took over`, true);
    case 'retired': return chip(`${preview.retired?.handle ?? named} is retired`, true);
    case 'paused': return chip(`${named} is paused`, true);
    case 'inactive': return chip(`${named} is not active`, true);
    case 'out-of-scope': return chip(`${named} does not cover this project`, true);
    default: return chip('');
  }
}
