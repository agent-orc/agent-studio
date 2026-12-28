import type { ImprovementCard, ImprovementCardsResponse, ImprovementLoss, ImprovementLossList } from '../../models/improvements.model';

/** Deterministic answers of the two improvement routes for the component and end-to-end specs. */
function loss(key: string, label: string, hours: number, changePercent: number | null, examples: string[] = []): ImprovementLoss {
  const minutesPerCard = Math.round(hours * 600 / 154) / 10;
  return {
    key, label, hours, changePercent, examples, minutesPerCard, minutesPerCardBefore: changePercent === null ? null
      : Math.round(minutesPerCard / (1 + changePercent / 100) * 10) / 10,
    group: key.startsWith('wait.') ? 'wait' : key.startsWith('rework.') ? 'rework' : 'run',
  };
}

/** Ten rows, deliberately not in the order of their hours. */
export function lossListFixture(): ImprovementLossList {
  return {
    day: '2026-12-27',
    finishedCards: 154,
    overlapNote: 'Extra rounds are part of the coding hours above.',
    losses: [
      loss('wait.review-slot', 'Waiting for a review slot', 31.4, 8.6, ['AGT-5391', 'AGT-5402']),
      loss('coding.build', 'Builds in coding runs', 75.1, -12.3),
      loss('wait.integration-lane', 'Waiting in the integration lane', 58.2, 24.1, ['AGT-5410', 'AGT-5377', 'AGT-5398']),
      loss('coding.model', 'Model time in coding runs', 52.7, 0.2),
      loss('coding.tests', 'Tests in coding runs', 44, -31),
      loss('rework.findings', 'Extra rounds after review findings', 27.9, null, ['AGT-5388']),
      loss('review.tests', 'Tests in reviews', 22.5, -4),
      loss('coding.e2e', 'End-to-end tests in coding runs', 18.3, 12),
      loss('rework.conflict', 'Extra rounds after a merge conflict', 9.6, -7, ['AGT-5405']),
      loss('coding.lint', 'Lint and guards in coding runs', 4.2, 3),
    ],
  };
}

export function improvementCard(key: string, overrides: Partial<ImprovementCard> = {}): ImprovementCard {
  return {
    key, title: `Improvement ${key}`, label: 'Builds in coding runs', startMinutesPerCard: 29.4, targetMinutesPerCard: 20,
    liveSince: null, state: 'planned', outcome: null, beforeMinutesPerCard: null, afterMinutesPerCard: null, reason: null,
    ...overrides,
  };
}

function closedCard(key: string, title: string, overrides: Partial<ImprovementCard>): ImprovementCard {
  return improvementCard(key, { title, state: 'closed', liveSince: '2026-12-10T09:30:00Z', ...overrides });
}

/** In the order of the route: measuring, planned, then closed with the newest first. */
export function improvementCardsFixture(): ImprovementCardsResponse {
  return {
    cards: [
      improvementCard('AGT-5431', { title: 'Coding runs reuse the build output of the integration branch',
        state: 'measuring', liveSince: '2026-12-27T23:30:00Z' }),
      improvementCard('AGT-5440', { title: 'The integration lane checks two deliveries at the same time',
        label: 'Waiting in the integration lane', startMinutesPerCard: 22.7, targetMinutesPerCard: 12 }),
      closedCard('AGT-5312', 'The agent check builds only the affected projects', { outcome: 'better',
        beforeMinutesPerCard: 29.4, afterMinutesPerCard: 18.1,
        reason: 'The value fell by more than its week-to-week variation of 3.2 minutes before the deploy.' }),
      closedCard('AGT-5298', 'Reviews start on every host', { label: 'Waiting for a review slot', outcome: 'worse',
        beforeMinutesPerCard: 9.5, afterMinutesPerCard: 14,
        reason: 'The value rose by more than its week-to-week variation of 1.5 minutes before the deploy.' }),
      closedCard('AGT-5270', 'Test classes run in parallel', { label: 'Tests in coding runs', outcome: 'no-visible-effect',
        beforeMinutesPerCard: 25, afterMinutesPerCard: 24.2,
        reason: 'The value did not move by more than its week-to-week variation of 4 minutes before the deploy.' }),
      closedCard('AGT-5255', 'Shorter prompts for documentation cards', { label: 'Model time in coding runs', outcome: 'not-attributable',
        beforeMinutesPerCard: 21, afterMinutesPerCard: 19,
        reason: 'Another card for the same loss went live in the measured weeks: AGT-5261.' }),
    ],
  };
}
