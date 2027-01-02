import { test, expect, type Page, type TestInfo } from '@playwright/test';
import * as path from 'path';
import { mkdirSync, readFileSync, writeFileSync } from 'fs';
import { contrastRatio } from '../helpers/contrast';
import { sampleColours } from '../helpers/theme';
import { stubMockedStudioSession } from '../helpers/mocked-shell';
import { openPaneTab } from '../helpers/task-panes';

/**
 * Escalation summary panel — collapsible + compact (AGT-2060, round 2 on AGT-2019).
 *
 * Round 1 (AGT-2019) shipped a prominent escalation card. Operator feedback:
 * it is a "RIESIGE Karte" that must be collapsible so the rest of the detail
 * view stays reachable. This round makes the panel:
 *   1. COLLAPSIBLE — the whole header row is the toggle; state remembered per task.
 *   2. DEFAULT by lane — open on the acute `5e-escalated` lane, closed elsewhere
 *      (an escalate verdict parked in `5-human-review` is historical context).
 *   3. COMPACT — the header carries a one-line essence (reason category · review
 *      grade · merge status); the gate checklist + detail grid live in the
 *      height-capped, internally-scrolling body shown only when expanded.
 *   4. NO left accent line (operator hard-rule).
 *
 * Fully mocked so it is deterministic and needs no live backend.
 */

const PROJECT = 'fixture-escalation';
const WATCH_PATH = 'C:/fixtures/escalation';
const JOB_ID = 'AGT-1994-fixture';

// Production builds register a service worker after boot; block it so delayed
// grade-file reads still pass through the deterministic route fixtures.
test.use({ serviceWorkers: 'block' });

const SHOTS_DIR = process.env.JOB_RESULTS_DIR?.trim()
  ? path.join(process.env.JOB_RESULTS_DIR, '.')
  : path.resolve(__dirname, '../../test-results/escalation-summary');

/** Persist a shot both as a report attachment and as a durable file under results/. */
async function saveShot(testInfo: TestInfo, name: string, body: Buffer): Promise<void> {
  await testInfo.attach(name, { body, contentType: 'image/png' });
  try {
    mkdirSync(SHOTS_DIR, { recursive: true });
  } catch {
    /* best-effort: the attachment above is the fallback */
  }
}

function buildInfo(state: string, emptyContext = false, checkoutMissing = false) {
  return {
    id: JOB_ID,
    taskKey: `${WATCH_PATH}::${JOB_ID}`,
    title: 'Result-Templates Teil 2: JSON-Meta-Haelfte',
    state,
    orchestratorVerdict: 'escalate',
    agent: 'claude',
    cliType: 'claude',
    model: 'claude-opus-4-8',
    watchPath: WATCH_PATH,
    projectName: PROJECT,
    folderPath: `${WATCH_PATH}/.orchestrator/jobs/${state}/${JOB_ID}`,
    execution: null,
    kind: 'task',
    commit: null,
    commits: emptyContext ? [] : [
      { sha: 'b2ed3f47', shortSha: 'b2ed3f47', message: 'first slice', filesChanged: 3, files: ['a.ts', 'b.ts', 'c.ts'], at: '2026-07-09T18:00:00Z' },
      { sha: '1a526e97', shortSha: '1a526e97', message: 'wire it', filesChanged: 2, files: ['c.ts', 'd.ts'], at: '2026-07-09T19:00:00Z' },
    ],
    mergeSignal: emptyContext ? null : {
      branch: 'task/AGT-1994',
      inIntegration: true,
      inRelease: true,
      integrationBranch: 'main',
      releaseBranch: 'main',
      integrationSha: 'b2ed3f4',
      releaseSha: '1a526e9',
    },
    // AGT-2717: the escalation banner reads the canonical review projection
    // instead of counting `code-review/list` entries client-side; keep this
    // fixture's rounds/outcome in sync with CODE_REVIEW_LIST above.
    reviewProjection: emptyContext ? null : {
      attempts: [
        {
          plane: 'local', attemptId: 'code-review-grade-2026-07-09T19-22-02Z', receivedAt: '2026-07-09T19:22:02Z',
          outcome: 'pass', grade: 'B', buildTestsResult: 'not-proven', buildTestsReason: null, aspects: [],
          subjectSha: null, reportRef: 'code-review-grade-2026-07-09T19-22-02Z.md',
        },
        {
          plane: 'local', attemptId: 'code-review-grade-2026-07-09T18-22-02Z', receivedAt: '2026-07-09T18:22:02Z',
          outcome: 'concerns', grade: 'C', buildTestsResult: 'not-proven', buildTestsReason: null, aspects: [],
          subjectSha: null, reportRef: 'code-review-grade-2026-07-09T18-22-02Z.md',
        },
        {
          plane: 'local', attemptId: 'code-review-grade-2026-07-09T17-22-02Z', receivedAt: '2026-07-09T17:22:02Z',
          outcome: 'concerns', grade: 'D', buildTestsResult: 'not-proven', buildTestsReason: null, aspects: [],
          subjectSha: null, reportRef: 'code-review-grade-2026-07-09T17-22-02Z.md',
        },
      ],
      rounds: 3,
      latestPlane: 'local',
      latestOutcome: 'pass',
      latestReceivedAt: '2026-07-09T19:22:02Z',
      blockingAspects: [],
      delivery: { status: 'integrated', reason: null },
      decisionRequired: { required: true, source: 'escalation-event', reason: null },
    },
    tags: [],
    ownerClientId: 'local-default',
    lastUsage: null,
    integration: checkoutMissing ? {
      status: 'pending', integrationBranch: 'main', deliveryRef: 'task/AGT-1994', sha: null,
      detail: 'Integration failed', failure: {
        code: 'server-checkout-missing', label: 'Server checkout needed', rebaseRecoveryAvailable: false,
        replayAvailable: false,
        reason: 'This project needs a server checkout before delivery can integrate.',
      },
    } : null,
  };
}

function buildDetail(state: string, emptyContext = false, checkoutMissing = false) {
  return {
    info: buildInfo(state, emptyContext, checkoutMissing),
    promptMarkdown: '# Task',
    promptHistory: [],
    titleHistory: [],
    statusMarkdown: '# Status\nResult: escalated\n\n- test bullet one\n- test bullet two\n- test bullet three',
    statusGeneration: null,
    contextUsage: null,
    log: [],
    summaryState: { status: 'ready', startedAt: null, finishedAt: null, errorMessage: null, bytesWritten: 10 },
    reviewEvidence: [],
  };
}

const LONG_COUNCIL_CONTEXT = Array.from(
  { length: 18 },
  (_, index) => `### Council finding ${index + 1}\nThe review reaction keeps the complete finding context for round three, including evidence, affected files, and the required focused verification.`,
).join('\n\n');

const FOLLOW_UP = [
  '# Orchestrator follow-up',
  '',
  'STEER THE DIFF, DO NOT RESTART: close out only the open items.',
  '',
  '- [ ] Frontend build/unit/Playwright verification skipped (worktree limitation).',
  '- [ ] Live Haiku probe not run (dev backend offline).',
  '- [ ] Structured JSON aspect artefacts left for follow-up.',
  '- [ ] Preserve the complete council reaction and its focused evidence.',
  '',
  LONG_COUNCIL_CONTEXT,
].join('\n');

const CODE_REVIEW_LIST = {
  entries: [
    {
      fileName: 'code-review-grade-2026-07-09T19-22-02Z.md',
      verdict: 'pass',
      grade: 'B',
      summary: 'High-quality, wired, well-tested first slice that defers the JSON half and two metrics.',
      model: 'claude-opus-4-8',
      cliType: 'claude',
      runAt: '2026-07-09T19:22:02Z',
      councilReaction: {
        createdAt: '2026-07-09T19:22:03Z',
        reviewFileName: 'code-review-grade-2026-07-09T19-22-02Z.md',
        grade: 'B',
        disposition: 'escalate',
        summary: `Escalate 4 open review findings; loop budget exhausted.\n\n${LONG_COUNCIL_CONTEXT}`,
        assessments: [
          { finding: 'Preserve the complete council response.', action: 'escalate', reason: 'Review-loop budget exhausted.' },
          { finding: 'Render every grade document.', action: 'escalate', reason: 'Review-loop budget exhausted.' },
          { finding: 'Keep artifact history reachable.', action: 'escalate', reason: 'Review-loop budget exhausted.' },
          { finding: 'Verify the three-round card.', action: 'escalate', reason: 'Review-loop budget exhausted.' },
        ],
        startsNewRound: false,
        targetJobId: null,
        targetRunAttempt: null,
      },
    },
    {
      fileName: 'code-review-grade-2026-07-09T18-22-02Z.md',
      verdict: 'concerns',
      grade: 'C',
      summary: 'Round two found two remaining gaps.',
      model: 'claude-opus-4-8',
      cliType: 'claude',
      runAt: '2026-07-09T18:22:02Z',
      councilReaction: {
        createdAt: '2026-07-09T18:22:03Z',
        reviewFileName: 'code-review-grade-2026-07-09T18-22-02Z.md',
        grade: 'C',
        disposition: 'reissue',
        summary: 'Fix two review findings in the next round.',
        assessments: [
          { finding: 'Show all findings.', action: 'fixNextRound', reason: 'Concrete review deficiency.' },
          { finding: 'Add browser evidence.', action: 'fixNextRound', reason: 'Concrete review deficiency.' },
        ],
        startsNewRound: true,
        targetJobId: JOB_ID,
        targetRunAttempt: 3,
      },
    },
    {
      fileName: 'code-review-grade-2026-07-09T17-22-02Z.md',
      verdict: 'concerns',
      grade: 'D',
      summary: 'Round one found an incomplete operator handoff.',
      model: 'claude-opus-4-8',
      cliType: 'claude',
      runAt: '2026-07-09T17:22:02Z',
      councilReaction: {
        createdAt: '2026-07-09T17:22:03Z',
        reviewFileName: 'code-review-grade-2026-07-09T17-22-02Z.md',
        grade: 'D',
        disposition: 'reissue',
        summary: 'Fix one review finding in the next round.',
        assessments: [
          { finding: 'Replace raw Markdown in the banner.', action: 'fixNextRound', reason: 'Concrete review deficiency.' },
        ],
        startsNewRound: true,
        targetJobId: JOB_ID,
        targetRunAttempt: 2,
      },
    },
  ],
};

const GRADE_DOCUMENTS = new Map(CODE_REVIEW_LIST.entries.map((entry, index) => [
  entry.fileName,
  [
    '---',
    `grade: ${entry.grade}`,
    `summary: ${entry.summary}`,
    '---',
    '',
    `# Grade document body round ${3 - index}`,
    '',
    index === 0 ? LONG_COUNCIL_CONTEXT : entry.summary,
    '',
    'Complete review evidence remains readable to the final sentence.',
  ].join('\n'),
]));

const TIMELINE = [
  {
    ts: '2026-07-09T18:20:00Z',
    kind: 'quality_loop_reopened',
    actor: 'quality-loop',
    summary: 'Reopened after build/test gate.',
    details: { cause: 'build/test gate failed', reason: 'npm test exit 1' },
  },
  {
    ts: '2026-07-09T19:10:00Z',
    kind: 'quality_loop_reopened',
    actor: 'quality-loop',
    summary: 'Reopened after verification findings.',
    details: { cause: 'verification gate', reason: 'bundle budget and apply_patch stderr' },
  },
  {
    ts: '2026-07-09T19:45:00Z',
    kind: 'orchestrator_escalated',
    actor: 'orchestrator',
    summary: 'escalated',
    details: {
      reason: `Completion gate found unfinished work in the previous run.\n\n${LONG_COUNCIL_CONTEXT}`,
      cause: 'completion-gate',
      attempt: '3',
      maxAttempts: '3',
    },
  },
];

async function installRoutes(page: Page, state: string, emptyContext = false, recentAttempt = false,
  parkedReason = 'Push protection rejected the branch.', checkoutMissing = false): Promise<void> {
  const info = {
    ...buildInfo(state, emptyContext, checkoutMissing),
    ...(recentAttempt ? {
      parkedBlocker: {
        blockerType: 'operator-decision', conditionKind: 'manual',
        conditionDescription: 'Waiting for an operator decision.',
        lane: state, parkedAt: '2026-10-06T04:22:54Z', parkedForSeconds: 59,
        reason: parkedReason, recallStatus: 'blocked',
        lastEvaluatedAt: null, detail: '', decision: null, needsInputFile: null,
        evaluationAgeSeconds: null, evaluationStale: false, requiresDecisionCard: true,
      },
    } : {}),
  };
  const detail = buildDetail(state, emptyContext, checkoutMissing);
  if (recentAttempt) {
    detail.info = info;
  }
  const grouped = {
    backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [],
    failedPickup: [], codeNotComplete: [], review: [], autoReview: [],
    humanReview: state === '5-human-review' ? [info] : [],
    escalated: state === '5e-escalated' ? [info] : [],
    completed: [], archive: [],
  };

  // Catch-all first (lowest priority); specific routes registered later win.
  await page.route('**/api/**', (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: '[]' }).catch(() => undefined));
  await stubMockedStudioSession(page);

  // Shell boot dependencies.
  await page.route('**/api/v1/studio/auth/status', (route) =>
    route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify({ profile: 'local', bootstrapRequired: false, authenticated: true, user: null }),
    }));
  await page.route('**/api/watch-paths**', (route) =>
    route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify([{ name: PROJECT, path: WATCH_PATH, rootPath: WATCH_PATH, repositoryPath: WATCH_PATH }]),
    }));
  await page.route('**/api/environment**', (route) =>
    route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify({ isDev: false, devTools: { updateStableEnabled: false, deleteE2EJobsEnabled: false } }),
    }));
  await page.route(/\/api\/v1\/studio\/runner\/status(\?|$)/, (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ projects: {} }) }));
  await page.route('**/api/cli/quota**', (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ at: '2026-07-09T20:00:00Z', snapshots: [] }) }));
  await page.route('**/api/usage/cockpit**', (route) => {
    const calendar = {
      timeZone: 'UTC', weekStart: 1, dayStartUtc: '2026-10-06T00:00:00Z',
      dayEndUtc: '2026-10-07T00:00:00Z', weekStartUtc: '2026-10-05T00:00:00Z',
      weekEndUtc: '2026-10-12T00:00:00Z',
    };
    const unavailable = { status: 'unavailable', observedAt: null, ttlSeconds: null };
    return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({
      snapshotVersion: 1, workspaceId: 'fixture', timeZone: 'UTC', weekStart: 1,
      generatedAt: '2026-10-06T00:00:00Z', calendar, clis: [],
      cost: { currency: 'USD', calendar, todayUsd: null, weekUsd: null, projects: [],
        coverage: unavailable, pricingVersion: 'fixture', normalizationVersion: 'fixture',
        ledgerEndpointTemplate: '' },
      runs: [], slots: [], sources: {},
    }) });
  });
  await page.route('**/api/v1/studio/board**', (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(grouped) }));
  await page.route('**/api/projects/*/workbenches**', (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ items: [] }) }));

  // Detail (broad) — must be registered before the narrower sub-routes below.
  await page.route(new RegExp(`/api/v1/projects/[^/]+/tasks/${JOB_ID}(\\?|$)`), (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(detail) }));

  // The Overview tab polls `/api/tasks/{id}/pipeline`; answer the real shape
  // (`null` = no pipeline yet) so no shell-error overlay floats over the panel.
  await page.route(/\/api\/tasks\/[^/]+\/pipeline(\?|$)/, (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: 'null' }));
  await page.route(/\/api\/tasks\/[^/]+\/session-events(\?|$)/, (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({
      events: [], sessionChain: [], currentSessionId: null,
    }) }));

  // Narrow sub-routes win over the detail route (registered later).
  await page.route('**/code-review/list**', (route) =>
    route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify(emptyContext ? { entries: [] } : CODE_REVIEW_LIST),
    }));
  await page.route('**/files/orchestrator-follow-up.md**', (route) =>
    route.fulfill(emptyContext
      ? { status: 404, contentType: 'text/plain', body: '' }
      : { status: 200, contentType: 'text/plain', body: FOLLOW_UP }));
  await page.route('**/files/code-review-grade-*.md**', (route) => {
    const fileName = decodeURIComponent(new URL(route.request().url()).pathname.split('/').at(-1) ?? '');
    return route.fulfill({
      status: 200,
      contentType: 'text/plain',
      body: GRADE_DOCUMENTS.get(fileName) ?? '# Missing grade fixture',
    });
  });
  await page.route(/\/api\/tasks\/[^/]+\/runs(\?|$)/, (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({
      runCount: recentAttempt ? 1 : 0,
      firstStartedAt: recentAttempt ? '2026-10-06T04:21:54Z' : null,
      lastActivityAt: recentAttempt ? '2026-10-06T04:22:53Z' : null,
      hasActiveRun: false,
      runs: recentAttempt ? [{
        index: 1, startedAt: '2026-10-06T04:21:54Z', endedAt: '2026-10-06T04:22:53Z',
        status: 'failed', reason: 'Push protection rejected the branch.',
      }] : [],
    }) }));
  await page.route('**/timeline**', (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(TIMELINE) }));
}

/**
 * Dismiss any transient "Unexpected application error" overlay before capturing
 * (an un-mocked shell poll can raise one and it would bleed into the shot).
 */
async function dismissAppErrorDialog(page: Page): Promise<void> {
  const dialog = page.getByTestId('error-dialog');
  for (let i = 0; i < 3 && (await dialog.isVisible().catch(() => false)); i++) {
    await page.keyboard.press('Escape');
    await dialog.waitFor({ state: 'hidden', timeout: 2_000 }).catch(() => undefined);
  }
}

async function setTheme(page: Page, theme: 'dark' | 'light'): Promise<void> {
  await page.evaluate((t) => {
    document.documentElement.dataset['studioTheme'] = t;
    try { localStorage.setItem('atp.studio.theme', t); } catch { /* ignore */ }
  }, theme);
}

async function openDetail(page: Page, state: string, emptyContext = false, recentAttempt = false,
  parkedReason?: string, beforeOpen?: () => Promise<void>, checkoutMissing = false): Promise<void> {
  await page.setViewportSize({ width: 1440, height: 960 });
  await installRoutes(page, state, emptyContext, recentAttempt, parkedReason, checkoutMissing);
  await beforeOpen?.();
  await page.goto(`/?job=${encodeURIComponent(JOB_ID)}&watchPath=${encodeURIComponent(WATCH_PATH)}`);
  await page.addStyleTag({ content: '[data-testid="studio-overlay-root"], [role="alert"] { display: none !important; }' });
  await expect(page.getByTestId('escalation-summary')).toBeVisible({ timeout: 20_000 });
}

type ThemeShots = Record<'dark' | 'light', Buffer>;

async function shootBothThemes(page: Page, testInfo: TestInfo, baseName: string): Promise<ThemeShots> {
  const panel = page.getByTestId('escalation-summary');
  const out: Partial<ThemeShots> = {};
  for (const theme of ['dark', 'light'] as const) {
    await setTheme(page, theme);
    await page.waitForTimeout(200);
    await dismissAppErrorDialog(page);
    await panel.scrollIntoViewIfNeeded();
    const shot = await panel.screenshot();
    const name = `${baseName}-${theme}--mocked.png`;
    await saveShot(testInfo, name, shot);
    writeFileSync(path.join(SHOTS_DIR, name), shot);
    out[theme] = shot;
  }
  return out as ThemeShots;
}

test.describe('Escalation summary panel — collapsible + compact', () => {
  test('missing server checkout points to setup and cannot be reissued', async ({ page }) => {
    await openDetail(page, '5e-escalated', false, false, undefined, undefined, true);
    const panel = page.getByTestId('escalation-summary');
    await expect(panel.getByTestId('server-checkout-remedy')).toBeVisible();
    await expect(panel.getByTestId('server-checkout-remedy').getByRole('link', { name: 'Open Project Settings' }))
      .toHaveAttribute('href', /\/#\/projects\/fixture-escalation\/settings$/);
    await expect(panel.getByTestId('server-checkout-remedy').getByRole('link', { name: 'Read the setup guide' }))
      .toHaveAttribute('href', /networked-task-server\.md#project-checkouts$/);
    await expect(panel.getByTestId('escalation-action-reissue-escalated')).toHaveCount(0);
    await expect(page.getByTestId('triage-action-reissue-escalated')).toHaveCount(0);
    mkdirSync(SHOTS_DIR, { recursive: true });
    // The task header carries the lane's actions.
    const header = page.getByTestId('task-header');
    await expect(header.getByRole('button', { name: 'Continue (reissue)' })).toHaveCount(0);
    const remedy = panel.getByTestId('server-checkout-remedy');
    const capture = async (suffix: string) => {
      await header.screenshot({ path: path.join(SHOTS_DIR, `server-checkout-detail-header-${suffix}.png`), animations: 'disabled' });
      await panel.screenshot({ path: path.join(SHOTS_DIR, `server-checkout-escalation-summary-${suffix}.png`), animations: 'disabled' });
      await remedy.screenshot({ path: path.join(SHOTS_DIR, `server-checkout-remedy-${suffix}.png`), animations: 'disabled' });
    };
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await capture(theme);
    }
    await setTheme(page, 'light');
    await page.setViewportSize({ width: 390, height: 844 });
    await capture('390');
  });

  test('after the checkout is fixed, Retry integration merges the same delivery without a reissue', async ({ page }) => {
    // AGT-3810 (AGT-3795): the owner configures the checkout, the card then
    // offers Retry integration instead of a new coding run.
    await openDetail(page, '5e-escalated', false, false, undefined, undefined, true);
    const panel = page.getByTestId('escalation-summary');
    await expect(panel.getByTestId('server-checkout-remedy')).toBeVisible();
    await expect(panel.getByTestId('server-checkout-retry')).toHaveCount(0);

    // The checkout now exists: the backend marks the same failure as replayable.
    const ready = buildDetail('5e-escalated', false, true);
    ready.info.integration = { ...ready.info.integration!, status: 'conflict-skipped',
      failure: { ...ready.info.integration!.failure, replayAvailable: true } };
    const retries: string[] = [];
    await page.route('**/api/v1/studio/board**', (route) => route.fulfill({
      status: 200, contentType: 'application/json', body: JSON.stringify({
        backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [],
        failedPickup: [], codeNotComplete: [], review: [], autoReview: [], humanReview: [],
        escalated: [ready.info], completed: [], archive: [],
      }) }));
    await page.route(new RegExp(`/api/v1/projects/[^/]+/tasks/${JOB_ID}(\\?|$)`), (route) =>
      route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(ready) }));
    await page.route(/\/api\/tasks\/[^/]+\/integration\/retry(\?|$)/, (route) => {
      retries.push(route.request().method());
      return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({
        status: 'integrated', movedTo: '5-human-review', reason: 'The delivery integrated without a new review round.',
        outcome: 'Merged', rung: 0, deliverySha: '1a526e97', integrationBranch: 'main', reviewReused: true,
      }) });
    });
    await page.reload();
    await page.addStyleTag({ content: '[data-testid="studio-overlay-root"], [role="alert"] { display: none !important; }' });
    const remedy = page.getByTestId('escalation-summary').getByTestId('server-checkout-remedy');
    const retry = remedy.getByTestId('server-checkout-retry');
    await expect(retry).toBeVisible({ timeout: 20_000 });
    await expect(retry).toHaveText('Retry integration');
    await expect(page.getByTestId('escalation-summary').getByTestId('escalation-action-reissue-escalated')).toHaveCount(0);
    mkdirSync(SHOTS_DIR, { recursive: true });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await remedy.screenshot({ path: path.join(SHOTS_DIR, `server-checkout-retry-ready-${theme}.png`), animations: 'disabled' });
    }
    await setTheme(page, 'light');

    await retry.click();
    await expect(remedy.getByTestId('server-checkout-retry-outcome'))
      .toContainText('Integrated into main without a new coding run.');
    expect(retries).toEqual(['POST']);
    await remedy.screenshot({ path: path.join(SHOTS_DIR, 'server-checkout-retry-integrated-light.png'), animations: 'disabled' });
  });

  test('missing integration base names the branch and keeps setup links', async ({ page }) => {
    const detail = buildDetail('5e-escalated', false, true);
    detail.info.integration = { ...detail.info.integration!, integrationBranch: 'develop',
      failure: { ...detail.info.integration!.failure,
        reason: "Integration worktree base 'refs/remotes/origin/develop' is unavailable after fetch; preparation cannot use the developer checkout's HEAD.",
        replayAvailable: false } };
    await openDetail(page, '5e-escalated', false, false, undefined, undefined, true);
    await page.route(new RegExp(`/api/v1/projects/[^/]+/tasks/${JOB_ID}(\\?|$)`), route =>
      route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(detail) }));
    await page.reload();
    const remedy = page.getByTestId('escalation-summary').getByTestId('server-checkout-remedy');
    await expect(remedy).toContainText('origin/develop');
    await expect(remedy.getByRole('link', { name: 'Open Project Settings' })).toBeVisible();
    await expect(remedy.getByRole('link', { name: 'Read the setup guide' })).toBeVisible();
    await expect(remedy.getByTestId('server-checkout-retry')).toHaveCount(0);
    mkdirSync(SHOTS_DIR, { recursive: true });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await remedy.screenshot({ path: path.join(SHOTS_DIR, `server-checkout-base-missing-${theme}.png`), animations: 'disabled' });
    }
  });

  test.beforeEach(() => test.setTimeout(90_000));

  test('gate infrastructure park offers retry and project switch without coding actions', async ({ page }, testInfo) => {
    // Keep the mock socket online so the app-wide offline guard allows this POST.
    await page.route('**/hubs/v1/studio/negotiate**', route => route.fulfill({ json: {
      connectionId: 'gate-retry-mock', connectionToken: 'gate-retry-mock', negotiateVersion: 1,
      availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }],
    } }));
    await page.routeWebSocket('**/hubs/v1/studio**', socket => {
      socket.onMessage(message => {
        if (message.toString().includes('"protocol":"json"')) socket.send('{}\u001e');
      });
    });
    let retries = 0;
    let enabledOnSave: boolean | null = null;
    await openDetail(page, '5e-escalated', true, true,
      '[gate-infrastructure] The verification gate could not run. Check the remote gate host and worker, then retry the gate.',
      async () => {
        const info = { ...buildInfo('5e-escalated', true), parkedBlocker: {
          blockerType: 'gate-infrastructure', conditionKind: 'manual',
          conditionDescription: 'The remote gate worker needs attention.',
          lane: '5e-escalated', parkedAt: '2026-10-06T04:22:54Z', parkedForSeconds: 59,
          reason: '[gate-infrastructure] The verification gate could not run. Check the remote gate host and worker, then retry the gate.',
          recallStatus: 'blocked', lastEvaluatedAt: null, detail: '', decision: null,
          needsInputFile: null, evaluationAgeSeconds: null, evaluationStale: false,
          requiresDecisionCard: false,
        } };
        await page.route(new RegExp(`/api/v1/projects/[^/]+/tasks/${JOB_ID}(\\?|$)`), route =>
          route.fulfill({ status: 200, contentType: 'application/json',
            body: JSON.stringify({ ...buildDetail('5e-escalated', true), info }) }));
        const gateSettings = {
          enabled: true, scope: 'code', planner: 'threshold', minimumSize: 2, maximumSize: 4,
          deadlineMinutes: 20, lookAheadMinutes: 10, urgentTags: [], riskPolicy: 'balanced',
          overlap: 'adjacent', reviewTestLevel: 'build-only', gateTimeoutMinutes: 25,
          preCheckEnabled: false, advisor: { mode: 'off', cliType: 'codex', timeoutSeconds: 30 },
        };
        await page.route(`**/api/projects/${PROJECT}/batch-gate`, route => {
          if (route.request().method() === 'PUT') enabledOnSave = route.request().postDataJSON().enabled;
          return route.fulfill({ status: 200, contentType: 'application/json',
            body: JSON.stringify({ settings: gateSettings, limits: { hardMaximumSize: 8 } }) });
        });
        await page.route(`**/api/projects/${PROJECT}/batch-gate/infrastructure/${JOB_ID}/retry`, route => {
          retries++;
          return route.fulfill({ status: 202, contentType: 'application/json', body: JSON.stringify({ requestId: 'retry-1', taskKey: JOB_ID, requestedAtUtc: '2026-11-17T10:00:00Z', status: 'pending' }) });
        });
      });
    const parked = page.getByTestId('parked-blocker');
    await expect(parked).toContainText('The verification gate could not run.');
    for (const width of [1440, 390]) {
      await page.setViewportSize({ width, height: 900 });
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        const shot = await parked.screenshot();
        const name = `gate-infrastructure-park-${width}-${theme}--mocked.png`;
        await saveShot(testInfo, name, shot);
        writeFileSync(path.join(SHOTS_DIR, name), shot);
      }
    }
    await page.setViewportSize({ width: 1440, height: 960 });
    await expect(page.getByTestId('escalation-action-retry-gate')).toBeVisible();
    await expect(page.getByTestId('escalation-action-disable-batch')).toBeVisible();
    await expect(page.getByTestId('escalation-action-reissue-escalated')).toHaveCount(0);
    await expect(page.getByTestId('escalation-action-accept-escalated')).toHaveCount(0);
    await expect(page.getByRole('button', { name: 'Continue (reissue)' })).toHaveCount(0);
    await shootBothThemes(page, testInfo, 'gate-infrastructure-actions');
    await page.setViewportSize({ width: 390, height: 900 });
    await shootBothThemes(page, testInfo, 'gate-infrastructure-actions-390');
    await page.getByTestId('escalation-action-retry-gate').click();
    await expect(page.getByTestId('gate-infrastructure-retry-status')).toContainText('waits for the batch gate');
    await expect(page.getByTestId('escalation-action-retry-gate')).toBeDisabled();
    const pendingShot = await page.getByTestId('escalation-summary').screenshot();
    await saveShot(testInfo, 'gate-infrastructure-retry-pending.png', pendingShot);
    writeFileSync(path.join(SHOTS_DIR, 'gate-infrastructure-retry-pending.png'), pendingShot);
    expect(retries).toBe(1);
    await page.getByTestId('escalation-action-disable-batch').click();
    await expect(page.getByTestId('gate-infrastructure-outcome')).toContainText('off for this project');
    expect(enabledOnSave).toBe(false);
  });

  test('confirms selected reissue findings and owner note before moving', async ({ page }, testInfo) => {
    await openDetail(page, '5e-escalated');
    const moves: { targetState: string; reissueInstructions: { findings: string[]; note: string } }[] = [];
    await page.route(/\/move(\?|$)/, async route => {
      moves.push(route.request().postDataJSON());
      await route.fulfill({ status: 200, contentType: 'application/json', body: '{}' });
    });
    await expect(page.getByTestId('escalation-gate-items').getByRole('listitem')).toHaveCount(4);
    await page.getByTestId('studio-triage-action-reissue-escalated').click();
    await expect(page.getByTestId('escalation-confirm')).toBeVisible();
    expect(moves).toHaveLength(0);
    await page.getByTestId('escalation-confirm-cancel').click();
    await page.getByTestId('escalation-action-reissue-escalated').click();
    const dialog = page.getByTestId('escalation-confirm');
    await expect(dialog).toBeVisible();
    expect(moves).toHaveLength(0);
    await expect(dialog.getByRole('checkbox')).toHaveCount(4);
    await dialog.getByRole('checkbox').nth(1).uncheck();
    await dialog.getByTestId('escalation-owner-note').fill('Keep the retry bounded.');
    await expect(dialog.getByTestId('reissue-instructions-preview')).toContainText('Preserve the complete council response.');
    await expect(dialog.getByTestId('reissue-instructions-preview')).not.toContainText('Render every grade document.');
    await expect(dialog).not.toHaveCSS('background-color', 'rgba(0, 0, 0, 0)');
    await expect(dialog.getByTestId('escalation-owner-note')).not.toHaveCSS('background-color', 'rgba(0, 0, 0, 0)');
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      const name = `reissue-confirm-${theme}.png`;
      const shot = await page.screenshot();
      await saveShot(testInfo, name, shot);
      writeFileSync(path.join(SHOTS_DIR, name), shot);
    }
    await page.setViewportSize({ width: 390, height: 844 });
    await expect(dialog).toBeVisible();
    const mobileName = 'reissue-confirm-390px.png';
    const mobileShot = await page.screenshot();
    await saveShot(testInfo, mobileName, mobileShot);
    writeFileSync(path.join(SHOTS_DIR, mobileName), mobileShot);
    await dialog.getByTestId('escalation-confirm-submit').click();
    await expect.poll(() => moves.length).toBe(1);
    expect(moves[0].targetState).toBe('2-ready');
    expect(moves[0].reissueInstructions.note).toBe('Keep the retry bounded.');
    expect(moves[0].reissueInstructions.findings).toHaveLength(3);
    expect(moves[0].reissueInstructions.findings.join(' ')).not.toContain('Render every grade document.');
  });

  test('keeps reissue pending across navigation and updates the open card after the POST resolves', async ({ page }, testInfo) => {
    await openDetail(page, '5e-escalated');
    let releaseMove: (() => void) | undefined;
    const moveHeld = new Promise<void>(resolve => { releaseMove = resolve; });
    let moved = false;
    await page.route(/\/move(\?|$)/, async route => {
      await moveHeld;
      moved = true;
      await route.fulfill({ status: 200, contentType: 'application/json', body: '{}' });
    });
    await page.route(new RegExp(`/api/v1/projects/[^/]+/tasks/${JOB_ID}(\\?|$)`), route =>
      route.fulfill({ status: 200, contentType: 'application/json',
        body: JSON.stringify(buildDetail(moved ? '2-ready' : '5e-escalated')) }));
    await page.route('**/api/v1/studio/board**', route => {
      const info = buildInfo(moved ? '2-ready' : '5e-escalated');
      return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({
        backlog: [], preparation: [], orchestratorPrep: [],
        ready: moved ? [info] : [], progress: [], failedPickup: [],
        codeNotComplete: [], review: [], autoReview: [], humanReview: [],
        escalated: moved ? [] : [info], completed: [], archive: [],
      }) });
    });
    await page.getByTestId('escalation-action-reissue-escalated').click();
    await page.getByTestId('escalation-confirm-submit').click();
    await expect(page.getByText(/Reissuing .* to Ready/)).toBeVisible();
    await expect(page.getByTestId('studio-lane-select')).toHaveValue('5e-escalated');
    // The card's lane reads in the Brief pane's Overview (AGT-5021).
    await openPaneTab(page, 'overview');
    await expect(page.getByTestId('overview-title-lane')).toContainText('Escalated');
    await page.setViewportSize({ width: 1024, height: 800 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      const name = `reissue-pending-${theme}.png`;
      const shot = await page.screenshot();
      await saveShot(testInfo, name, shot);
      writeFileSync(path.join(SHOTS_DIR, name), shot);
    }
    await page.getByTestId('studio-nav-taskboard').click();
    await expect(page.getByText(/Reissuing .* to Ready/)).toBeVisible();
    await expect(page.getByText(/Requeued .* to Ready/)).toHaveCount(0);
    await expect(page.getByTestId('task-card').filter({ hasText: 'Result-Templates Teil 2' })).toHaveClass(/task-card--5e-escalated/);
    releaseMove?.();
    await expect(page.getByText(/Reissuing .* to Ready/)).toHaveCount(0);
    await expect(page.getByTestId('task-card').filter({ hasText: 'Result-Templates Teil 2' })).toHaveClass(/task-card--2-ready/);
    await page.goto(`/?job=${encodeURIComponent(JOB_ID)}&watchPath=${encodeURIComponent(WATCH_PATH)}`);
    await expect(page.getByTestId('studio-lane-select')).toHaveValue('2-ready');
    await openPaneTab(page, 'overview');
    await expect(page.getByTestId('overview-title-lane')).toContainText('Ready');
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      const name = `reissue-resolved-${theme}.png`;
      const shot = await page.screenshot();
      await saveShot(testInfo, name, shot);
      writeFileSync(path.join(SHOTS_DIR, name), shot);
    }
  });

  test('shows the latest continued attempt in the parked header', async ({ page }, testInfo) => {
    await openDetail(page, '5e-escalated', true, true);
    await expect(page.getByTestId('escalation-essence')).toContainText(
      'Latest attempt ended 2026-10-06 04:22 UTC and parked this card.',
    );
    await shootBothThemes(page, testInfo, 'escalation-latest-attempt');
  });

  test('releases cards parked by a gate queue overrun with one action (AGT-3219)', async ({ page }, testInfo) => {
    const queueReason = 'machine build/test gate queue wait violated machine-gate-queue budget '
      + '(limit=9327000ms, consumed=9327018ms, phase=queue)';
    let releasable = [JOB_ID, 'AGT-3214', 'AGT-3215'];
    let releases = 0;
    await openDetail(page, '5e-escalated', true, true, queueReason, async () => {
      await page.route(`**/api/projects/${PROJECT}/batch-gate/queue-stalls`, (route) =>
        route.fulfill({ status: 200, contentType: 'application/json',
          body: JSON.stringify({ project: PROJECT, releasable, openEpisode: null, recentEvents: [] }) }));
      await page.route(`**/api/projects/${PROJECT}/batch-gate/queue-stalls/release`, (route) => {
        releases++;
        const released = releasable;
        releasable = [];
        return route.fulfill({ status: 200, contentType: 'application/json',
          body: JSON.stringify({ released, refused: [] }) });
      });
    });

    const panel = page.getByTestId('gate-queue-release');
    await expect(panel).toContainText('3 cards of fixture-escalation are parked for this reason.');
    await shootBothThemes(page, testInfo, 'escalation-gate-queue-release');
    await page.getByTestId('gate-queue-release-action').click();
    await expect(page.getByTestId('gate-queue-release-outcome')).toHaveText('Released 3 cards to the gate queue.');
    await expect(page.getByTestId('gate-queue-release-action')).toHaveCount(0);
    expect(releases).toBe(1);
    await shootBothThemes(page, testInfo, 'escalation-gate-queue-released');
  });

  test('keeps the MKT-20 three-round essence bounded and every artifact readable', async ({ page }, testInfo) => {
    await openDetail(page, '5e-escalated');
    await setTheme(page, 'dark');
    await dismissAppErrorDialog(page);

    const panel = page.getByTestId('escalation-summary');
    const essence = page.getByTestId('escalation-essence');
    await expect(essence).toContainText(
      '3 review rounds (local) · latest 09.07. 19:22 pass · build and tests not proven · in develop',
    );
    await expect(essence).not.toContainText('Council finding 1');
    await expect(essence).not.toContainText('###');

    await expect(page.locator('[data-testid="escalation-gate-items"] li')).toHaveCount(4);
    await expect(page.getByTestId('escalation-gate-source')).toContainText('Council reaction');
    // AGT-3578: the camelCase wire action `escalate` renders as an open danger chip, not "accepted".
    // AGT-3403: the verdict is the shared status indicator; its inner element carries the tone.
    const chips = page.locator('[data-testid="escalation-gate-items"] [data-testid="escalation-finding-verdict"]');
    await expect(chips).toHaveText(['escalate', 'escalate', 'escalate', 'escalate']);
    await expect(chips.first()).toHaveAttribute('data-tone', 'danger');
    await expect(page.getByTestId('escalation-gate-count')).toHaveText('4 open');

    const council = page.getByTestId('escalation-council-follow-up');
    await council.locator('summary').first().click();
    const councilContent = page.getByTestId('escalation-council-follow-up-content');
    await expect(councilContent).toContainText('Council finding 18');
    await expect(councilContent.getByText('orchestrator-follow-up.md')).toBeVisible();
    await expect(page.getByTestId('escalation-follow-up-document')).toContainText('Council finding 18');
    // The text has no scroll area of its own: the first lines stand there, and "Show all" opens the rest in place.
    const councilText = page.getByTestId('first-lines-window');
    const hidden = () => councilText.evaluate((element) => element.scrollHeight - element.clientHeight);
    expect(await councilText.evaluate((element) => getComputedStyle(element).overflowY)).toBe('clip');
    expect(await hidden()).toBeGreaterThan(0);
    await page.getByTestId('first-lines-more').click();
    await expect.poll(hidden).toBe(0);
    await page.getByTestId('first-lines-more').click();
    await expect.poll(hidden).toBeGreaterThan(0);
    await council.locator('summary').first().click();

    const documents = page.getByTestId('escalation-grade-documents');
    await documents.locator('summary').first().click();
    const roundThree = page.getByTestId('escalation-grade-round-3');
    await roundThree.locator('summary').click();
    await expect(roundThree).toContainText('Grade document body round 3');
    await expect(roundThree).toContainText('Complete review evidence remains readable to the final sentence.');
    await expect(roundThree.getByTestId('file-source-history-toggle')).toBeVisible();
    const gradeScroll = await page.getByTestId('escalation-grade-body-3').evaluate((element) => ({
      clientHeight: element.clientHeight,
      scrollHeight: element.scrollHeight,
      overflowY: getComputedStyle(element).overflowY,
    }));
    expect(gradeScroll.overflowY).toBe('auto');
    expect(gradeScroll.scrollHeight).toBeGreaterThan(gradeScroll.clientHeight);
    await documents.locator('summary').first().click();
    await council.locator('summary').first().click();

    await dismissAppErrorDialog(page);
    await shootBothThemes(page, testInfo, 'escalation-mkt20-after');

    const panelHeight = await panel.evaluate((element) => element.getBoundingClientRect().height);
    // The chat beside the card (AGT-5860) takes 336 px of the width, so the text wraps more.
    expect(panelHeight).toBeLessThan(950);
  });

  test('collapses by default off the acute lane, expands on click, carries a one-line essence', async ({ page }, testInfo) => {
    // Fixture is the AGT-1994 shape: escalate verdict parked in 5-human-review.
    await openDetail(page, '5-human-review');

    const panel = page.getByTestId('escalation-summary');
    const toggle = page.getByTestId('escalation-toggle');

    // 1. Default CLOSED off the acute lane; body hidden, header still present.
    await expect(page.getByTestId('escalation-body')).toHaveCount(0);
    await expect(toggle).toHaveAttribute('aria-expanded', 'false');

    // 2. The header carries one bounded line from structured fields.
    await expect(page.getByTestId('escalation-essence')).toContainText(
      '3 review rounds (local) · latest 09.07. 19:22 pass · build and tests not proven · in develop',
    );
    await expect(page.getByTestId('escalation-essence')).not.toContainText('Council finding 1');
    const mergeSegments = page.getByTestId('escalation-merge-segment');
    await expect(mergeSegments).toHaveCount(1);
    await expect(mergeSegments).toHaveText('main merged');
    await expect(mergeSegments).toHaveAttribute('data-state', 'merged');
    // Recommendation stays on the header.
    await expect(page.getByTestId('escalation-recommendation')).toHaveText('Needs decision');
    await expect(panel.getByTestId('escalation-action-reissue-escalated')).toHaveCount(0);

    // 3. The section is fully borderless. The state panel around it has the frame (AGT-5867).
    const borders = await panel.evaluate((el) => {
      const s = getComputedStyle(el);
      return {
        left: s.borderLeftWidth,
        right: s.borderRightWidth,
        top: s.borderTopWidth,
        bottom: s.borderBottomWidth,
      };
    });
    expect(borders.left).toBe('0px');
    expect(borders.right).toBe(borders.left);
    expect(borders.top).toBe('0px');
    expect(borders.bottom).toBe(borders.top);

    const geometry = await panel.evaluate((el) => {
      const panelRect = el.getBoundingClientRect();
      const workspaceRect = el.closest('.workspace__main--studio')?.getBoundingClientRect();
      return workspaceRect ? {
        leftDelta: Math.abs(panelRect.left - workspaceRect.left),
        rightDelta: Math.abs(panelRect.right - workspaceRect.right),
      } : null;
    });
    expect(geometry).not.toBeNull();
    expect(geometry!.leftDelta).toBeLessThanOrEqual(1);
    expect(geometry!.rightDelta).toBeLessThanOrEqual(1);

    await dismissAppErrorDialog(page);
    await shootBothThemes(page, testInfo, 'agt-2519-branch-chip-wide');
    await page.setViewportSize({ width: 720, height: 960 });
    await shootBothThemes(page, testInfo, 'agt-2519-branch-chip-narrow');
    await page.setViewportSize({ width: 1440, height: 960 });
    const afterShots = await shootBothThemes(page, testInfo, 'escalation-collapsed');

    // 4. Clicking the header row expands the panel and reveals the details.
    await setTheme(page, 'dark');
    await toggle.click();
    await expect(page.getByTestId('escalation-body')).toBeVisible();
    await expect(toggle).toHaveAttribute('aria-expanded', 'true');

    // Typed council findings and all grade artifacts are available as details.
    await expect(page.locator('[data-testid="escalation-gate-items"] li')).toHaveCount(4);
    await expect(page.getByTestId('escalation-gate-source')).toContainText('Council reaction');
    await expect(page.getByTestId('escalation-gate-count')).toContainText('4 open');
    await expect(page.getByTestId('escalation-grade-documents')).toContainText('Grade documents');
    // Delivery context: deduped file count across both commits.
    await expect(page.getByTestId('escalation-delivery-counts')).toContainText('2 commits');
    await expect(page.getByTestId('escalation-delivery-counts')).toContainText('4 files');
    // Raw timeline prose stays out of both the header and the expanded summary.
    await expect(page.getByTestId('escalation-reason')).toHaveCount(0);
    const reissues = page.getByTestId('escalation-reissues');
    await expect(reissues).toBeVisible();
    await reissues.locator('summary').click();
    await expect(page.getByTestId('escalation-reissue-1')).toContainText('npm test exit 1');
    await expect(page.getByTestId('escalation-reissue-2')).toContainText('bundle budget and apply_patch stderr');
    // The escalation section no longer contributes a second merge signal.
    await expect(page.getByTestId('escalation-essence-merge')).toHaveCount(1);

    await dismissAppErrorDialog(page);
    await shootBothThemes(page, testInfo, 'escalation-expanded');

    // 5. Reconstruct the round-1 look (always-open, unbounded, left severity
    //    stripe, full title) by mutating the real panel in place, and shoot it
    //    as the "before". Same component styles, so it is a faithful mock-up of
    //    what the operator saw after AGT-2019 — not a live capture.
    await mutateToRound1(page);
    const beforeShots = await shootBothThemes(page, testInfo, 'escalation-before-round1');

    // 6. Stitch a before/after composite on an isolated page (no app chrome to
    //    bleed through): round-1 giant beside the round-2 compact collapsed head.
    await captureComposite(page, testInfo, beforeShots, afterShots);
  });

  test('defaults open on the acute 5e-escalated lane', async ({ page }, testInfo) => {
    await openDetail(page, '5e-escalated');
    // Acute lane: the operator is here to act, so the panel opens by default.
    await expect(page.getByTestId('escalation-body')).toBeVisible();
    await expect(page.getByTestId('escalation-toggle')).toHaveAttribute('aria-expanded', 'true');
    const panel = page.getByTestId('escalation-summary');
    await expect(panel.getByTestId('escalation-action-reissue-escalated')).toHaveText('Continue (reissue)');
    await expect(panel.getByTestId('escalation-action-accept-escalated')).toHaveText('Accept with reason');
    await expect(panel.getByTestId('escalation-action-discard-escalated')).toHaveText('Abort');
    const recommendation = panel.getByTestId('escalation-recommendation');
    await expect(recommendation).toHaveText('Needs decision');
    await expect(recommendation).toHaveAttribute('data-label-kind', 'status');

    const decisionContract = await panel.evaluate((element) => {
      const read = (testId: string) => {
        const node = element.querySelector<HTMLElement>(`[data-testid="${testId}"]`)!;
        const style = getComputedStyle(node);
        return {
          tag: node.tagName,
          height: node.getBoundingClientRect().height,
          radius: style.borderRadius,
          fontSize: style.fontSize,
          fontWeight: style.fontWeight,
          background: style.backgroundColor,
          borderTop: style.borderTopWidth,
          transform: style.textTransform,
        };
      };
      return {
        label: read('escalation-recommendation'),
        primary: read('escalation-action-reissue-escalated'),
        secondary: read('escalation-action-accept-escalated'),
        danger: read('escalation-action-discard-escalated'),
      };
    });
    expect(decisionContract.label).toMatchObject({
      tag: 'SPAN',
      borderTop: '0px',
      transform: 'none',
    });
    expect(decisionContract.label.background).toBe('rgba(0, 0, 0, 0)');
    expect(decisionContract.primary.height).toBe(decisionContract.secondary.height);
    expect(decisionContract.primary.height).toBe(decisionContract.danger.height);
    expect(decisionContract.primary.radius).toBe(decisionContract.secondary.radius);
    expect(decisionContract.primary.radius).toBe(decisionContract.danger.radius);
    expect(decisionContract.primary.fontSize).toBe(decisionContract.secondary.fontSize);
    expect(decisionContract.primary.fontWeight).toBe(decisionContract.secondary.fontWeight);
    await dismissAppErrorDialog(page);
    await shootBothThemes(page, testInfo, 'escalation-5e-open');
  });

  test('collapses three empty context columns into one compact row', async ({ page }, testInfo) => {
    await openDetail(page, '5e-escalated', true);
    const panel = page.getByTestId('escalation-summary');

    await expect(page.getByTestId('escalation-essence')).toContainText(
      '3 review rounds · Reissue budget exhausted',
    );
    await expect(page.getByTestId('escalation-context-empty')).toContainText(
      'Structured review findings are missing.',
    );
    await expect(page.getByTestId('escalation-context-empty')).toContainText(
      'Review artifacts are missing.',
    );
    await expect(page.getByTestId('escalation-gate-items')).toHaveCount(0);
    await expect(page.getByTestId('escalation-grade-documents')).toHaveCount(0);
    await expect(page.getByTestId('escalation-delivery')).toHaveCount(0);
    await expect(panel.getByTestId('escalation-action-reissue-escalated')).toBeEnabled();

    const height = await panel.evaluate((element) => element.getBoundingClientRect().height);
    expect(height).toBeLessThan(300);
    await dismissAppErrorDialog(page);
    await shootBothThemes(page, testInfo, 'escalation-empty-context');
  });

  test('owner-day red batch exposes the failing test in the summary and Continue preview', async ({ page }, testInfo) => {
    const diagnostic = {
      batchId: 'demo-report-batch-1', phase: 'red', outcome: 'failed',
      members: ['DEMO-20', 'DEMO-24'],
      failingTest: 'ReportExportTests.EmptyReportKeepsExportDisabled',
    };
    await openDetail(page, '5e-escalated', true, false, undefined, async () => {
      await page.route('**/results/batch-diagnostic.json**', route => route.fulfill({
        status: 200, contentType: 'application/json', body: JSON.stringify(diagnostic),
      }));
    });
    const summary = page.getByTestId('escalation-summary');
    await expect(summary.getByTestId('escalation-batch-diagnostic'))
      .toContainText('ReportExportTests.EmptyReportKeepsExportDisabled');
    await expect(summary.getByTestId('escalation-batch-diagnostic')).toContainText('demo-report-batch-1');
    await expect(summary.getByTestId('escalation-batch-diagnostic')).toContainText('DEMO-20, DEMO-24');
    await expect(summary.getByTestId('escalation-batch-artifact'))
      .toHaveAttribute('href', /\/results\/batch-diagnostic\.json/);
    await expect(summary.getByTestId('escalation-context-empty'))
      .toContainText('Structured review findings are missing');
    await summary.getByTestId('escalation-action-reissue-escalated').click();
    await expect(page.getByTestId('reissue-instructions-preview'))
      .toContainText('ReportExportTests.EmptyReportKeepsExportDisabled');
    await expect(page.getByTestId('reissue-instructions-preview'))
      .toContainText('demo-report-batch-1');
    await expect(page.getByTestId('reissue-instructions-preview'))
      .toContainText('DEMO-20, DEMO-24');
    await expect(page.getByTestId('reissue-instructions-preview'))
      .toContainText('results/batch-diagnostic.json');
    await expect(page.getByTestId('escalation-confirm-submit')).toBeEnabled();
    mkdirSync(SHOTS_DIR, { recursive: true });
    for (const theme of ['dark', 'light'] as const) {
      await setTheme(page, theme);
      const shot = await page.screenshot();
      const name = `owner-day-batch-continue-${theme}--mocked.png`;
      writeFileSync(path.join(SHOTS_DIR, name), shot);
      await testInfo.attach(name, { body: shot, contentType: 'image/png' });
    }
  });
});

test('AGT-2975-like park and follow-up stay readable in both themes', async ({ page }, testInfo) => {
  test.setTimeout(90_000);
  await installRoutes(page, '5e-escalated');
  const detail = buildDetail('5e-escalated');
  Object.assign(detail.info, {
    parkedBlocker: {
      blockerType: 'operator-decision', conditionKind: 'manual',
      conditionDescription: 'Operator decision required before the task can continue.',
      lane: '5e-escalated', parkedAt: '2026-10-06T04:00:00Z', parkedForSeconds: 7200,
      reason: 'Push protection blocked the retained checkout; choose the recovery route.',
      recallStatus: 'blocked', lastEvaluatedAt: '2026-10-06T05:00:00Z',
      detail: 'Awaiting operator decision.', evaluationAgeSeconds: 3600,
      evaluationStale: false, requiresDecisionCard: false, needsInputFile: null,
      decision: { questionId: 'push-protection-recovery', question: null, options: [], documents: [], decisionCardKey: null },
    },
  });
  await page.route(new RegExp(`/api/v1/projects/[^/]+/tasks/${JOB_ID}(\\?|$)`), route =>
    route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(detail) }));
  const followUp = readFileSync(path.resolve(__dirname, '../../src/app/features/task-detail/components/escalation-details/fixtures/agt-2975-orchestrator-follow-up.md'), 'utf8');
  await page.route('**/files/orchestrator-follow-up.md**', route =>
    route.fulfill({ status: 200, contentType: 'text/plain', body: followUp }));
  await page.setViewportSize({ width: 1440, height: 960 });
  await page.goto(`/?job=${encodeURIComponent(JOB_ID)}&watchPath=${encodeURIComponent(WATCH_PATH)}`);
  await page.addStyleTag({ content: '[data-testid="studio-overlay-root"], [role="alert"] { display: none !important; }' });
  const park = page.getByTestId('parked-blocker');
  await expect(park).toBeVisible();
  const council = page.getByTestId('escalation-council-follow-up');
  await council.locator('summary').first().click();
  await expect(page.getByTestId('structured-follow-up-item')).toHaveCount(2);
  await expect(page.getByTestId('escalation-follow-up-document').locator('app-task-reference-microcard')).toHaveCount(0);
  mkdirSync(SHOTS_DIR, { recursive: true });
  const ratios: Record<string, Record<string, number>> = {};
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await dismissAppErrorDialog(page);
    ratios[theme] = {};
    for (const id of ['parked-blocker-type', 'parked-blocker-question-missing', 'parked-blocker-reason']) {
      const { color, bg } = await sampleColours(page, `[data-testid="${id}"]`);
      ratios[theme][id] = contrastRatio(color, bg);
      expect(ratios[theme][id]).toBeGreaterThanOrEqual(4.5);
    }
    const screenshotPath = path.join(SHOTS_DIR, `agt-2975-like-${theme}--mocked.png`);
    await page.screenshot({ path: screenshotPath, fullPage: true });
    await testInfo.attach(`AGT-2975-like ${theme}`, { path: screenshotPath, contentType: 'image/png' });
  }
  writeFileSync(path.join(SHOTS_DIR, 'agt-2975-contrast.json'), JSON.stringify(ratios, null, 2));
  await page.getByTestId('escalation-follow-up-maximize').click();
  await expect(council).toHaveClass(/escalation-details__section--maximized/);
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.getByTestId('escalation-follow-up-document').scrollIntoViewIfNeeded();
    const screenshotPath = path.join(SHOTS_DIR, `agt-2975-follow-up-${theme}--mocked.png`);
    await page.screenshot({ path: screenshotPath });
    await testInfo.attach(`AGT-2975 follow-up ${theme}`, { path: screenshotPath, contentType: 'image/png' });
  }
  await page.getByTestId('escalation-follow-up-maximize').click();
});

/**
 * Mutate the real (expanded) panel in place back to the round-1 presentation:
 * always-open, unbounded height, the left severity stripe the operator hard-rule
 * now bans, and the full title with no compact essence line. Reuses the live
 * component styles, so the element shot is a faithful mock-up of the AGT-2019
 * look for the before/after comparison.
 */
async function mutateToRound1(page: Page): Promise<void> {
  await page.evaluate(() => {
    const panel = document.querySelector('[data-testid="escalation-summary"]') as HTMLElement | null;
    if (!panel) return;
    panel.style.borderLeft = '3px solid var(--severity-high)';
    panel.querySelector('.escalation__chevron')?.remove();
    panel.querySelector('.escalation__essence')?.remove();
    const title = panel.querySelector('.escalation__title');
    if (title) title.textContent = 'Escalation — operator decision needed';
    const body = panel.querySelector('[data-testid="escalation-body"]') as HTMLElement | null;
    if (body) body.style.maxHeight = 'none';
  });
}

/**
 * Stitch a before/after composite on an isolated blank page (no live app chrome
 * to bleed into the shot): the round-1 giant beside the round-2 compact collapsed
 * header. The two source shots are already rendered per theme, so we only lay the
 * PNGs out side by side on a theme-matched backdrop.
 */
async function captureComposite(
  page: Page,
  testInfo: TestInfo,
  before: ThemeShots,
  after: ThemeShots,
): Promise<void> {
  const backdrop = { dark: '#1e1e2e', light: '#eff1f5' } as const;
  const caption = { dark: '#a6adc8', light: '#5c5f77' } as const;
  for (const theme of ['dark', 'light'] as const) {
    const b64 = (buf: Buffer) => buf.toString('base64');
    await page.setContent(
      `<!doctype html><html><body style="margin:0;background:${backdrop[theme]};padding:24px;`
      + `display:flex;gap:24px;align-items:flex-start;font-family:system-ui,sans-serif">`
      + `<figure style="margin:0;display:flex;flex-direction:column;gap:8px">`
      + `<figcaption style="font:600 12px/1.4 system-ui;letter-spacing:.04em;text-transform:uppercase;color:${caption[theme]}">Before · round 1 (AGT-2019)</figcaption>`
      + `<img alt="before" style="display:block;box-shadow:0 0 0 1px rgba(128,128,128,.25)" src="data:image/png;base64,${b64(before[theme])}"></figure>`
      + `<figure style="margin:0;display:flex;flex-direction:column;gap:8px">`
      + `<figcaption style="font:600 12px/1.4 system-ui;letter-spacing:.04em;text-transform:uppercase;color:${caption[theme]}">After · round 2 (AGT-2060)</figcaption>`
      + `<img alt="after" style="display:block;box-shadow:0 0 0 1px rgba(128,128,128,.25)" src="data:image/png;base64,${b64(after[theme])}"></figure>`
      + `</body></html>`,
    );
    await page.waitForTimeout(100);
    const shot = await page.screenshot({ fullPage: true });
    const name = `before-after-${theme}--composite-mocked.png`;
    await saveShot(testInfo, name, shot);
    writeFileSync(path.join(SHOTS_DIR, name), shot);
  }
}
