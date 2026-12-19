import type { WorkbenchDocument } from '../../../models/project-docs.model';
import { TaskState, type TaskInfo } from '../../../models/task.model';
import { DECISION_OWNER, allConfirmed, type DecisionState } from '../../dossier-reader';

/**
 * AGT-5018, UI-1: the concept review on the card. A concept card waits in Human
 * review; the owner reads the delivered Dossier in the Report and Decisions
 * workspace, confirms each decision there, leaves section comments for one
 * follow-up round and approves the concept, which creates its implementation
 * cards. Pure state, so the tab and its tests share one source.
 */

/** Who confirms the decisions. The team decision coordinator cannot take concept decisions yet. */
export const CONCEPT_DECIDER = DECISION_OWNER;

const MAX_SECTIONS = 200;
const MAX_SECTION_TEXT = 200;
const MAX_NOTE = 4_000;

/** One review comment for the follow-up round, optionally on a named section of the report. */
export interface ConceptComment {
  id: number;
  section: string | null;
  text: string;
}

/** The repository entry path of the card's Dossier, or null when the card names none. */
export function conceptDossierPath(job: TaskInfo): string | null {
  return job.dossier?.path?.trim() || job.conceptDossier?.repoRelativePath?.trim() || null;
}

/** The Concept tab belongs to a concept card that names a workbench. */
export function showsConceptTab(job: TaskInfo | null | undefined): boolean {
  return !!job && job.mode === 'concept' && conceptDossierPath(job) !== null;
}

/** A concept card that waits in Human review for its concept review opens on its Concept tab. */
export function awaitsConceptReview(job: TaskInfo | null | undefined): boolean {
  return !!job?.conceptReview && showsConceptTab(job);
}

/** Approval needs a concept in Human review whose every decision shows a confirmed choice. */
export function canApproveConcept(job: TaskInfo, states: readonly DecisionState[]): boolean {
  return job.state === TaskState.HumanReview && (states.length === 0 || allConfirmed(states));
}

/**
 * The section headings of the report a comment can name, in order, once each.
 * Only headings are read: the report itself stays the one rendered surface.
 */
export function documentSections(document: WorkbenchDocument): string[] {
  const headings = document.workbench.entryFormat === 'markdown'
    ? document.html.split(/\r?\n/).flatMap(line => /^#{1,3}\s+(.+)$/.exec(line.trim())?.[1] ?? [])
    : htmlHeadings(document.html);
  const seen = new Set<string>();
  return headings.map(text => text.replace(/\s+/g, ' ').trim().slice(0, MAX_SECTION_TEXT))
    .filter(text => text.length > 0 && !seen.has(text) && !!seen.add(text))
    .slice(0, MAX_SECTIONS);
}

function htmlHeadings(html: string): string[] {
  if (!html) return [];
  const parsed = new DOMParser().parseFromString(html, 'text/html');
  parsed.querySelectorAll('script,style,template,nav,[data-decision-id]').forEach(element => element.remove());
  return Array.from(parsed.body.querySelectorAll<HTMLElement>('h1,h2,h3')).map(element => element.textContent ?? '');
}

/** The comments that will be sent, in the order they were written. */
export function pendingComments(comments: readonly ConceptComment[]): ConceptComment[] {
  return comments.flatMap(comment => comment.text.trim() ? [{ ...comment, text: comment.text.trim() }] : []);
}

/**
 * The prompt of the one follow-up round the comments become. It names the
 * section of each comment and asks for a revision on top of the delivery.
 */
export function followUpPrompt(document: WorkbenchDocument, comments: readonly ConceptComment[]): string {
  const workbench = document.workbench;
  return [
    `Concept review comments on ${workbench.key ?? workbench.id}: ${workbench.title}.`,
    '',
    `Revise the delivered concept on top of the current delivery at \`${workbench.entryPath}\`.`,
    'Apply every comment below to its section, keep what the comments do not touch, keep the decisions already recorded in the Dossier, and deliver the revised Dossier through the normal concept delivery.',
    '',
    '## Comments',
    ...comments.flatMap((item, index) => [
      '',
      `### Comment ${index + 1}`,
      '',
      `Section: ${item.section ?? 'the whole document'}`,
      '',
      `Comment: ${item.text}`,
    ]),
  ].join('\n');
}

/** The acceptance reason: every confirmed decision, the workbench and the created cards. */
export function approvalNote(document: WorkbenchDocument, states: readonly DecisionState[],
  cardKeys: readonly string[]): string {
  const decisions = states.map(item => `${item.questionId}=${item.confirmed?.join('+') || 'open'}`);
  const note = [
    `Concept approved on the card by the ${CONCEPT_DECIDER.toLowerCase()}.`,
    `Workbench decision ${document.workbench.key ?? document.workbench.id}: ${decisions.join(', ') || 'no open decisions'}.`,
    `Implementation cards: ${cardKeys.join(', ') || 'none proposed'}.`,
  ].join(' ');
  return note.length > MAX_NOTE ? `${note.slice(0, MAX_NOTE - 1)}…` : note;
}
