import type { DecideQuestion } from '../../decide';
import type { VoicePlace, VoiceQuestion } from '../../voice-conversation';
import {
  goalState, lastRunText, memberState, nextRunText, responsibleOf, roleId, sessionText, stepsText, teamLead,
  type TeamBrief, type TeamChat, type TeamMember,
} from './team-brief';

/** The longest text the server takes. */
const MAX_TEXT = 12_000;
const MAX_RESULTS = 10;

/** A member who can answer: by voice in the project, or in its chat. */
export interface TalkPerson {
  readonly id: string;
  readonly name: string;
  /** Id of the role, for the portrait. */
  readonly role: string;
  readonly handle: string;
  readonly project: string;
}

/** Whom the person talks with and what the page shows at that moment. */
export interface TalkTopic {
  readonly person: TalkPerson;
  readonly place: VoicePlace;
  readonly title: string;
  readonly text: string;
  readonly questions?: readonly VoiceQuestion[];
}

/** `project` is the one of a question; the member asked it there, so it answers there. */
export function talkPerson(member: TeamMember | null | undefined, chat: TeamChat | null | undefined = member?.chat, project?: string): TalkPerson | null {
  return member && chat ? { id: member.id, name: member.name, role: roleId(member.role), handle: chat.handle, project: project ?? chat.projectName } : null;
}

/** The chief of staff speaks for the Studio on Today and for the team on Team. */
export function chiefOfStaff(brief: TeamBrief | null): TalkPerson | null {
  return talkPerson(brief?.members.find(member => member.chat && roleId(member.role) === 'chief-of-staff'));
}

/** One text from its parts, without the empty ones. */
export function talkText(...parts: readonly (string | null | undefined | false)[]): string {
  return parts.filter(Boolean).join('\n').slice(0, MAX_TEXT);
}

/** "Heading" with one row per line; empty without rows. */
export function talkList(heading: string, rows: readonly string[]): string {
  return rows.length > 0 ? [`${heading}:`, ...rows.map(row => `- ${row}`)].join('\n') : '';
}

export function questionTopic(person: TalkPerson, question: DecideQuestion, shown: { why: string | null; waits: string | null; due: string | null }): TalkTopic {
  const { item, title } = question;
  return {
    person, place: 'question', title, questions: [{ id: item.occurrenceId, title }],
    text: talkText(`Question 1: ${title}`, question.text, shown.why && `Why the Owner is asked: ${shown.why}`,
      shown.waits && `Waits for the answer: ${shown.waits}`, shown.due && `When: ${shown.due}`,
      talkList('Possible answers', question.options.map(option =>
        [`${option.label}.`, option.recommended && `Recommended by ${person.name}.`, option.text].filter(Boolean).join(' '))),
      talkList('What else is known', question.facts.map(fact => `${fact.label}: ${fact.value}`)),
      question.blocked && `This question cannot be answered on the phone: ${question.blocked}`),
  };
}

function memberLines(member: TeamMember, now: Date): string {
  return [`${member.name}, ${member.role}: ${memberState(member).label}.`, sessionText(member) && `${sessionText(member)}.`,
    `Last result: ${lastRunText(member, now)}`, nextRunText(member, now)].filter(Boolean).join(' ');
}

export function teamTopic(person: TalkPerson, brief: TeamBrief, now: Date): TalkTopic {
  const names = new Map(brief.members.map(member => [member.id, member.name]));
  return {
    person, place: 'team', title: 'The team',
    text: talkText(teamLead(brief), talkList('Members', brief.members.map(member => memberLines(member, now))),
      talkList('What the team did', brief.activity.slice(0, MAX_RESULTS).map(result => `${names.get(result.member) ?? 'A former member'}: ${result.text}`)),
      talkList('Goals', brief.goals.map(goal => `${goal.title}: ${goalState(goal, brief.team.canRenew).label}`
        + (goal.kind === 'goal' ? `, ${stepsText(goal)}, answers for it: ${goal.responsible ? responsibleOf(goal.responsible).name ?? 'nobody' : 'not known'}` : '')))),
  };
}

/** `purpose` is known only on the page of the member. */
export function memberTopic(person: TalkPerson, member: TeamMember, brief: TeamBrief | null, now: Date, purpose = ''): TalkTopic {
  return {
    person, place: 'member', title: `The work of ${member.name}`,
    text: talkText(memberLines(member, now), purpose && `Purpose: ${purpose}`,
      talkList('Last results', (brief?.activity ?? []).filter(result => result.member === member.id).map(result => result.text)),
      talkList('Goals this member answers for', (brief?.goals ?? []).filter(goal => goal.responsible?.instanceId === member.id)
        .map(goal => `${goal.title}: ${goalState(goal, brief!.team.canRenew).label}, ${stepsText(goal)}`))),
  };
}
