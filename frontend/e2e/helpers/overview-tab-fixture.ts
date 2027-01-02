import type { Page, Request } from '@playwright/test';
import type { CardFiguresView } from '../../src/app/models/card-figures.model';
import { cardFigures } from '../../src/app/features/task-detail/components/card-figures/testing/card-figures-fixtures';
import type { CardTeamView } from '../../src/app/models/card-team.model';
import { cardTeam } from '../../src/app/features/task-detail/components/card-team/testing/card-team-fixtures';
import { json, mockDeliveryTab, resource, TASK_ID, TASK_REF, waitingDelivery } from './delivery-tab-fixture';

/** A fully mocked card for Overview (AGT-5867). It is the card of the Delivery fixture, in any lane. */
export interface OverviewFixture {
  info?: Record<string, unknown>;
  figures?: CardFiguresView;
  /** What the team says; a function is asked at each read. */
  team?: CardTeamView | (() => CardTeamView);
  /** What the server answers to Accept and to Send back. */
  decision?: (request: Request) => { status: number; body: unknown };
}

const LANE_LISTS: Record<string, string> = { '2-ready': 'ready', '3-progress': 'progress', '4-auto-review': 'autoReview',
  '5-human-review': 'humanReview', '5e-escalated': 'escalated', '6-completed': 'completed' };

/** @returns The paths of all requests for this card, in order. */
export async function mockOverviewTab(page: Page, fixture: OverviewFixture = {}): Promise<string[]> {
  const info = await mockDeliveryTab(page, { ...waitingDelivery(), document: fixture.info?.['mode'] === 'concept' }, {
    enteredLaneAt: '2026-12-28T11:58:00Z', ...fixture.info,
    integration: fixture.info?.['integration'] ?? { status: 'integrated', integrationBranch: 'develop', sha: 'abcdef0123456789abcdef0123456789abcdef01' } });
  const lanes = { backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [], failedPickup: [], codeNotComplete: [],
    autoReview: [], humanReview: [], escalated: [], completed: [], archive: [] };
  await page.route('**/api/v1/studio/board**', route => json(route, { ...lanes, [LANE_LISTS[String(info.state)]]: [info] }));
  const api = `**/api/tasks/${TASK_ID}`;
  await page.route(`${api}/figures**`, route => json(route, fixture.figures ?? cardFigures()));
  await page.route(`${api}/team**`, route => json(route, typeof fixture.team === 'function' ? fixture.team() : fixture.team ?? cardTeam()));
  await page.route(`${api}/code-review/list**`, route => json(route, { entries: [] }));
  await page.route(`${api}/details/overview**`, route => json(route, resource('overview', { decision: null, planningSpawn: null, conceptDossier: null,
    olderBriefDelivery: null, relatedWikiPages: [], creationSource: 'operator', completionClaim: null, needsInput: null,
    parkedBlocker: fixture.info?.['parkedBlocker'] ?? null, waitsOn: null, acceptanceAttemptGap: null,
    references: { dependsOn: [], relatedTo: [], blockedBy: [], supersedes: [] } })));
  for (const decision of ['accept', 'send-back'])
    await page.route(`${api}/human-review/${decision}**`, route => {
      const answer = fixture.decision?.(route.request())
        ?? { status: 200, body: { decision, state: decision === 'accept' ? '6-completed' : '2-ready' } };
      return json(route, answer.body, answer.status);
    });
  const requests: string[] = [];
  page.on('request', request => {
    const path = new URL(request.url()).pathname;
    if (path.includes(`/tasks/${TASK_ID}`) || path.includes(`/tasks/${TASK_REF}`)) requests.push(path);
  });
  return requests;
}
