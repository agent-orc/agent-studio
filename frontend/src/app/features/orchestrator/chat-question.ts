import type { ChatDraftAttachment, QuestionAnswer, QuestionOptionsEvent, RawLineRange } from 'coding-agent-chat/core';
import type { ChatQuestionAnswer, OrchestratorChatTurn } from './models/orchestrator.model';

/** Event id suffix of the `question.options` block that follows its reply message. */
const QUESTION_EVENT_SUFFIX = ':question';

/**
 * CH-9: the library `question.options` event for a reply that asked a
 * structured question. The answer comes from the first later user turn whose
 * stored answer names this question, so a reload shows the decision read-only.
 */
export function questionOptionsEvent(
  turn: OrchestratorChatTurn,
  laterTurns: readonly OrchestratorChatTurn[],
  rawRange: RawLineRange,
): QuestionOptionsEvent | null {
  const question = turn.question;
  if (turn.role !== 'orchestrator' || !question) return null;
  const answered = laterTurns.find(later => later.role === 'user' && later.answer?.questionId === question.id)?.answer;
  return {
    id: `${turn.id}${QUESTION_EVENT_SUFFIX}`,
    kind: 'question.options',
    timestamp: turn.ts,
    rawRange,
    question: question.question,
    options: question.options.map(option => ({
      id: option.id,
      label: option.label,
      ...(option.detail ? { description: option.detail } : {}),
      recommended: option.recommended,
    })),
    allowFreeText: question.allowOther,
    answer: answered ? libraryAnswer(answered) : null,
  };
}

/** The `optionChosen` output of the conversation view (library `OptionChosenEvent`). */
export interface QuestionChoice {
  id: string;
  optionId?: string;
  text?: string;
}

/** A choice as the next user message: a composer submit and the structured answer it carries. */
export interface QuestionReply {
  message: { id: string; text: string; attachments: ChatDraftAttachment[] };
  answer: ChatQuestionAnswer;
}

/**
 * The next user message for a choice: readable text that names the question
 * id and the option id (or the person's own text), plus the structured answer
 * the backend stores on the user turn. Null when the choice does not match a
 * question of the transcript.
 */
export function questionReply(turns: readonly OrchestratorChatTurn[], choice: QuestionChoice): QuestionReply | null {
  if (!choice.id.endsWith(QUESTION_EVENT_SUFFIX)) return null;
  const turnId = choice.id.slice(0, -QUESTION_EVENT_SUFFIX.length);
  const question = turns.find(turn => turn.id === turnId)?.question;
  if (!question) return null;
  const prefix = `Answer to question \`${question.id}\`: `;
  const message = (text: string) => ({ id: `answer:${choice.id}`, text: prefix + text, attachments: [] });
  const option = choice.optionId ? question.options.find(item => item.id === choice.optionId) : undefined;
  if (option) {
    return {
      message: message(`${option.label} (option \`${option.id}\`)`),
      answer: { questionId: question.id, optionId: option.id },
    };
  }
  const text = choice.text?.trim();
  if (!text || !question.allowOther || choice.optionId) return null;
  return { message: message(text), answer: { questionId: question.id, text } };
}

function libraryAnswer(answer: ChatQuestionAnswer): QuestionAnswer {
  return answer.optionId ? { optionId: answer.optionId } : { text: answer.text ?? '' };
}
