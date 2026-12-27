import type { CycleTimeAggregate, IntegrationLaneSection } from '../../models/project-cycle-time.model';

function aggregate(stage: string, label: string, count: number, p50: number, p90: number, total: number): CycleTimeAggregate {
  return { stage, label, kind: 'flow', unit: 'seconds', highlighted: false, count, p50, p90, max: p90, mean: p50, total };
}

/** A seven-day lane where another delivery and a quarantine explain most of the wait. */
export function integrationLaneFixture(): IntegrationLaneSection {
  return {
    afterCoding: [
      { id: 'reviewSlotWait', label: 'Waiting for a review slot', duration: aggregate('reviewSlotWait', 'Waiting for a review slot', 178, 480, 1_500, 120_000) },
      { id: 'reviewRuns', label: 'Review runs', duration: aggregate('reviewRuns', 'Review runs', 178, 900, 1_800, 180_000) },
      { id: 'laneWait', label: 'Waiting for the integration lane', duration: aggregate('laneWait', 'Waiting for the integration lane', 160, 3_600, 9_000, 700_000) },
      { id: 'ownCheck', label: 'Own integration check', duration: aggregate('ownCheck', 'Own integration check', 170, 720, 1_200, 130_000) },
      { id: 'mergePush', label: 'Merge and push', duration: aggregate('mergePush', 'Merge and push', 175, 60, 180, 12_000) },
    ],
    wait: aggregate('laneWait', 'Waiting for the integration lane', 160, 3_600, 9_000, 700_000),
    reasons: [
      { reason: 'otherDelivery', label: 'Another delivery is checked', cards: 140, seconds: 420_000, share: 0.6 },
      { reason: 'quarantine', label: 'Quarantine', cards: 12, seconds: 140_000, share: 0.2 },
      { reason: 'environmentRetry', label: 'Retry after an environment failure', cards: 9, seconds: 70_000, share: 0.1 },
      { reason: 'gateHostUnavailable', label: 'Gate host not available', cards: 20, seconds: 35_000, share: 0.05 },
      { reason: 'notRecorded', label: 'Reason not recorded', cards: 30, seconds: 35_000, share: 0.05 },
    ],
    longestWaits: [
      { taskId: 'task-agt-5301', taskKey: 'AGT-5301', watchPath: '/workspace/studio', title: 'Split the release notes renderer',
        completedAt: '2026-12-26T10:00:00Z', seconds: 21_600, reason: 'otherDelivery', reasonLabel: 'Another delivery is checked',
        blockingCard: { taskKey: 'AGT-5299', taskId: 'task-agt-5299', watchPath: '/workspace/studio' },
        quarantineTest: null, repairCard: null },
      { taskId: 'task-agt-5310', taskKey: 'AGT-5310', watchPath: '/workspace/studio', title: 'Persist the board filter',
        completedAt: '2026-12-26T12:00:00Z', seconds: 14_400, reason: 'quarantine', reasonLabel: 'Quarantine',
        blockingCard: null, quarantineTest: 'Studio.Tests.BoardFilterTests.Persists',
        repairCard: { taskKey: 'AGT-5312', taskId: 'task-agt-5312', watchPath: '/workspace/studio' } },
    ],
  };
}
