import { countText, type DecideItem } from '../../decide';
import type { TeamBrief, TeamGoal } from './team-brief';

const RUNNING_STATES: readonly string[] = ['running', 'waiting-for-owner', 'at-risk', 'stalled'];

/** A goal the team works toward now, and no limit. */
export function isRunningGoal(goal: TeamGoal): boolean {
  return goal.kind === 'goal' && RUNNING_STATES.includes(goal.state);
}

export function goalsOnTrack(brief: TeamBrief): { readonly onTrack: number; readonly all: number } {
  const goals = brief.goals.filter(isRunningGoal);
  return { onTrack: goals.filter(goal => goal.state === 'running').length, all: goals.length };
}

/** "2 of 3 goals are on track." */
export function goalsLead(brief: TeamBrief): string {
  const { onTrack, all } = goalsOnTrack(brief);
  return all === 0 ? 'No goal runs right now.' : `${onTrack} of ${countText(all, 'goal', 'goals')} ${onTrack === 1 || all === 1 ? 'is' : 'are'} on track.`;
}

/** What the state of a goal means, as a sentence. */
export function goalSentence(goal: TeamGoal, owner: boolean): string {
  switch (goal.state) {
    case 'running': return 'The work goes on.';
    case 'waiting-for-owner': return `This goal does not move until ${owner ? 'you decide' : 'the owner decides'}.`;
    case 'at-risk': return 'The next step may come too late.';
    case 'stalled': return 'Nobody has worked on it for a day.';
    case 'paused': return `${owner ? 'You' : 'The owner'} paused this goal.`;
    case 'proposed': return 'The work has not started yet.';
    case 'achieved': return 'The goal is reached.';
    case 'closed': return 'The goal is closed.';
    case 'dropped': return 'The goal was given up.';
    default: return 'The state of this goal is not known.';
  }
}

/** The one sentence on the card of a goal: what it waits for, else its next step. */
export function goalCardText(goal: TeamGoal, owner: boolean): string {
  return goal.waitsFor ? `Waits for: ${goal.waitsFor}` : goal.next ? `Next: ${goal.next}` : goalSentence(goal, owner);
}

/** The next step and who takes it. While the goal waits for a decision, that comes first. */
export function nextStep(goal: TeamGoal, who: string | undefined, owner: boolean): { readonly title: string; readonly by: string | null } | null {
  if (goal.state === 'waiting-for-owner')
    return { title: owner ? 'Your decision' : 'A decision of the owner', by: goal.next ? `Then: ${goal.next}` : null };
  if (!goal.next) return null;
  return { title: goal.next, by: !who ? null : `By ${who !== 'The owner' ? who : owner ? 'you' : 'the owner'}` };
}

/** The open decision a goal waits for: its decision record, else the question on one of its cards. */
export function waitingItem(goal: TeamGoal, items: readonly DecideItem[]): DecideItem | null {
  for (const key of goal.waitsForKeys ?? []) {
    const item = items.find(candidate => candidate.subjectKind === 'record' ? candidate.subjectKey === key : candidate.cardKey === key);
    if (item) return item;
  }
  return null;
}
