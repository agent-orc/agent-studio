import type {
  DocumentDecisionEntry,
  WorkbenchDecisionKind,
  WorkbenchDecisionResponse,
  WorkbenchDocument,
} from '../../../models/project-docs.model';
import { addedComment, recordedComment, withAddedComment } from '../../../services/workbench-decision-comment.util';
import { discoverWorkbenchDecisionMarkup } from '../../../services/workbench-decision-markup.util';

/**
 * UI-1 (decisions UI-D1, UI-D2): one decision state per Dossier question, shared
 * by the report, the decision rail and Documents. A recommendation is never a
 * confirmation: a question counts as confirmed only when the Dossier records the
 * shown choice. A choice made in this browser stays `marked` until it is
 * confirmed. Pure state, so every surface and its tests share one source.
 */

/** Who confirms concept decisions when no other actor is named. */
export const DECISION_OWNER = 'Owner';

const SAFE_ID = /^[A-Za-z0-9_-]{1,80}$/;
const MAX_NOTE = 20_000;

/** `open`: nothing confirmed and no own choice; `marked`: an own choice not confirmed yet; `confirmed`: the Dossier records the shown choice. */
type DecisionStatus = 'open' | 'marked' | 'confirmed';

interface DecisionOption {
  id: string;
  label: string;
  recommended: boolean;
}

export interface DecisionState {
  questionId: string;
  kind: WorkbenchDecisionKind;
  title: string;
  question: string;
  options: DecisionOption[];
  /** The recommended option ids. */
  recommended: string[];
  /** The recommendation and its reason as the Dossier words them. */
  recommendation: string | null;
  reason: string | null;
  /** True when the report carries the question as inline markup, so report and rail show one control. */
  inline: boolean;
  /** The options shown as chosen: the own choice, else the confirmed choice, else the recommendation. */
  choice: string[];
  /** The options the Dossier records, or null while the question is not confirmed. */
  confirmed: string[] | null;
  /** The recorded comment. Its text stays; only a paragraph below it can be added. */
  confirmedNote: string | null;
  /** Who recorded the comment first, and when. */
  noteBy: string | null;
  noteAt: string | null;
  /** The own text that is not recorded yet. */
  ownNote: string | null;
  /** The whole comment: the recorded one and the own text below it. */
  note: string | null;
  status: DecisionStatus;
}

export interface DecisionCounts {
  total: number;
  confirmed: number;
  marked: number;
  open: number;
}

/**
 * The questions of a Dossier with their recorded and own choices. Inline markup
 * gives the options; a matching `openDecisions` entry adds the question, the
 * recommendation and the reason. An entry without markup is a question of its
 * own. A superseded entry is no question. `draft` holds the own choices of this
 * browser (inline and rail-only answers alike); null when there are none.
 */
export function decisionStates(document: WorkbenchDocument,
  draft: readonly WorkbenchDecisionResponse[] | null = null): DecisionState[] {
  const workbench = document.workbench;
  const markup = discoverWorkbenchDecisionMarkup(workbench.entryFormat === 'markdown' ? '' : document.html);
  const entries = (workbench.decisionEntries ?? []).filter(entry => entry.status !== 'superseded');
  const recorded = new Map((workbench.recordedResponses ?? workbench.decision?.responses ?? [])
    .map(response => [response.decisionId, response]));
  const own = new Map((draft ?? []).map(response => [response.decisionId, response]));
  const used = new Set<DocumentDecisionEntry>();

  const states = markup.points.map(point => {
    const entry = entries.find(candidate => candidate.decisionId === point.id || candidate.id === point.id);
    if (entry) used.add(entry);
    const authored = markup.responses.find(response => response.decisionId === point.id)?.selectedOptionIds ?? [];
    const recommended = new Set(authored.length > 0 ? authored
      : entry?.recommended && point.options.some(option => option.id === entry.recommended) ? [entry.recommended] : []);
    return state({
      questionId: point.id, kind: point.kind, title: entry?.title || point.label, question: entry?.question || point.label,
      options: point.options.map(option => ({ ...option, recommended: recommended.has(option.id) })), inline: true,
    }, entry, recorded.get(point.id), own.get(point.id));
  });

  for (const entry of entries.filter(candidate => !used.has(candidate))) {
    const id = entry.decisionId?.trim() || entry.id;
    const options = Object.entries(entry.options ?? {});
    if (!SAFE_ID.test(id) || options.length === 0 || !options.every(([option]) => SAFE_ID.test(option))) continue;
    states.push(state({
      questionId: id, kind: 'single', title: entry.title, question: entry.question || entry.title,
      options: options.map(([option, label]) => ({ id: option, label: `${option}. ${label}`, recommended: option === entry.recommended })),
      inline: false,
    }, entry, recorded.get(id), own.get(id)));
  }
  return states;
}

type Question = Pick<DecisionState, 'questionId' | 'kind' | 'title' | 'question' | 'options' | 'inline'>;

function state(question: Question, entry: DocumentDecisionEntry | undefined,
  response: WorkbenchDecisionResponse | undefined,
  own: WorkbenchDecisionResponse | undefined): DecisionState {
  let confirmed: string[] | null = null;
  if (response && response.selectedOptionIds.length > 0) confirmed = [...response.selectedOptionIds];
  else if (entry?.status === 'decided' && entry.selectedOption) confirmed = [entry.selectedOption];
  const confirmedNote = recordedComment(response);
  const recommended = question.options.filter(option => option.recommended).map(option => option.id);
  const known = new Set(question.options.map(option => option.id));
  const ownChoice = own ? own.selectedOptionIds.filter(id => known.has(id)) : null;
  const baseline = confirmed ?? recommended;
  const choice = ownChoice ?? baseline;
  const ownNote = addedComment(confirmedNote, own?.comment);
  const status: DecisionStatus = confirmed && sameSet(choice, confirmed) && !ownNote ? 'confirmed'
    : own && (!sameSet(choice, baseline) || ownNote) ? 'marked'
      : 'open';
  return {
    ...question, recommended,
    recommendation: entry?.recommendation?.trim() || null,
    reason: entry?.rationale?.trim() || null,
    choice, confirmed, confirmedNote,
    noteBy: confirmedNote ? response?.commentBy?.trim() || DECISION_OWNER : null,
    noteAt: confirmedNote ? response?.commentAt ?? null : null,
    ownNote, note: withAddedComment(confirmedNote, ownNote), status,
  };
}

export function decisionCounts(states: readonly DecisionState[]): DecisionCounts {
  return {
    total: states.length,
    confirmed: states.filter(item => item.status === 'confirmed').length,
    marked: states.filter(item => item.status === 'marked').length,
    open: states.filter(item => item.status === 'open').length,
  };
}

/** A question can be confirmed when it shows a choice the Dossier does not hold yet. */
export function canConfirm(item: DecisionState): boolean {
  return item.status !== 'confirmed' && item.choice.length > 0;
}

/** The questions with an own answer; an open recommendation is not one of them (AGT-5555). */
export function markedAnswers(states: readonly DecisionState[]): string[] {
  return states.filter(item => item.status === 'marked' && canConfirm(item)).map(item => item.questionId);
}

/** Open questions first, then the confirmed ones, each group in the order of the Dossier. */
export function railOrder(states: readonly DecisionState[]): DecisionState[] {
  return [...states.filter(item => item.status !== 'confirmed'), ...states.filter(item => item.status === 'confirmed')];
}

/** Every question shows a confirmed choice; an own change after confirming reopens it. */
export function allConfirmed(states: readonly DecisionState[]): boolean {
  return states.length > 0 && states.every(item => item.status === 'confirmed');
}

/**
 * The answer set a confirmation records: the shown choice of each confirmed
 * question id, plus the recorded answer of every other confirmed question. The
 * Dossier receipt holds the whole answer set, so a confirmation never drops the
 * questions confirmed before it.
 */
export function confirmationResponses(states: readonly DecisionState[],
  questionIds: readonly string[]): WorkbenchDecisionResponse[] {
  const confirming = new Set(questionIds);
  return states.flatMap(item => {
    if (confirming.has(item.questionId) && item.choice.length > 0)
      return [{ decisionId: item.questionId, kind: item.kind, selectedOptionIds: [...item.choice], comment: item.note }];
    return item.confirmed
      ? [{ decisionId: item.questionId, kind: item.kind, selectedOptionIds: [...item.confirmed], comment: item.confirmedNote }]
      : [];
  });
}

/** The recorded answers with one more paragraph below a comment; own answers that are not confirmed stay out. */
export function addedNoteResponses(states: readonly DecisionState[], questionId: string, text: string): WorkbenchDecisionResponse[] {
  return confirmationResponses(states, []).map(response => response.decisionId === questionId
    ? { ...response, comment: withAddedComment(response.comment, text) } : response);
}

/** The states with one question's choice or own text changed; the result is the new own answer set. */
export function withChoice(states: readonly DecisionState[], questionId: string,
  change: { optionIds?: readonly string[]; note?: string | null }): WorkbenchDecisionResponse[] {
  return states.map(item => {
    const target = item.questionId === questionId;
    const selectedOptionIds = target && change.optionIds ? selection(item, change.optionIds) : [...item.choice];
    const note = target && change.note !== undefined
      ? withAddedComment(item.confirmedNote, change.note?.slice(0, MAX_NOTE)) : item.note;
    return { decisionId: item.questionId, kind: item.kind, selectedOptionIds, comment: note };
  });
}

/** A single choice keeps one option; unknown option ids are dropped. */
function selection(item: DecisionState, optionIds: readonly string[]): string[] {
  const known = optionIds.filter(id => item.options.some(option => option.id === id));
  return item.kind === 'multi' ? [...new Set(known)] : known.slice(0, 1);
}

/** The answers the report frame shows: one per inline question, in markup order. */
export function reportResponses(states: readonly DecisionState[]): WorkbenchDecisionResponse[] {
  return states.filter(item => item.inline).map(item => ({
    decisionId: item.questionId, kind: item.kind, selectedOptionIds: [...item.choice], comment: item.note,
  }));
}

/** The question whose answer differs between two answer sets, or null. */
export function changedQuestion(before: readonly WorkbenchDecisionResponse[],
  after: readonly WorkbenchDecisionResponse[]): string | null {
  const previous = new Map(before.map(response => [response.decisionId, response]));
  return after.find(response => {
    const old = previous.get(response.decisionId);
    return !old || !sameSet(old.selectedOptionIds, response.selectedOptionIds)
      || (old.comment ?? null) !== (response.comment ?? null);
  })?.decisionId ?? null;
}

/** The labels of the options a state shows as chosen. */
export function choiceLabels(item: DecisionState, ids: readonly string[] = item.choice): string {
  return item.options.filter(option => ids.includes(option.id)).map(option => option.label).join(', ');
}

function sameSet(left: readonly string[], right: readonly string[]): boolean {
  return left.length === right.length && left.every(id => right.includes(id));
}
