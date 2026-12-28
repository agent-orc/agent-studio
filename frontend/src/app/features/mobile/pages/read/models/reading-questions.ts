import type { WorkbenchDocument } from '../../../../../models/project-docs.model';
import type { DecisionState } from '../../../../dossier-reader';
import { firstSentence, plainText } from './reading-text';

interface ReadingOption {
  readonly id: string;
  readonly label: string;
  readonly recommended: boolean;
  /** One sentence below the recommended option. */
  readonly note: string;
}

/** One open question as a card. Without options it can only be answered in the full Studio. */
export interface ReadingQuestion {
  readonly id: string;
  readonly text: string;
  readonly several: boolean;
  readonly options: readonly ReadingOption[];
  /** The person's own choice; empty until they answer, also when an option is recommended. */
  readonly choice: readonly string[];
}

const SETTLED = new Set(['decided', 'documented', 'archived']);

/**
 * The questions that wait for an answer, by the same rule as the count of the
 * list (`WorkbenchBriefPolicy.OpenQuestions`). `answered` names the questions
 * the person answered here: the shared decision state cannot tell a chosen
 * recommendation from an untouched one.
 */
export function readingQuestions(document: WorkbenchDocument, states: readonly DecisionState[],
  answered: ReadonlySet<string>): ReadingQuestion[] {
  const workbench = document.workbench;
  // The server counts the open questions of a goal page also while the goal is active (AGT-5555).
  if (!workbench.openDecisionCount || (workbench.kind !== 'goal' && SETTLED.has(workbench.status))
    || (workbench.decision?.state === 'succeeded' && (workbench.decision.outcome as string) !== 'record-only')) return [];
  const entries = workbench.decisionEntries ?? null;
  const open = entries?.filter(entry => entry.status === 'open') ?? null;
  const decided = entries ? new Set<string>() : decidedPoints(document.html);
  const waiting = states.filter(item => item.confirmed === null || item.status === 'marked')
    .filter(item => open ? open.some(entry => entry.decisionId === item.questionId || entry.id === item.questionId)
      : !decided.has(item.questionId));
  const questions = waiting.map<ReadingQuestion>(item => ({
    id: item.questionId, text: plainText(item.question), several: item.kind === 'multi',
    choice: answered.has(item.questionId) || item.status === 'marked' ? item.choice : [],
    options: item.options.map(option => ({
      id: option.id, recommended: option.recommended, note: option.recommended ? firstSentence(item.reason ?? item.recommendation) : '',
      // The shared state puts the letter in front of an option that has no control in the document.
      label: plainText(item.inline || !option.label.startsWith(`${option.id}. `) ? option.label : option.label.slice(option.id.length + 2)),
    })),
  }));
  const shown = new Set(states.map(item => item.questionId));
  return [...questions, ...(open ?? [])
    .filter(entry => !shown.has(entry.id) && !(entry.decisionId && shown.has(entry.decisionId)))
    .map<ReadingQuestion>(entry => ({ id: entry.id, text: plainText(entry.question || entry.title), several: false, options: [], choice: [] }))];
}

function decidedPoints(html: string): Set<string> {
  const page = new DOMParser().parseFromString(html, 'text/html');
  return new Set(Array.from(page.querySelectorAll<HTMLElement>('[data-decision-status="decided"]'), element => element.dataset['decisionId'] ?? ''));
}
