import { talkList, talkText, type TalkPerson, type TalkTopic } from '../../../models/talk-topic';
import type { TodayChange, TodayNeed, operationsLine, todayGoals } from './today-text';

/** What Today shows, in the words of the page. */
interface TodayShown {
  readonly headline: string | null;
  readonly lead: string;
  readonly needs: readonly TodayNeed[];
  readonly others: string | null;
  readonly changes: readonly TodayChange[];
  readonly goals: ReturnType<typeof todayGoals>['rows'];
  readonly operations: ReturnType<typeof operationsLine> | null;
  /** A part of the page is older or missing. */
  readonly stale: boolean;
}

/** The page Today for a conversation. The open questions have numbers, so the member can propose an answer to one. */
export function todayTopic(person: TalkPerson, shown: TodayShown): TalkTopic {
  const questions = shown.needs.flatMap(need => need.occurrenceId ? [{ id: need.occurrenceId, title: need.title }] : []);
  const numberOf = (need: TodayNeed) => questions.findIndex(question => question.id === need.occurrenceId) + 1;
  return {
    person, place: 'today', title: 'Today', questions,
    text: talkText(shown.headline && `${shown.headline}.`, shown.lead, shown.stale && 'Some parts of the page are older or could not be read.',
      ...shown.needs.map(need => `${numberOf(need) ? `Question ${numberOf(need)}: ` : ''}${need.title} ${need.why}`),
      shown.others && `${shown.others}.`, talkList('What has changed since the last visit', shown.changes.map(change => change.text)),
      talkList('Goals', shown.goals.map(goal => `${goal.title}: ${goal.state.label}. ${goal.text}`)),
      shown.operations && `Operations: ${shown.operations.label}. ${shown.operations.text}`),
  };
}
