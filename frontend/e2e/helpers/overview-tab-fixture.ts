import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import type { Page, Request } from '@playwright/test';
import type { CardFiguresView } from '../../src/app/models/card-figures.model';
import { cardFigures } from '../../src/app/features/task-detail/components/card-figures/testing/card-figures-fixtures';
import type { CardTeamView } from '../../src/app/models/card-team.model';
import { cardTeam } from '../../src/app/features/task-detail/components/card-team/testing/card-team-fixtures';
import { coreOf, json, mockDeliveryTab, resource, TASK_ID, TASK_REF, waitingDelivery } from './delivery-tab-fixture';

/** A fully mocked card for Overview (AGT-5867). It is the card of the Delivery fixture, in any lane. */
export interface OverviewFixture {
  info?: Record<string, unknown>;
  figures?: CardFiguresView;
  /** What the team says; a function is asked at each read. */
  team?: CardTeamView | (() => CardTeamView);
  /** What the server answers to Accept and to Send back. */
  decision?: (request: Request) => { status: number; body: unknown };
  /** A second card waits in the same lane, titled {@link NEXT_TITLE}. */
  next?: boolean;
  /** The second card left the board after the lane was opened. The server then resolves it, and the page keeps its panel from card to card. */
  nextOffBoard?: boolean;
}

export const NEXT_TITLE = 'The next card';
const NEXT_REF = 'AGT-7011';
const NEXT_ID = 'agt-7011-next';

const LANE_LISTS: Record<string, string> = { '2-ready': 'ready', '3-progress': 'progress', '4-auto-review': 'autoReview',
  '5-human-review': 'humanReview', '5e-escalated': 'escalated', '6-completed': 'completed' };

/** @returns The paths of all requests for this card, in order. */
export async function mockOverviewTab(page: Page, fixture: OverviewFixture = {}): Promise<string[]> {
  const info = await mockDeliveryTab(page, { ...waitingDelivery(), document: fixture.info?.['mode'] === 'concept' }, {
    enteredLaneAt: '2026-12-28T11:58:00Z', ...fixture.info,
    integration: fixture.info?.['integration'] ?? { status: 'integrated', integrationBranch: 'develop', sha: 'abcdef0123456789abcdef0123456789abcdef01' } });
  const next = { ...info, id: NEXT_ID, key: NEXT_REF, displayKey: NEXT_REF, taskKey: info.taskKey.replace(TASK_ID, NEXT_ID), title: NEXT_TITLE };
  const cards = fixture.next && !fixture.nextOffBoard ? [info, next] : [info];
  const lanes = { backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [], failedPickup: [], codeNotComplete: [],
    autoReview: [], humanReview: [], escalated: [], completed: [], archive: [] };
  await page.route('**/api/v1/studio/board**', route => json(route, { ...lanes, [LANE_LISTS[String(info.state)]]: cards }));
  if (fixture.nextOffBoard) {
    const entry = ({ taskKey, key, id, title }: typeof next) => ({ taskKey, routeKey: key, id, title, watchPath: 'C:/fixtures/not-registered' });
    await page.addInitScript(jobs => sessionStorage.setItem('app:lanePager:v2',
      JSON.stringify({ lane: '5-human-review', jobs, index: 0, capturedAt: 0 })), [entry(info), entry(next)]);
    await page.route(new RegExp(`/api/v1/projects/[^/]+/tasks/(?:${NEXT_REF}|${NEXT_ID})(\\?|$)`), route => json(route, { info: next,
      promptMarkdown: '# Fixture', statusMarkdown: 'Delivered.', log: [], promptHistory: [], reviewEvidence: [] }));
  }
  const api = `**/api/tasks/${TASK_ID}`;
  await page.route(`${api}/figures**`, route => json(route, fixture.figures ?? cardFigures()));
  await page.route(`${api}/team**`, route => json(route, typeof fixture.team === 'function' ? fixture.team() : fixture.team ?? cardTeam()));
  await page.route(`${api}/code-review/list**`, route => json(route, { entries: [] }));
  await page.route(`${api}/details/overview**`, route => json(route, resource('overview', { decision: null, planningSpawn: null, conceptDossier: null,
    olderBriefDelivery: null, relatedWikiPages: [], creationSource: 'operator', completionClaim: null, needsInput: null,
    parkedBlocker: fixture.info?.['parkedBlocker'] ?? null, waitsOn: null, acceptanceAttemptGap: null,
    references: { dependsOn: [], relatedTo: [], blockedBy: [], supersedes: [] } })));
  if (fixture.next) await mockNextCard(page, next, fixture);
  for (const decision of ['accept', 'send-back'])
    await page.route(`**/api/tasks/*/human-review/${decision}**`, route => {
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

/** The reads of the second card that its Overview needs. Everything else answers as for a card without records. */
async function mockNextCard(page: Page, next: Awaited<ReturnType<typeof mockDeliveryTab>>, fixture: OverviewFixture): Promise<void> {
  const own = (name: string, data: unknown) => ({ ...resource(name, data), id: next.id, taskKey: next.taskKey });
  const api = `**/api/tasks/${next.id}`;
  await page.route(new RegExp(`/api/tasks/(?:${NEXT_REF}|${next.id})(\\?|$)`), route => json(route, { info: next }));
  await page.route(new RegExp(`/api/tasks/(?:${NEXT_REF}|${next.id})/core(\\?|$)`), route => json(route, coreOf(next, { enteredLaneAt: '2026-12-28T11:58:00Z' })));
  await page.route(`${api}/figures**`, route => json(route, fixture.figures ?? cardFigures()));
  await page.route(`${api}/details/git**`, route => json(route, own('git', { mergeSignal: null, integration: next.integration, publishSignal: null,
    testEvidence: null, commit: next.commit, commits: next.commits, provenance: null })));
  await page.route(`${api}/details/overview**`, route => json(route, own('overview', { decision: null, planningSpawn: null, conceptDossier: null,
    olderBriefDelivery: null, relatedWikiPages: [], creationSource: 'operator', completionClaim: null, needsInput: null, parkedBlocker: null, waitsOn: null,
    acceptanceAttemptGap: null, references: { dependsOn: [], relatedTo: [], blockedBy: [], supersedes: [] } })));
  await page.route(`${api}/details/documents**`, route => json(route, own('documents', { name: 'status', markdown: 'Delivered.', summaryState: null })));
  await page.route(`${api}/details/review**`, route => json(route, own('review', { reviewProjection: null, evidence: null })));
}

const FOLLOW_UP = join(__dirname, '../../src/app/features/task-detail/components/escalation-details/fixtures/agt-2975-orchestrator-follow-up.md');

/** A card the Auto Review watchdog stopped, with every part the state panel can hold for it. */
export const WATCHDOG_STOP = {
  state: '5e-escalated', orchestratorVerdict: 'escalate', enteredLaneAt: '2026-12-28T08:00:00Z',
  parkedBlocker: { lane: '5e-escalated', blockerType: 'environmental', conditionKind: 'review-retry-available',
    conditionDescription: 'The completed delivery is still current and can receive a fresh review.',
    reason: '[environmental] Auto Review had no active owner for 7 minutes.', parkedAt: '2026-12-28T08:00:00Z',
    cause: 'escalated', causeDetail: 'auto-review-stranded', recallStatus: null, lastEvaluatedAt: '2026-12-28T12:00:00Z',
    detail: 'The completed delivery is available for Retry review.', evaluationAgeSeconds: 0, evaluationStale: false,
    requiresDecisionCard: false, needsInputFile: null, decision: null },
};

/** The receipt, the council reaction and the follow-up document of {@link WATCHDOG_STOP}. Call it after `mockOverviewTab`. */
export async function mockWatchdogEvidence(page: Page): Promise<void> {
  const api = `**/api/tasks/${TASK_ID}`;
  const at = '2026-12-28T07:59:00Z';
  await page.route('**/api/watcher/interventions?**', route => json(route, { count: 1, interventions: [{
    kind: 'auto-review-stranded', host: 'task-server', project: 'fixture', decidedAtUtc: at, affectedCards: [TASK_ID], headline: 'Auto Review parked',
    receipt: { id: 'watchdog-1', subject: `auto-review:${TASK_ID}`, action: 'Escalate', autonomy: 'A1', status: 'escalated', observed: 'No Auto Review owner.',
      done: 'The card was parked.', why: 'The scheduled retry passed its overdue limit.', before: '4-auto-review', after: '5e-escalated',
      undo: 'Undo restores Auto Review.', chain: [], undoable: true } }] }));
  const fileName = 'code-review-grade-2026-12-28T07-40-00Z.md';
  await page.route(`${api}/code-review/list**`, route => json(route, { entries: [{ fileName, verdict: 'concerns', grade: 'C',
    summary: 'One gap is open.', model: 'claude-opus-5-6', cliType: 'claude', runAt: '2026-12-28T07:40:00Z',
    councilReaction: { createdAt: at, reviewFileName: fileName, grade: 'C', disposition: 'escalate', summary: 'One finding is open and the review lost its host.',
      assessments: [{ finding: 'The lease is released twice.', action: 'escalate', reason: 'The review could not run again.' }],
      startsNewRound: false, targetJobId: null, targetRunAttempt: null } }] }));
  await page.route('**/files/orchestrator-follow-up.md**', route =>
    route.fulfill({ status: 200, contentType: 'text/plain', body: readFileSync(FOLLOW_UP, 'utf8') }));
}
