import type {
  DocumentDecisionEntry,
  WorkbenchDecisionKind,
  WorkbenchDecisionResponse,
  WorkbenchDocument,
} from '../../../models/project-docs.model';
import { TaskState, type TaskInfo } from '../../../models/task.model';
import { discoverWorkbenchDecisionMarkup } from '../../../services/workbench-decision-markup.util';

/**
 * AGT-5018: the concept review on the card. A concept card waits in Human review;
 * the owner decides each open workbench decision as a block, comments on the
 * delivered document per paragraph, and approves the concept, which creates its
 * implementation cards. Pure state, so the tab and its tests share one source.
 */

/** Who decides the blocks. The team decision coordinator cannot take concept decisions yet (Do step 7). */
export const CONCEPT_DECIDER = 'Owner';

const SAFE_ID = /^[A-Za-z0-9_-]{1,80}$/;
const MAX_PARAGRAPHS = 400;
const MAX_PARAGRAPH_TEXT = 2_000;
const MAX_NOTE = 4_000;

interface ConceptBlockOption {
  id: string;
  label: string;
  recommended: boolean;
}

/** A block decided through the workbench prepare and confirm routes. */
interface ConceptBlockDecision {
  optionIds: string[];
  decidedBy: string;
  comment: string | null;
}

export interface ConceptBlock {
  id: string;
  kind: WorkbenchDecisionKind;
  title: string;
  question: string;
  options: ConceptBlockOption[];
  recommendation: string | null;
  reason: string | null;
  decision: ConceptBlockDecision | null;
}

export interface ConceptParagraph {
  index: number;
  kind: 'heading' | 'paragraph';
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

/**
 * One block per workbench decision. Inline decision markup gives the options; a
 * matching `openDecisions` entry adds the question, recommendation and reason. An
 * entry without markup becomes a block of its own. A superseded entry is no block.
 */
export function conceptBlocks(document: WorkbenchDocument): ConceptBlock[] {
  const workbench = document.workbench;
  const markup = discoverWorkbenchDecisionMarkup(workbench.entryFormat === 'markdown' ? '' : document.html);
  const entries = (workbench.decisionEntries ?? []).filter(entry => entry.status !== 'superseded');
  const recorded = new Map((workbench.recordedResponses ?? workbench.decision?.responses ?? [])
    .map(response => [response.decisionId, response]));
  const recordedBy = workbench.decision?.confirmedBy?.trim() || CONCEPT_DECIDER;
  const used = new Set<DocumentDecisionEntry>();

  const blocks = markup.points.map(point => {
    const entry = entries.find(candidate => candidate.decisionId === point.id || candidate.id === point.id);
    if (entry) used.add(entry);
    const authored = markup.responses.find(response => response.decisionId === point.id)?.selectedOptionIds ?? [];
    const recommended = new Set(authored.length > 0 ? authored
      : entry?.recommended && point.options.some(option => option.id === entry.recommended) ? [entry.recommended] : []);
    return block(point.id, point.kind, entry?.title || point.label, entry?.question || point.label,
      point.options.map(option => ({ ...option, recommended: recommended.has(option.id) })), entry,
      recorded.get(point.id), recordedBy);
  });

  for (const entry of entries.filter(candidate => !used.has(candidate))) {
    const id = entry.decisionId?.trim() || entry.id;
    const options = Object.entries(entry.options ?? {});
    if (!SAFE_ID.test(id) || options.length === 0 || !options.every(([option]) => SAFE_ID.test(option))) continue;
    blocks.push(block(id, 'single', entry.title, entry.question || entry.title,
      options.map(([option, label]) => ({ id: option, label: `${option}. ${label}`, recommended: option === entry.recommended })),
      entry, recorded.get(id), recordedBy));
  }
  return blocks;
}

function block(id: string, kind: WorkbenchDecisionKind, title: string, question: string,
  options: ConceptBlockOption[], entry: DocumentDecisionEntry | undefined,
  response: WorkbenchDecisionResponse | undefined, recordedBy: string): ConceptBlock {
  let decision: ConceptBlockDecision | null = null;
  if (response && response.selectedOptionIds.length > 0)
    decision = { optionIds: [...response.selectedOptionIds], decidedBy: recordedBy, comment: response.comment };
  else if (entry?.status === 'decided' && entry.selectedOption)
    decision = { optionIds: [entry.selectedOption], decidedBy: entry.confirmedBy?.trim() || CONCEPT_DECIDER, comment: null };
  return {
    id, kind, title, question, options,
    recommendation: entry?.recommendation?.trim() || null,
    reason: entry?.rationale?.trim() || null,
    decision,
  };
}

export function decidedCount(blocks: readonly ConceptBlock[]): number {
  return blocks.filter(item => item.decision !== null).length;
}

export function allBlocksDecided(blocks: readonly ConceptBlock[]): boolean {
  return blocks.every(item => item.decision !== null);
}

/** Approval needs a concept in Human review whose every block is decided. */
export function canApproveConcept(job: TaskInfo, blocks: readonly ConceptBlock[]): boolean {
  return job.state === TaskState.HumanReview && allBlocksDecided(blocks);
}

/** The options a block starts with: its decision, else its recommendation. */
export function initialSelection(item: ConceptBlock): string[] {
  return item.decision?.optionIds ?? item.options.filter(option => option.recommended).map(option => option.id);
}

/**
 * Every recorded answer plus the new choice. The workbench receipt holds the whole
 * answer set, so a block decision never drops the blocks decided before it.
 */
export function responsesWithChoice(blocks: readonly ConceptBlock[], blockId: string,
  optionIds: readonly string[]): WorkbenchDecisionResponse[] {
  return blocks.flatMap(item => {
    if (item.id === blockId)
      return [{ decisionId: item.id, kind: item.kind, selectedOptionIds: [...optionIds], comment: item.decision?.comment ?? null }];
    return item.decision
      ? [{ decisionId: item.id, kind: item.kind, selectedOptionIds: [...item.decision.optionIds], comment: item.decision.comment }]
      : [];
  });
}

/** The readable paragraphs of the delivered document, in order. Decision markup is a block, not a paragraph. */
export function documentParagraphs(document: WorkbenchDocument): ConceptParagraph[] {
  const texts = document.workbench.entryFormat === 'markdown'
    ? markdownParagraphs(document.html) : htmlParagraphs(document.html);
  return texts.slice(0, MAX_PARAGRAPHS)
    .map((item, index) => ({ index, kind: item.kind, text: item.text.slice(0, MAX_PARAGRAPH_TEXT) }));
}

function htmlParagraphs(html: string): Omit<ConceptParagraph, 'index'>[] {
  if (!html) return [];
  const parsed = new DOMParser().parseFromString(html, 'text/html');
  parsed.querySelectorAll('script,style,template,nav,[data-decision-id]').forEach(element => element.remove());
  const selector = 'h1,h2,h3,h4,p,li,blockquote';
  return Array.from(parsed.body.querySelectorAll<HTMLElement>(selector))
    .filter(element => element.querySelector(selector) === null)
    .map(element => ({
      kind: /^H[1-4]$/.test(element.tagName) ? 'heading' as const : 'paragraph' as const,
      text: element.textContent?.replace(/\s+/g, ' ').trim() ?? '',
    }))
    .filter(item => item.text.length > 0);
}

function markdownParagraphs(markdown: string): Omit<ConceptParagraph, 'index'>[] {
  return markdown.split(/\r?\n\s*\r?\n/)
    .map(chunk => chunk.trim())
    .filter(chunk => chunk.length > 0)
    .map(chunk => /^#{1,6}\s/.test(chunk)
      ? { kind: 'heading' as const, text: chunk.replace(/^#{1,6}\s+/, '').replace(/\s+/g, ' ') }
      : { kind: 'paragraph' as const, text: chunk.replace(/\s+/g, ' ') });
}

/** The paragraph comments that will be sent, in document order. */
export function pendingComments(paragraphs: readonly ConceptParagraph[],
  comments: Readonly<Record<number, string>>): { paragraph: ConceptParagraph; comment: string }[] {
  return paragraphs.flatMap(paragraph => {
    const comment = comments[paragraph.index]?.trim();
    return comment ? [{ paragraph, comment }] : [];
  });
}

/**
 * The prompt of the one follow-up round the comments become. It quotes each
 * comment with its paragraph text and asks for a revision on top of the delivery.
 */
export function followUpPrompt(document: WorkbenchDocument,
  comments: readonly { paragraph: ConceptParagraph; comment: string }[]): string {
  const workbench = document.workbench;
  return [
    `Concept review comments on ${workbench.key ?? workbench.id}: ${workbench.title}.`,
    '',
    `Revise the delivered concept on top of the current delivery at \`${workbench.entryPath}\`.`,
    'Apply every comment below to its paragraph, keep what the comments do not touch, keep the decisions already recorded in the Dossier, and deliver the revised Dossier through the normal concept delivery.',
    '',
    '## Comments',
    ...comments.flatMap((item, index) => [
      '',
      `### Comment ${index + 1}`,
      '',
      'Paragraph:',
      ...item.paragraph.text.split('\n').map(line => `> ${line}`),
      '',
      `Comment: ${item.comment}`,
    ]),
  ].join('\n');
}

/** The acceptance reason: every block decision, the workbench decision and the created cards. */
export function approvalNote(document: WorkbenchDocument, blocks: readonly ConceptBlock[],
  cardKeys: readonly string[]): string {
  const decisions = blocks.map(item => {
    const chosen = item.options.filter(option => item.decision?.optionIds.includes(option.id)).map(option => option.id);
    return `${item.id}=${chosen.join('+') || 'open'}`;
  });
  const note = [
    `Concept approved on the card by the ${CONCEPT_DECIDER.toLowerCase()}.`,
    `Workbench decision ${document.workbench.key ?? document.workbench.id}: ${decisions.join(', ') || 'no open decisions'}.`,
    `Implementation cards: ${cardKeys.join(', ') || 'none proposed'}.`,
  ].join(' ');
  return note.length > MAX_NOTE ? `${note.slice(0, MAX_NOTE - 1)}…` : note;
}
