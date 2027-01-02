import { statementText, type StateText } from '../../../../components/member-picture/statement-text';
import type {
  CardCondition, CardConditions, CardReviewAspect, CardReviewRound, CardStatement,
} from '../../../../models/card-team.model';

/** A value that no record holds. */
export const MISSING = '–';

const CONDITIONS: Readonly<Record<NonNullable<CardCondition['state']>, StateText>> = {
  proven: { tone: 'success', label: 'Proven' },
  partly: { tone: 'warning', label: 'In part' },
  open: { tone: 'danger', label: 'Open' },
};
const NOT_RECORDED: StateText = { tone: 'neutral', label: 'Not recorded' };

const ROUNDS: Readonly<Record<CardReviewRound['result'], StateText>> = {
  passed: { tone: 'success', label: 'Passed' },
  remarks: { tone: 'warning', label: 'Has a remark' },
  failed: { tone: 'danger', label: 'Failed' },
  'could-not-run': { tone: 'neutral', label: 'Could not run' },
};

/** The rows of the checks, in their fixed order. */
export const TOPICS: readonly { topic: CardReviewAspect['topic']; label: string }[] = [
  { topic: 'requirements', label: 'Requirements' }, { topic: 'code', label: 'Code' },
  { topic: 'documentation', label: 'Documentation' }, { topic: 'tests', label: 'Tests and proof' }, { topic: 'look', label: 'Look' },
];

/** The states a cell can have, for the legend. */
export const CHECK_STATES: readonly StateText[] = [ROUNDS.passed, ROUNDS.remarks, ROUNDS.failed];

export function conditionText(state: CardCondition['state']): StateText {
  return state ? CONDITIONS[state] : NOT_RECORDED;
}

export function roundText(result: CardReviewRound['result']): StateText {
  return ROUNDS[result];
}

export function aspectLabel(aspect: CardReviewAspect): string {
  const known = TOPICS.find(item => item.topic === aspect.topic)?.label;
  if (known) return known;
  const words = aspect.aspect.replaceAll('-', ' ');
  return words.charAt(0).toUpperCase() + words.slice(1);
}

/** The review left the condition open or only in part. */
export function objects(condition: CardCondition): boolean {
  return condition.state === 'partly' || condition.state === 'open';
}

/** Such as "3 fit, 1 with an objection". */
export function statementsNote(statements: readonly CardStatement[]): string | null {
  const count = (state: CardStatement['state']) => statements.filter(item => item.state === state).length;
  const [fits, objection, unfit, waits] = [count('fits'), count('objection'), count('does-not-fit'), count('waits')];
  return [
    fits && `${fits} ${fits === 1 ? 'fits' : 'fit'}`, objection && `${objection} with an objection`,
    unfit && `${unfit} ${unfit === 1 ? 'does' : 'do'} not fit`, waits && `${waits} ${waits === 1 ? 'waits' : 'wait'}`,
  ].filter(part => part).join(', ') || null;
}

/** Such as "4 of 4 proven". Conditions that nobody answered have no count, only the reason. */
export function conditionsNote(conditions: CardConditions, reviewed: boolean): string {
  if (!conditions.recorded) return reviewed ? 'The last review did not record them' : 'No review has checked them yet';
  const proven = conditions.items.filter(item => item.state === 'proven').length;
  return `${proven} of ${conditions.items.length} proven`;
}

/** What the review said about a condition, with the reason when Studio did not accept its proof. */
export function proofText(condition: CardCondition): string {
  return [condition.proof, condition.reason].filter(part => part).join(' ') || MISSING;
}

export { statementText };
