import { identityKindOf } from '../../../../../components/identity-chip/identity-display';
import {
  askedText, countText, dueOf, kindName, sentenceStart, waitingCards, waitingText, type DecideItem, type DecideKindName, type DecideQuestion,
} from '../../../../decide';
import { evidenceValue } from '../../../../operator-attention';
import { momentText, roleId, type TeamMember } from '../../../models/team-brief';

/** The sign beside the word that names the kind of an item. */
export const KIND_ICONS: Readonly<Record<DecideKindName, string>> = {
  Question: 'M9 9a3 3 0 1 1 4.2 2.7c-.8.4-1.2 1-1.2 1.9M12 17h.01',
  Result: 'm5 12.5 4.5 4.5L19 7.5',
  Stuck: 'M12 7v6M12 17h.01',
  Permission: 'M6.5 11h11v8h-11zM9 11V8a3 3 0 0 1 6 0v3',
  Document: 'M6 3h8l4 4v14H6zM14 3v4h4',
};
/** Rows of the details that only name a card by its key; the phone shows titles instead. */
const KEY_FACTS = new Set(['Card', 'Cards that wait']);

/** "2 cards wait for it", or an empty text. */
function heldBy(item: DecideItem): string {
  const held = item.heldCards ?? 0;
  return held === 0 ? '' : held === 1 ? '1 card waits for it' : `${held} cards wait for it`;
}

/** "Question · 2 cards wait for it" */
export function rowText(item: DecideItem, nowMs: number): string {
  const team = item.occurrenceId.startsWith('team-rights.ending|') ? 'Without it the team stops' : '';
  return [kindName(item), askedText(item), heldBy(item) || (item.ownerReason ? 'Only you can accept it' : '') || team || waitingText(item, nowMs)]
    .filter(Boolean).join(' · ');
}

/** "Until tomorrow, 09:00. Then the request expires.", or null without a date. */
export function dueText(item: DecideItem, now: Date): string | null {
  const due = dueOf(item);
  if (!due) return null;
  const moment = momentText(due.at.toISOString(), now);
  const when = due.wholeDay ? moment.replace(/ \d\d:\d\d$/, '') : moment.replace(/ (\d\d:\d\d)$/, ', $1');
  const text = due.at < now ? `It was due ${when}.` : due.wholeDay ? `${sentenceStart(when)}.` : `Until ${when}.`;
  return [text, item.dueReason].filter(Boolean).join(' ');
}

/** Why this person is asked, or null when the server does not say it. */
export function whyYou({ kind, item, detail }: DecideQuestion): string | null {
  if (item.ownerReason) return item.ownerReason.sentence;
  if (item.member) return `${sentenceStart(askedText(item))}.`;
  if (kind === 'hire') return 'Only the owner can hire a new member.';
  if (kind === 'approval') return 'The agent may not do this step without an owner.';
  if (item.group === 'stuck') return 'The card cannot go on without an answer.';
  if (item.group === 'accept') return 'A person has to accept finished work.';
  const decider = detail?.requiredDecider;
  if (kind === 'elsewhere' || !decider || decider === 'operator') return null;
  return /^(role:)?owner$/.test(decider) ? 'Only the owner can decide this.' : decider.startsWith('role:') ? 'Your role decides this.' : 'The question goes to you by name.';
}

/** The number of cards that wait, and their titles when the server names them. */
export function waitsOf(question: DecideQuestion): { readonly text: string; readonly cards: readonly { key: string; title: string }[] } | null {
  const cards = waitingCards(question);
  const count = cards.length || (question.item.heldCards ?? 0);
  return count === 0 ? null : { text: countText(count, 'card', 'cards'), cards };
}

export interface DecideAdvice {
  readonly member: { readonly id: string; readonly name: string; readonly role: string; readonly workspaceId?: string } | null;
  readonly option: string;
  readonly reason: string | null;
}

/** Who recommends what and why. The name stands only for a member of the team that asked the question. */
export function adviceOf(question: DecideQuestion, members: readonly TeamMember[]): DecideAdvice | null {
  const option = question.options.find(candidate => candidate.recommended);
  if (!option) return null;
  const advice = question.detail ? evidenceValue(question.detail.recommendation) : null;
  const requester = question.detail ? evidenceValue(question.detail.requester) ?? '' : '';
  const id = identityKindOf(requester) === 'team-member' ? requester.split(/[:/]/)[1] : undefined;
  // The actor carries the ID of the member or, for the only member of a role, the role.
  const sameRole = members.filter(row => roleId(row.role) === id);
  const asking = question.item.member;
  const member = asking ? { ...asking, id: asking.instanceId } : (question.kind !== 'card' ? null
    : members.find(row => id ? row.id === id : row.name === requester) ?? (sameRole.length === 1 ? sameRole[0] : null));
  return { member, option: option.label, reason: (advice && evidenceValue(advice.reason)) || null };
}

/** The member of the team behind a recommendation; a question of a member names it only by its id. */
export function adviserOf(question: DecideQuestion, members: readonly TeamMember[]): TeamMember | null {
  const member = adviceOf(question, members)?.member;
  const asked = question.item.member;
  return (member && members.find(row => asked ? row.id === asked.instanceId : row === member)) ?? null;
}

/** The rows of "Details and proof" a person can read; machine names stay out. */
export function readableFacts(question: DecideQuestion): DecideQuestion['facts'] {
  return question.facts.filter(fact => !KEY_FACTS.has(fact.label) && !(fact.label === 'Asked by' && /[:@|]/.test(fact.value)));
}
