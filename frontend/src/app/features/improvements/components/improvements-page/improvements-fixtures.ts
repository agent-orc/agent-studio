import type { ImprovementCard, ImprovementCardsResponse, ImprovementLesson, ImprovementLoss, ImprovementLossList, MissedFault, MissedFaultList, MissedFaultReasonKey } from '../../models/improvements.model';

/** Deterministic answers of the improvement routes for the component and end-to-end specs. */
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
    summary: null, lesson: null,
    ...overrides,
  };
}

export function improvementLesson(decision: ImprovementLesson['decision'], reason: string,
  overrides: Partial<ImprovementLesson> = {}): ImprovementLesson {
  return { decision, reason, standardText: null, documentPath: null, followUpCard: null, ...overrides };
}

function closedCard(key: string, title: string, overrides: Partial<ImprovementCard>): ImprovementCard {
  return improvementCard(key, { title, state: 'closed', liveSince: '2026-12-10T09:30:00Z', ...overrides });
}

/** In the order of the route: measuring, planned, then closed with the newest first. */
export function improvementCardsFixture(): ImprovementCardsResponse {
  return {
    cards: [
      improvementCard('AGT-5431', { title: 'Coding runs reuse the build output of the integration branch',
        state: 'measuring', liveSince: '2026-12-27T23:30:00Z',
        summary: 'Coding runs start from the build output of the integration branch. Each run compiled the whole solution again.' }),
      improvementCard('AGT-5440', { title: 'The integration lane checks two deliveries at the same time',
        label: 'Waiting in the integration lane', startMinutesPerCard: 22.7, targetMinutesPerCard: 12 }),
      closedCard('AGT-5312', 'The agent check builds only the affected projects', { outcome: 'better',
        summary: 'The agent check built every project, also for a change in one of them. After this card it builds the changed projects and those that use them. The release build stays complete.',
        lesson: improvementLesson('standard', 'The builds are 11 minutes shorter per card and no gate missed a compile error.', {
          standardText: 'Author checks build the affected projects; only the release builds everything.',
          documentPath: 'docs/operations/testing/backend-test-projects.md' }),
        beforeMinutesPerCard: 29.4, afterMinutesPerCard: 18.1,
        reason: 'The value fell by more than its week-to-week variation of 3.2 minutes before the deploy.' }),
      closedCard('AGT-5298', 'Reviews start on every host', { label: 'Waiting for a review slot', outcome: 'worse',
        startMinutesPerCard: 9.5, targetMinutesPerCard: 5,
        summary: 'Every host accepts reviews. Reviews waited although two hosts were idle.',
        lesson: improvementLesson('taken-back', 'Reviews took the memory of coding runs, and both waited longer.', { followUpCard: 'AGT-5452' }),
        beforeMinutesPerCard: 9.5, afterMinutesPerCard: 14,
        reason: 'The value rose by more than its week-to-week variation of 1.5 minutes before the deploy.' }),
      closedCard('AGT-5270', 'Test classes run in parallel', { label: 'Tests in coding runs', outcome: 'no-visible-effect',
        startMinutesPerCard: 25, targetMinutesPerCard: 15,
        summary: 'Test classes of one project run at the same time. The tests used one core of twelve.',
        lesson: improvementLesson('try-other', 'The database fixture still runs the tests one after the other.'),
        beforeMinutesPerCard: 25, afterMinutesPerCard: 24.2,
        reason: 'The value did not move by more than its week-to-week variation of 4 minutes before the deploy.' }),
      closedCard('AGT-5255', 'Shorter prompts for documentation cards', { label: 'Model time in coding runs', outcome: 'not-attributable',
        startMinutesPerCard: 21, targetMinutesPerCard: 15,
        beforeMinutesPerCard: 21, afterMinutesPerCard: 19,
        reason: 'Another card for the same loss went live in the measured weeks: AGT-5261.' }),
    ],
  };
}

export function missedFault(test: string, cardKey: string | null, runId: string, overrides: Partial<MissedFault> = {}): MissedFault {
  return { test, cardKey, runId, reviewId: cardKey && 'review-1', redAtUtc: '2026-12-24T09:30:00Z', hoursToRed: 3.5, ...overrides };
}

const REASONS: readonly MissedFaultReasonKey[] = ['not-selected-rule-test', 'not-selected', 'selected-and-green', 'unknown'];

/** The route always lists the four reasons in this order. */
export function missedFaultList(faults: Partial<Record<MissedFaultReasonKey, readonly MissedFault[]>> = {}): MissedFaultList {
  const reasons = REASONS.map(reason => ({ reason, count: faults[reason]?.length ?? 0, faults: faults[reason] ?? [] }));
  return { days: 30, total: reasons.reduce((sum, row) => sum + row.count, 0), reasons };
}

export function missedFaultsFixture(): MissedFaultList {
  return missedFaultList({
    'not-selected-rule-test': [
      missedFault('AgentStudio.Tests.Architecture.FeatureFolderBoundaryTests.Every_backend_file_belongs_to_one_feature_folder',
        'AGT-5402', 'pm-window-20261224-1'),
      missedFault('AgentStudio.Tests.HostServiceRegistrationSnapshotTests.Local_host_matches_the_snapshot', 'AGT-5391',
        'pm-window-20261221-2', { redAtUtc: '2026-12-21T17:05:00Z', hoursToRed: 11.2 }),
    ],
    'not-selected': [missedFault('AgentStudio.Tests.BoardSummaryTests.Counts_every_lane', 'AGT-5377', 'pm-window-20261219-1',
      { redAtUtc: '2026-12-19T02:10:00Z', hoursToRed: 0.8 })],
    unknown: [missedFault('src/app/features/board/board.spec.ts > shows every lane', null, 'pm-nightly-20261215',
      { redAtUtc: '2026-12-15T02:40:00Z', hoursToRed: null })],
  });
}
