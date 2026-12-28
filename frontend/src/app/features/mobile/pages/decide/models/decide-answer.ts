import type { DecideOption, DecideQuestion, DecideReply } from '../../../../decide';
import { evidenceValue } from '../../../../operator-attention';
import type { DecideDraft } from '../../../models/decide-draft';

/** The option that takes the person's own words as the answer. */
export const OWN_ANSWER = 'own-answer';
const OWN_OPTION: DecideOption = { id: OWN_ANSWER, label: 'Something else', text: 'Say it in your own words.', asksInstruction: true };

/**
 * The options of the page: those of the question, and the own answer last where the server takes one.
 * The reason of a recommendation stands above the options, so its option does not repeat it.
 */
export function answerOptions(question: DecideQuestion): readonly DecideOption[] {
  const advice = question.detail && evidenceValue(question.detail.recommendation);
  const reason = advice && evidenceValue(advice.reason);
  const options = question.options.map(option => reason && option.recommended && option.text === reason ? { ...option, text: undefined } : option);
  return question.ownAnswer ? [...options, OWN_OPTION] : options;
}

function chosenOptions(question: DecideQuestion, draft: DecideDraft): readonly DecideOption[] {
  return answerOptions(question).filter(option => draft.selected.includes(option.id));
}

/** The answer is, or needs, a text in the person's own words. */
export function asksWords(question: DecideQuestion, draft: DecideDraft): boolean {
  return question.kind === 'stuck' && question.options.length === 0 || chosenOptions(question, draft).some(option => option.asksInstruction);
}

/** Preselects what is recommended and possible. */
export function newDraft(question: DecideQuestion | null): DecideDraft {
  return { words: '', comment: null,
    selected: question?.options.filter(option => option.recommended && !option.disabled).map(option => option.id) ?? [] };
}

export function isComplete(question: DecideQuestion, draft: DecideDraft): boolean {
  const chosen = chosenOptions(question, draft);
  return (asksWords(question, draft) ? draft.words.trim().length > 0 : chosen.length > 0) && chosen.every(option => !option.disabled);
}

export function replyOf(question: DecideQuestion, draft: DecideDraft): DecideReply {
  const words = asksWords(question, draft);
  const own = draft.selected[0] === OWN_ANSWER;
  const comment = words ? '' : draft.comment?.trim() ?? '';
  return { optionIds: own ? [] : [...draft.selected], instruction: words ? draft.words.trim() : '',
    ...(own ? { ownAnswer: true } : {}), ...(comment ? { comment } : {}) };
}

/** The text of the button that sends the answer. */
export function actionText(question: DecideQuestion, draft: DecideDraft): string {
  const [choice, ...others] = chosenOptions(question, draft);
  if (choice?.id === OWN_ANSWER) return 'Send your answer';
  if (question.kind === 'stuck' && (choice?.asksInstruction || question.options.length === 0)) return 'Send instruction';
  if (!choice) return question.kind === 'delivery' ? 'Accept' : 'Choose an answer';
  if (others.length > 0) return `Choose ${others.length + 1} answers`;
  return ['delivery', 'approval', 'hire'].includes(question.kind) ? choice.label : `Choose “${choice.label}”`;
}

/** The answer as one text: the chosen options, or the person's own words. */
export function answerText(question: DecideQuestion, reply: DecideReply): string {
  const chosen = question.options.filter(option => reply.optionIds.includes(option.id) && !(question.kind === 'stuck' && option.asksInstruction));
  return [chosen.map(option => option.label).join(', '), reply.instruction].filter(Boolean).join(': ');
}
