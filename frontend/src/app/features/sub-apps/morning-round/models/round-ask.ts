import type { ChatRecipientResponse, FollowUpSendBody, LiveChatTurn, OrchestratorChatTurn } from '../../../orchestrator';
import type { RoundProject } from './round-project';

/** Characters of `pageExcerpt` a member reads (backend `ChatRoundTurn.MaxPageExcerptLength`). */
export const EXCERPT_LIMIT = 4_000;

/** The member a question goes to, with the page it is asked on. */
export interface AskedMember {
  readonly id: string;
  readonly name: string;
  readonly roleId: string;
  readonly roleTitle: string;
}

export interface PreparedAnswer { readonly question: string; readonly answer: string }

/** The key of the project chat; the server finds a project chat by the project's name. */
export function projectChat(project: RoundProject): string {
  return `project:${project.name}`;
}

/** What the member's page says and which prepared questions were opened on it; the newest ones stay when not all fit. */
export function pageExcerpt(name: string, sentence: string, opened: readonly PreparedAnswer[]): string {
  let excerpt = (sentence.trim() && `${name} says: ${sentence.trim()}`).slice(0, EXCERPT_LIMIT);
  const rows: string[] = [];
  let left = EXCERPT_LIMIT - excerpt.length;
  for (const { question, answer } of [...opened].reverse()) {
    const row = `\nOpened question: ${question}\nPrepared answer: ${answer}`;
    if (row.length > left) break;
    rows.unshift(row);
    left -= row.length;
  }
  excerpt += rows.join('');
  return excerpt.trim();
}

/** The send body of a question typed on a member's page. */
export function askBody(text: string, member: AskedMember, project: RoundProject, excerpt: string): FollowUpSendBody {
  return {
    text: text.trim(),
    recipient: { instanceId: member.id },
    navigationContext: {
      pageRef: `apps/morning-round/${project.segment}/${member.roleId}`,
      pageTitle: `Morning round: ${member.name}, ${member.roleTitle}`,
      pageExcerpt: excerpt,
    },
  };
}

/** Whether the member can answer in the project chat, as the server's preview says. */
export function cannotAnswer(
  preview: ChatRecipientResponse, member: Pick<AskedMember, 'id' | 'name'>, words: (reason: string) => string,
): string | null {
  if (preview.candidates.some(candidate => candidate.instanceId === member.id)) return null;
  const listed = preview.unavailable?.find(entry => entry.member.instanceId === member.id);
  if (!listed) return `${member.name} is not in the chat of this project.`;
  const reason = words(listed.reason);
  return `${member.name} cannot answer here: ${reason.charAt(0).toLowerCase()}${reason.slice(1)}.`;
}

/**
 * One question asked in this visit. `sending` until the server has it, `waiting` in the queue of the
 * chat, `running` while the member answers; `unsent` was refused before it reached the chat.
 */
export interface RoundAsk {
  readonly id: number;
  readonly chat: string;
  readonly member: AskedMember;
  readonly body: FollowUpSendBody;
  readonly state: 'sending' | 'waiting' | 'running' | 'answered' | 'stopped' | 'failed' | 'unsent';
  /** Its place in the queue of the chat. */
  readonly queued: { readonly id: string; readonly at: string } | null;
  /** The queue stands still, so nothing sends the question by itself. */
  readonly stuck: boolean;
  readonly turnId: string | null;
  /** The turn as it ended; while it runs the turn store has it. */
  readonly turn: LiveChatTurn | null;
  /** The stored answer; it alone carries the mark and a handover. */
  readonly reply: OrchestratorChatTurn | null;
  /** The chat could not be read after the answer. */
  readonly unread: boolean;
  readonly error: string | null;
}

export function isOpen(ask: RoundAsk): boolean {
  return ask.state === 'sending' || ask.state === 'waiting' || ask.state === 'running';
}

/** The text a turn has so far: its finished messages and the one being written. */
export function writtenSoFar(turn: LiveChatTurn | null): string {
  return turn ? [...turn.messages, turn.draft].filter(part => part.trim()).join('\n\n') : '';
}

/** The stored question that left the queue after `queuedAt`, and its answer. "Send now" in the chat adds words before the question. */
export function storedAnswer(
  turns: readonly OrchestratorChatTurn[], question: string, queuedAt: string,
): OrchestratorChatTurn | null {
  const index = turns.map(turn => turn.role === 'user' && Date.parse(turn.ts) >= Date.parse(queuedAt)
    && turn.text.trim().endsWith(question.trim())).lastIndexOf(true);
  if (index < 0) return null;
  const later = turns.slice(index + 1).filter(turn => turn.role === 'orchestrator');
  return later.find(turn => turn.contextReceipt?.userTurnId === turns[index].id) ?? later[0] ?? null;
}
