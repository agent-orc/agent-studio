import { describe, expect, it } from 'vitest';
import { TaskState, type GroupedJobs, type TaskInfo } from '../../../models/task.model';
import { decisionQueue } from './decision-queue';
import { decisionWaitingGroups } from './decision-waiting';

const entered = '2026-12-13T09:00:00Z'; // fixed-date: test fixture

function park(projectName: string, key: string, blockerType: string, causeDetail?: string): TaskInfo {
  return {
    id: key, key, projectName, title: key, enteredLaneAt: entered, state: TaskState.Escalated,
    parkedBlocker: { blockerType, parkedAt: entered, reason: 'Waiting for recovery.', causeDetail },
  } as TaskInfo;
}

function lanes(...escalated: TaskInfo[]): GroupedJobs {
  return { escalated, humanReview: [] } as unknown as GroupedJobs;
}

describe('decision waiting groups', () => {
  it('joins the occurrence to its own project and keeps older parks visible', () => {
    const queue = decisionQueue([{
      id: 'alpha-park', cardKey: 'AGT-1', project: 'alpha', cards: ['AGT-1'],
      type: 'escalation.opened', observedAt: entered, reason: 'The full owner reason.', suggestedOperations: [],
    }]);
    const [escalated] = decisionWaitingGroups(queue, lanes(
      park('beta', 'AGT-1', 'agent-blocked'),
      park('alpha', 'AGT-1', 'operator-decision'),
      park('alpha', 'AGT-2', 'old-category'),
    ));
    expect(escalated.count).toBe(3);
    expect(escalated.groups.map(group => group.title)).toEqual(['Owner decision', 'Agent blocker', 'Other escalations']);
    expect(escalated.groups[0].rows[0]).toMatchObject({
      id: 'alpha-park', reason: 'The full owner reason.', action: 'continue',
    });
    expect(escalated.groups[1].rows[0]).toMatchObject({ project: 'beta', action: 'requeue' });
  });

  it('lists the finished cards of the Owner once, in their own group, longest waiting first (AGT-5490)', () => {
    const waiting = (key: string, observedAt: string, patch: object = {}) => ({
      id: `human-review.ready|alpha|${key}`, cardKey: key, project: 'alpha', cards: [key], title: key, type: 'human-review.ready',
      observedAt, reason: 'Needs review.', suggestedOperations: [], ...patch,
    });
    const ownerAcceptance = { codes: ['evidence-missing'], sentence: 'There is no proof.', selectable: true };
    const queue = decisionQueue([
      waiting('AGT-1', '2026-12-10T09:00:00Z'), // fixed-date: test fixture
      waiting('AGT-2', '2026-12-12T09:00:00Z', { ownerAcceptance }), // fixed-date: test fixture
      waiting('AGT-3', '2026-12-11T09:00:00Z', { ownerAcceptance: { ...ownerAcceptance, selectable: false } }), // fixed-date: test fixture
      waiting('AGT-4', '2026-12-09T09:00:00Z', { conceptReview: true }), // fixed-date: test fixture
    ]);
    const review = decisionWaitingGroups(queue, lanes()).find(panel => panel.key === 'human-review')!;
    expect(review.count).toBe(4);
    expect(review.groups.map(group => [group.title, group.owner ?? false, group.rows.map(row => row.key)])).toEqual([
      ['Finished, only you can accept', true, ['AGT-3', 'AGT-2']],
      ['Other deliveries', false, ['AGT-1']],
      ['Concept review', false, ['AGT-4']],
    ]);
  });

  it('uses the specific review retry for watchdog parks and keeps unknown recovery unavailable', () => {
    const [escalated] = decisionWaitingGroups([], lanes(
      park('alpha', 'AGT-1', 'environmental', 'auto-review-stranded'),
      park('alpha', 'AGT-2', 'review-source-unavailable'),
    ));
    expect(escalated.groups[0].title).toBe('Review infrastructure');
    expect(escalated.groups[0].rows.map(row => row.action)).toEqual(['review', undefined]);
  });

  it('only offers integration retry for a replayable failure or a recorded gate environment failure', () => {
    const integrationPark = (key: string, code: string, recovery = {}) => ({
      ...park('alpha', key, 'integration-recovery-exhausted'),
      integration: { failure: { code, ...recovery } },
    } as TaskInfo);
    const [escalated] = decisionWaitingGroups([], lanes(
      integrationPark('AGT-1', 'merge-conflict'),
      integrationPark('AGT-2', 'merge-conflict', { rebaseRecoveryAvailable: true }),
      integrationPark('AGT-3', 'gate-environment-failure'),
      integrationPark('AGT-4', 'server-checkout-missing', { replayAvailable: true }),
    ));
    expect(escalated.groups[0].rows.map(row => row.action)).toEqual([undefined, 'rebase', 'integration', 'integration']);
  });
});
