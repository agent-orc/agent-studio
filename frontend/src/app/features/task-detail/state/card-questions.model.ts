import type { TaskDetailPane } from '../../../core/navigation/task-detail-pane';
import type { CardFocus } from '../../../models/card-focus.model';

/** What the card has on record. A question whose data is missing is not suggested. */
export interface CardQuestionFacts {
  /** A person has to decide something on the card now. */
  decisionOpen: boolean;
  /** The card waits for acceptance. */
  acceptable: boolean;
  brief: boolean;
  /** A run delivered a result or a report. */
  result: boolean;
  changedFiles: boolean;
  tests: boolean;
  live: boolean;
  mergeStopped: boolean;
  /** Other cards share the card's batch. */
  batch: boolean;
  pictures: boolean;
  /** A review round left evidence. */
  reviewed: boolean;
  objections: boolean;
  /** Attempts of the card; 0 before the first run. */
  attempts: number;
  cost: boolean;
  /** Cards that wait for this card. */
  waiters: boolean;
}

interface CardQuestion {
  text: string;
  when: (facts: CardQuestionFacts, focus: CardFocus | null) => boolean;
}

const MAX_QUESTIONS = 3;

/** AGT-5860: every suggested question of the card chat. Fixed text, in the order it is offered. */
const QUESTIONS: Readonly<Record<TaskDetailPane, readonly CardQuestion[]>> = {
  overview: [
    { text: 'What do I have to decide?', when: facts => facts.decisionOpen },
    { text: 'What is the risk if I accept?', when: facts => facts.acceptable },
    { text: 'What changes for me?', when: facts => facts.brief || facts.result },
    { text: 'What happens next?', when: facts => !facts.decisionOpen },
  ],
  brief: [
    { text: 'Say it in one sentence', when: facts => facts.brief },
    { text: 'Is everything from the brief built?', when: facts => facts.brief && facts.result },
    { text: 'What is left out, and who does it?', when: facts => facts.brief && facts.result },
  ],
  // The concept tab shows the concept in place of a brief.
  concept: [
    { text: 'Say it in one sentence', when: facts => facts.brief },
  ],
  code: [
    { text: 'What does this file do here?', when: (_facts, focus) => focus?.kind === 'file' || focus?.kind === 'line' },
    { text: 'Where should I look first?', when: facts => facts.changedFiles },
    { text: 'Which parts does it touch?', when: facts => facts.changedFiles },
  ],
  tests: [
    { text: 'What is not tested?', when: facts => facts.changedFiles },
    { text: 'Did a test fail?', when: facts => facts.tests },
    { text: 'Which conditions have no proof?', when: facts => facts.brief && facts.result },
  ],
  delivery: [
    { text: 'When does it go live?', when: facts => facts.changedFiles && !facts.live },
    { text: 'Why did the merge stop?', when: facts => facts.mergeStopped },
    { text: 'What goes live together with it?', when: facts => facts.batch },
  ],
  pictures: [
    { text: 'Which pictures has nobody judged?', when: facts => facts.pictures },
    { text: 'What does this picture prove?', when: (_facts, focus) => focus?.kind === 'picture' },
  ],
  team: [
    { text: 'Who objects, and why?', when: facts => facts.objections },
    { text: 'What did the last round find?', when: facts => facts.reviewed },
  ],
  activity: [
    { text: 'What took the longest?', when: facts => facts.attempts > 0 },
    { text: 'Why were there several attempts?', when: facts => facts.attempts > 1 },
  ],
  cost: [
    { text: 'Is that a lot?', when: facts => facts.cost },
    { text: 'What did the repairs cost?', when: facts => facts.cost && facts.attempts > 1 },
  ],
  related: [
    { text: 'What waits for this card?', when: facts => facts.waiters },
    { text: 'Who changed the same files?', when: facts => facts.changedFiles },
  ],
};

export function cardQuestions(tab: TaskDetailPane, facts: CardQuestionFacts, focus: CardFocus | null): readonly string[] {
  return QUESTIONS[tab].filter(question => question.when(facts, focus)).slice(0, MAX_QUESTIONS).map(question => question.text);
}

/** The Agent role that answers on a tab. Roles, never names: each team names its members itself. */
export const TAB_ROLES: Readonly<Record<TaskDetailPane, string>> = {
  overview: 'review-lead',
  team: 'review-lead',
  brief: 'chief-of-staff',
  concept: 'chief-of-staff',
  activity: 'chief-of-staff',
  related: 'chief-of-staff',
  code: 'quality-lead',
  tests: 'quality-lead',
  pictures: 'quality-lead',
  delivery: 'release-manager',
  cost: 'cost-controller',
};
