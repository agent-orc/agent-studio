import type { ChatRecipientResponse, FollowUpSendBody, LiveChatTurn, OrchestratorChatTurn } from '../../../orchestrator';
import { ALL } from './round-address';
import { entryOf, isOfToday, type RoundDay, type RoundDayText } from './round-day';
import { filled } from './round-page';
import type { RoundProject } from './round-project';
import { ready, type Part, type RoundSeat } from './round-seat';

/** Characters of `pageExcerpt` a member reads (backend `ChatRoundTurn.MaxPageExcerptLength`). */
export const EXCERPT_LIMIT = 4_000;

/** Colleagues the Owner can ask one after the other about one question to the team. */
const COLLEAGUES = 2;

/** Who a question goes to, with the page it is asked on. */
export interface AskedMember {
  /** Null for the Studio chat. */
  readonly id: string | null;
  readonly name: string;
  /** Last segment of the page's address: a role, or `all` for the start page. Each page keeps its own questions. */
  readonly page: string;
  readonly pageTitle: string;
}

/** The member of a role, asked on its own page. */
export function memberAsked(id: string, name: string, role: { readonly id: string; readonly title: string }): AskedMember {
  return { id, name, page: role.id, pageTitle: `Morning round: ${name}, ${role.title}` };
}

/** The chief of staff, asked on the start page for the whole team; the Studio chat while there is none. */
export function teamAsked(chief: { readonly id: string; readonly name: string } | null): AskedMember {
  return { id: chief?.id ?? null, name: chief?.name ?? 'The Studio chat', page: ALL, pageTitle: 'Morning round: the whole team' };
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

/** One member's line for the team: its sentences, the mark and as many sources as fit. */
function teamLine(name: string, text: RoundDayText, limit: number): string {
  const sentences = [...new Set([text.report?.title ?? '', text.say].map(part => filled(part, text.facts).trim()).filter(Boolean))];
  const start = `${name}: ${sentences.join(' ')} (${text.mark}`;
  let sources = '';
  for (const { kind, ref } of text.sources) {
    const next = `${sources ? `${sources}, ` : '; sources: '}${kind} ${ref}`;
    if (start.length + next.length + 1 > limit) break;
    sources = next;
  }
  return `${start.slice(0, limit - 1)}${sources})`;
}

/** What today's round says: the main sentences of the team with marks and sources. Null while the round loads. */
export function teamExcerpt(part: Part<RoundDay | null>, seats: readonly RoundSeat[], now: Date): string | null {
  if (part.state !== 'ready') return part.state === 'loading' ? null : "Today's round could not be read.";
  const day = part.value;
  const lines = isOfToday(day, now) ? seats.flatMap(({ role, member }) => {
    const person = ready(member);
    const text = entryOf(day.members, role.id, person?.id ?? null)?.text;
    return text ? [teamLine(person ? `${person.name}, ${role.title}` : role.title, text, Math.floor(EXCERPT_LIMIT / seats.length) - 1)] : [];
  }) : [];
  return lines.join('\n') || 'No member wrote a text for a round of today.';
}

/** The send body of a question typed in the round. */
export function askBody(text: string, member: AskedMember, project: RoundProject, excerpt: string): FollowUpSendBody {
  return {
    text: text.trim(),
    recipient: { instanceId: member.id },
    navigationContext: {
      pageRef: `apps/morning-round/${project.segment}/${member.page}`,
      pageTitle: member.pageTitle,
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

/** Whether the Owner can go on from the last answer to one more colleague: two for each question typed on the start page. */
export function mayAskColleague(asks: readonly RoundAsk[]): boolean {
  const typed = asks.map(ask => !ask.body.handover).lastIndexOf(true);
  return asks.slice(typed + 1).filter(ask => ask.state === 'answered').length < COLLEAGUES;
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
