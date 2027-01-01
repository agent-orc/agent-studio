import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { ROUND_ROLE_TITLES, type RoundRoleId } from '../../../../domain/morning-round/round-roles';
import type { DecideItem, DecideOption, DecideQuestion } from '../../../decide';
import { filled } from './round-page';
import type { RoundProject } from './round-project';
import type { RoundStoredText } from './round-record';
import type { StepUpTarget } from '../../../../models/step-up.model';
import { counted } from './round-text';

/** What became of a chosen answer; null while it was not sent. */
export type RoundResult =
  | { readonly kind: 'sending' | 'sent' | 'changed' }
  /** The second factor confirms exactly this request. */
  | { readonly kind: 'waits'; readonly target: StepUpTarget }
  | { readonly kind: 'failed'; readonly message: string };

/** One question of the round with the answer the person chose on the open page. */
export interface RoundRow {
  readonly id: string;
  readonly item: DecideItem;
  /** Id of the role on whose page the question stands. */
  readonly role: RoundRoleId;
  /** The question as the person read it; null before it was read. */
  readonly question: DecideQuestion | null;
  readonly read: 'loading' | 'ready' | 'failed';
  readonly chosen: readonly DecideOption[];
  readonly result: RoundResult | null;
  /** False when the question does not wait any more. */
  readonly waiting: boolean;
}

/**
 * The questions of the round: those of the project, and those of the whole
 * workspace, such as the approval of an operator request, which name no project.
 * A team member asks for its own workspace only.
 */
export function isRoundQuestion(item: DecideItem, project: RoundProject): boolean {
  return item.group === 'questions' && (item.project ? item.project === project.id
    : !item.member || item.member.workspaceId === project.workspaceId);
}

/** Words of a title that make it a question about a release or a deploy. */
const RELEASE = /\b(?:releas(?:e|es|ed|ing)|(?:re)?deploy(?:s|ed|ing|ment|ments)?|roll(?:s|ed|ing)?[ -]?backs?|production)\b/i;

/**
 * The page a question stands on: a release or a deploy belongs to the release
 * manager, an incident of an environment to deployment and hosting, everything
 * else to the chief of staff. The occurrence ID starts with the type of the
 * question; approvals, cards and documents say what they are about in the title.
 * A question of a member stands on its own page; `holders` names the member on the
 * page of each role. One without a page here goes to the chief of staff.
 */
export function roleOfQuestion(item: DecideItem, holders: ReadonlyMap<string, string | null>): RoundRoleId {
  const { member } = item;
  if (member) return ROUND_ROLE_TITLES.find(({ id }) => id === member.roleId && holders.get(id) === member.instanceId)?.id ?? 'chief-of-staff';
  const [type] = item.occurrenceId.split('|');
  if (type === 'environment.incident-open') return 'deployment-hosting';
  return type === 'release.pending' || RELEASE.test(item.title) ? 'release-manager' : 'chief-of-staff';
}

/** The person has to answer: nothing is chosen, or the server did not take what was chosen. */
export function isUnanswered(row: RoundRow): boolean {
  return row.waiting && (row.chosen.length === 0 || row.result?.kind === 'failed');
}

/** Whether "Send" sends the row; an answer that waits for the second factor goes after its confirmation. */
export function isSendable(row: RoundRow): boolean {
  return row.chosen.length > 0 && (row.result === null || row.result.kind === 'failed');
}

/** Why the round cannot answer a question itself, or null. */
export function blockedText(question: DecideQuestion, readOnly: boolean): string | null {
  return readOnly ? 'This is the public demo. You cannot answer here.' : question.blocked ?? null;
}

export function answerable(question: DecideQuestion, readOnly: boolean): boolean {
  return !readOnly && question.kind !== 'elsewhere';
}

/** The same question with the same options, so a chosen answer still fits it. */
export function sameQuestion(a: DecideQuestion, b: DecideQuestion): boolean {
  const content = ({ kind, title, text, multiple, blocked, options }: DecideQuestion) =>
    JSON.stringify([kind, title, text, !!multiple, blocked ?? null, options]);
  return content(a) === content(b);
}

/** The question in full, or as the list has it before it was read. */
export function titleOf(row: RoundRow): string {
  return row.question?.title ?? row.item.title;
}

export function chosenText(row: RoundRow): string {
  return row.chosen.map(option => option.label).join(', ');
}

/** What the chosen options lead to; empty when the question does not say. */
export function consequenceText(row: RoundRow): string {
  return row.chosen.map(option => option.text?.trim()).filter(Boolean).join(' ');
}

/** A member with the text that may explain decisions. */
export interface NoteAuthor { readonly name: string; readonly text: RoundStoredText }

/** What an option leads to in the words of a member. */
export interface RoundNote { readonly optionId: string; readonly name: string; readonly consequence: string }

/**
 * The notes on a question, one per option, the first author wins. A note names the subject only, so it fits
 * none of several questions of one document.
 */
export function notesFor(row: RoundRow, rows: readonly RoundRow[], authors: readonly NoteAuthor[]): readonly RoundNote[] {
  const { subjectKey, subjectKind, project } = row.item;
  if (subjectKind === 'dossier' && rows.some(other => other.id !== row.id && other.item.subjectKind === 'dossier'
    && other.item.subjectKey === subjectKey && other.item.project === project)) return [];
  const notes = authors.flatMap(({ name, text }) => text.decisionNotes.filter(note => note.subjectKey === subjectKey)
    .map(note => ({ optionId: note.optionId, name, consequence: filled(note.consequence, text.facts) })));
  return notes.filter((note, index) => notes.findIndex(other => other.optionId === note.optionId) === index);
}

const RESULTS: Readonly<Record<RoundResult['kind'], { readonly label: string; readonly tone: StatusTone }>> = {
  sending: { label: 'Sending', tone: 'running' },
  sent: { label: 'Sent', tone: 'success' },
  waits: { label: 'Waits for you', tone: 'warning' },
  changed: { label: 'Changed since you read it', tone: 'warning' },
  failed: { label: 'Not sent', tone: 'danger' },
};

export function resultState(result: RoundResult): { readonly label: string; readonly tone: StatusTone } {
  return RESULTS[result.kind];
}

/** The headline of the minutes. */
export function minutesTitle(rows: readonly RoundRow[]): string {
  const sent = rows.filter(row => row.result?.kind === 'sent').length;
  if (rows.length === 0) return 'No decision waits for you.';
  if (sent === rows.length) return 'All sent. Have a good day.';
  if (sent > 0) return `${sent} sent, ${rows.length - sent} still open.`;
  return `${rows.filter(row => row.chosen.length > 0).length} of ${counted(rows.length, 'decision', 'decisions')} answered.`;
}
