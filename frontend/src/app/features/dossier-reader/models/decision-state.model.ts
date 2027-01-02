import type {
  DecisionProgress,
  DocumentDecisionEntry,
  DocumentOptionCard,
  WorkbenchDecisionComment,
  WorkbenchDecisionKind,
  WorkbenchDecisionResponse,
  WorkbenchDocument,
} from '../../../models/project-docs.model';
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
/** The longest comment of one answer, all paragraphs together; the server refuses more. */
export const MAX_NOTE = 20_000;
/** The statuses in which the server takes no answer any more. */
const SETTLED = new Set(['decided', 'documented', 'archived']);

/** `open`: nothing confirmed and no own choice, also with a comment; `marked`: an own choice not confirmed yet; `confirmed`: the Dossier records the shown choice. */
type DecisionStatus = 'open' | 'marked' | 'confirmed';

interface DecisionOption {
  id: string;
  label: string;
  recommended: boolean;
  /** The cards a confirmation of this option sends to Ready. */
  starts: readonly DocumentOptionCard[];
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
  confirmedBy: string | null;
  confirmedNote: string | null;
  /** The recorded comment by its parts, each with name and time. */
  comments: readonly WorkbenchDecisionComment[];
  /** The comment shown with the choice: the own one, else the recorded one. It never shortens or changes the recorded one. */
  note: string | null;
  status: DecisionStatus;
  /** How far the cards of the recorded answer are; null without an answer, or when the server did not say it. */
  progress: DecisionProgress | null;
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
 * `picked` names the questions whose choice the person made here, also when they
 * chose the recommendation.
 */
export function decisionStates(document: WorkbenchDocument,
  draft: readonly WorkbenchDecisionResponse[] | null = null, picked: readonly string[] = []): DecisionState[] {
  const workbench = document.workbench;
  const markup = discoverWorkbenchDecisionMarkup(workbench.entryFormat === 'markdown' ? '' : document.html);
  const entries = (workbench.decisionEntries ?? []).filter(entry => entry.status !== 'superseded');
  const settled = documentSettled(document) ? workbench.decision?.responses : null;
  const recorded = new Map((settled ?? workbench.recordedResponses ?? workbench.decision?.responses ?? [])
    .map(response => [response.decisionId, response]));
  const recordedBy = workbench.decision?.confirmedBy?.trim() || DECISION_OWNER;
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
      options: point.options.map(option => ({
        ...option, recommended: recommended.has(option.id), starts: entry?.optionCards?.[option.id] ?? [],
      })), inline: true,
    }, entry, recorded.get(point.id), recordedBy, own.get(point.id), picked.includes(point.id), workbench.plannedBy);
  });

  for (const entry of entries.filter(candidate => !used.has(candidate))) {
    const id = entry.decisionId?.trim() || entry.id;
    const options = Object.entries(entry.options ?? {});
    if (!SAFE_ID.test(id) || options.length === 0 || !options.every(([option]) => SAFE_ID.test(option))) continue;
    states.push(state({
      questionId: id, kind: 'single', title: entry.title, question: entry.question || entry.title,
      options: options.map(([option, label]) => ({
        id: option, label: `${option}. ${label}`, recommended: option === entry.recommended, starts: entry.optionCards?.[option] ?? [],
      })),
      inline: false,
    }, entry, recorded.get(id), recordedBy, own.get(id), picked.includes(id)));
  }
  return states;
}

type Question = Pick<DecisionState, 'questionId' | 'kind' | 'title' | 'question' | 'options' | 'inline'>;

function state(question: Question, entry: DocumentDecisionEntry | undefined,
  response: WorkbenchDecisionResponse | undefined, recordedBy: string,
  own: WorkbenchDecisionResponse | undefined, picked: boolean, plannedBy?: string | null): DecisionState {
  let confirmed: string[] | null = null;
  let confirmedBy: string | null = null;
  let confirmedNote: string | null = null;
  let comments: readonly WorkbenchDecisionComment[] = [];
  if (response && response.selectedOptionIds.length > 0) {
    confirmed = [...response.selectedOptionIds];
    confirmedBy = recordedBy;
    confirmedNote = response.comment?.trim() || null;
    if (confirmedNote) comments = response.commentEntries ?? [{ text: confirmedNote, by: recordedBy, at: '' }];
  } else if (entry?.status === 'decided' && entry.selectedOption) {
    confirmed = [entry.selectedOption];
    confirmedBy = entry.confirmedBy?.trim() || DECISION_OWNER;
  }
  const recommended = question.options.filter(option => option.recommended).map(option => option.id);
  const known = new Set(question.options.map(option => option.id));
  const ownChoice = own ? own.selectedOptionIds.filter(id => known.has(id)) : null;
  const baseline = confirmed ?? recommended;
  const choice = ownChoice ?? baseline;
  // Not trimmed: the text field shows it back while the person types, and must not lose the space just written.
  const ownNote = own?.comment?.trim() ? own.comment : null;
  // A draft that does not extend the recorded comment is older than it, or changed it in the document.
  const note = own && (!confirmedNote || extendsNote(confirmedNote, ownNote)) ? ownNote : confirmedNote;
  const status: DecisionStatus = confirmed && sameSet(choice, confirmed) && (note?.trim() || null) === confirmedNote ? 'confirmed'
    : own && (confirmed || picked || !sameSet(choice, baseline)) ? 'marked'
      : 'open';
  return {
    ...question, recommended,
    recommendation: entry?.recommendation?.trim() || null,
    reason: entry?.rationale?.trim() || null,
    choice, confirmed, confirmedBy, confirmedNote, comments, note, status,
    progress: confirmed && progressOf(question, entry, confirmed, plannedBy),
  };
}

/**
 * Only an entry can name cards. An answer without any is decided; one that names cards never claims to have none.
 * `plannedBy` is the member the document names for an answer without an entry.
 */
function progressOf(question: Question, entry: DocumentDecisionEntry | undefined, confirmed: readonly string[],
  plannedBy?: string | null): DecisionProgress | null {
  const starts = question.options.some(option => confirmed.includes(option.id) && option.starts.length > 0);
  return entry?.progress ?? (starts ? null : { step: 'decided', cards: [], heldBy: null, ...(!entry && plannedBy ? { plannedBy } : {}) });
}

/** "4 decided, 1 in work, 1 live": every confirmed answer, and those of them at the two steps a person waits for. */
export function progressSummary(states: readonly DecisionState[]): string {
  const confirmed = states.filter(item => item.status === 'confirmed');
  const at = (step: DecisionProgress['step']) => confirmed.filter(item => item.progress?.step === step).length;
  return `${confirmed.length} decided, ${at('in-work')} in work, ${at('live')} live`;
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

/** The questions one click confirms together: own choices only, never an untouched recommendation. */
export function markedQuestions(states: readonly DecisionState[]): string[] {
  return states.filter(item => item.status === 'marked' && canConfirm(item)).map(item => item.questionId);
}

/** The server takes no answer for a document that is decided, documented or archived. */
export function documentSettled({ workbench }: WorkbenchDocument): boolean {
  return SETTLED.has(workbench.status)
    || (workbench.decision?.state === 'succeeded' && (workbench.decision.outcome as string) !== 'record-only');
}

/** The recorded comment with a new paragraph below it. */
export function extendNote(earlier: string | null, added: string): string {
  return earlier ? added.trim() ? `${earlier}\n\n${added}` : earlier : added;
}

/** What the shown comment adds to the recorded one. */
export function addedNote(item: DecisionState): string {
  return item.confirmedNote ? (item.note ?? '').slice(item.confirmedNote.length).replace(/^\s+/, '') : item.note ?? '';
}

function extendsNote(earlier: string, note: string | null): boolean {
  return !!note && note.startsWith(earlier) && (note === earlier || /\s/.test(note[earlier.length]));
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
      return [{ decisionId: item.questionId, kind: item.kind, selectedOptionIds: [...item.choice], comment: item.note?.trim() || null }];
    return item.confirmed
      ? [{ decisionId: item.questionId, kind: item.kind, selectedOptionIds: [...item.confirmed], comment: item.confirmedNote }]
      : [];
  });
}

/** The states with one question's choice or note changed; the result is the new own answer set. */
export function withChoice(states: readonly DecisionState[], questionId: string,
  change: { optionIds?: readonly string[]; note?: string | null }): WorkbenchDecisionResponse[] {
  return states.map(item => {
    const target = item.questionId === questionId;
    const selectedOptionIds = target && change.optionIds ? selection(item, change.optionIds) : [...item.choice];
    const note = target && change.note !== undefined ? change.note?.slice(0, MAX_NOTE) || null : item.note;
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
