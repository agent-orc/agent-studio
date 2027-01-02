import { readStudioHint } from '../helpers/studio-hint';
import { test, expect, type Page, type Route } from '@playwright/test';
import * as fs from 'fs';
import * as path from 'path';
import { dismissDevErrorDialog, setTheme } from '../helpers/theme';

/**
 * Human Review acceptance reads "Accept" in every integration state.
 * Fresh task detail supplies the integration verdict and action gate.
 *
 * UI-feedback 2026-07-09: the redundant landed-status pill that used to sit
 * beside the primary (`studio-triage-merge-status`) was removed. The task's
 * on-develop state is shown once, at the task commit (git pane landed ladder),
 * not repeated in the top-bar action cluster. These tests therefore assert the
 * primary relabel AND that the pill is no longer rendered.
 *
 * Fully mocked (no backend): the studio resolves `selectedJob().info` from the
 * `GET /api/tasks/{id}` detail endpoint, so the persisted provenance/merge fact
 * rides on `detail.info.provenance`. The live `GET /api/tasks/{id}/provenance`
 * view drives the "Released to main" upgrade. See file-source-history.spec.ts
 * for the same mock harness.
 */

const PROJECT = 'fixture';
const WATCH_PATH = 'C:/fixtures/triage-merge-status';
const JOB_ID = 'triage-merge-status-test';
const MERGE_SHA = 'ddddddd9abc1234ef5678901234567890abcdef0';
const RESULTS_DIR = process.env.JOB_RESULTS_DIR ?? '';

function json(route: Route, body: unknown): Promise<void> {
  return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) });
}

interface MergeFact { mergeCommit: string | null }

function detail(merge: MergeFact | null, hasDeliverable = true,
  integrationStatus: 'pending' | 'integrated' | 'not-applicable' = 'pending') {
  return {
    info: {
      id: JOB_ID,
      taskKey: `${WATCH_PATH}::${JOB_ID}`,
      title: 'Triage merge-status fixture',
      state: '5-human-review',
      agent: 'claude',
      cliType: 'claude',
      model: 'claude-haiku-4-5',
      watchPath: WATCH_PATH,
      projectName: PROJECT,
      folderPath: `${WATCH_PATH}/.orchestrator/jobs/5-human-review/${JOB_ID}`,
      sessionName: null,
      lastUsage: null,
      execution: null,
      order: 1,
      commit: null,
      commits: hasDeliverable ? [{
        sha: 'abc1234abc1234abc1234abc1234abc1234abc1', shortSha: 'abc1234',
        message: 'feat: task deliverable', filesChanged: 1, files: ['src/task.ts'], at: '2026-06-09T12:20:00Z',
      }] : [],
      integration: { status: integrationStatus, integrationBranch: 'develop' },
      ownerClientId: 'local-default',
      createdAt: '2026-06-09T12:00:00Z',
      sessionChain: [],
      provenance: {
        branch: `task/${JOB_ID}`,
        base: 'base0000',
        transitions: [],
        merge: merge
          ? {
              mergeCommit: merge.mergeCommit,
              workBranchHeadBefore: 'dev00000',
              workBranchHeadAfter: merge.mergeCommit,
              atUtc: '2026-06-09T12:30:00Z',
            }
          : null,
      },
    },
    promptMarkdown: '# Current prompt\n\nThe current task prompt.',
    statusMarkdown: '',
    log: [],
    promptHistory: [],
    titleHistory: [],
    reviewEvidence: [],
    summaryState: { status: 'none', startedAt: null, finishedAt: null, errorMessage: null },
  };
}

function provenanceView(landedState: 'on-branch-only' | 'merged-to-develop' | 'released-to-main', merge: MergeFact | null) {
  return {
    branch: `task/${JOB_ID}`,
    base: 'base0000',
    transitions: [],
    merge: merge
      ? { mergeCommit: merge.mergeCommit, workBranchHeadBefore: 'dev00000', workBranchHeadAfter: merge.mergeCommit, atUtc: '2026-06-09T12:30:00Z' }
      : null,
    landedState,
    ladder: {
      branch: `task/${JOB_ID}`,
      branchTip: 'tip00000',
      integrationBranch: 'develop',
      integrationHead: 'devhead0',
      mergedToIntegration: landedState !== 'on-branch-only',
      releaseBranch: 'main',
      releaseHead: 'mainhead',
      releasedToRelease: landedState === 'released-to-main',
    },
    commits: [],
  };
}

async function installBaseRoutes(page: Page): Promise<void> {
  await page.route('**/api/**', (route) => json(route, []));
  await page.route('**/hubs/v1/studio/negotiate**', (route) => json(route, {
    connectionId: 'mock-jobs-connection', connectionToken: 'mock-jobs-connection',
    negotiateVersion: 1,
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text'] }],
  }));
  await page.routeWebSocket('**/hubs/v1/studio**', (socket) => {
    socket.onMessage((message) => {
      if (String(message).includes('"protocol"')) socket.send('{}\x1e');
    });
  });
  await page.route('**/api/v1/studio/auth/status', (route) => json(route, {
    profile: 'local', bootstrapRequired: false, authenticated: true, user: null,
  }));
  await page.route('**/api/v1/management/credential-inventory', route => json(route, {
    generatedAt: '2026-06-09T12:00:00Z', items: [],
  }));
  await page.route('**/api/workspaces/*/quota/admission', route => json(route, {
    workspaceId: 'workspace',
    workspace: { projectId: null, project: null, status: 'ok', message: null,
      overrideActive: false, codingAllowed: true, hostingAllowed: true, limited: false },
    projects: [],
  }));
  await page.route('**/api/tasks/*/runs**', (route) =>
    json(route, { runs: [], runnerEvents: [], hasActiveRun: false }));
  await page.route('**/api/tasks', (route) => json(route, []));
  await page.route('**/api/v1/studio/board**', (route) => json(route, {
    backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [],
    failedPickup: [], codeNotComplete: [], autoReview: [], humanReview: [],
    escalated: [], completed: [], archive: [],
  }));
  await page.route('**/api/watch-paths**', (route) => json(route, [
    { name: PROJECT, path: WATCH_PATH, rootPath: WATCH_PATH, repositoryPath: WATCH_PATH },
  ]));
  await page.route('**/api/environment**', (route) => json(route, {
    isDev: false,
    devTools: { updateStableEnabled: false, deleteE2EJobsEnabled: false },
  }));
  await page.route('**/api/clients', (route) => json(route, []));
  await page.route('**/api/agent-rules**', (route) => json(route, []));
  await page.route('**/api/cli/usage**', (route) => json(route, { items: [] }));
  await page.route('**/api/cli/quota**', (route) => json(route, { at: '2026-06-09T00:00:00Z', snapshots: [] }));
  await page.route('**/api/usage/cockpit**', route => route.fulfill({ status: 503, body: '{}' }));
  await page.route(/\/api\/projects\/[^/]+\/workbenches(\?|$)/, (route) => json(route, { items: [] }));
  await page.route(/\/api\/tasks\/[^/]+\/pipeline(\?|$)/, (route) => json(route, null));
  await page.route(/\/api\/tasks\/[^/]+\/session-events(\?|$)/, (route) => json(route, {
    events: [], sessionChain: [], currentSessionId: null,
  }));
  await page.route(/\/api\/tasks\/[^/]+\/runs(\?|$)/, (route) => json(route, {
    runCount: 0, runs: [], promptEntries: [], runnerEvents: [],
  }));
  await page.route(/\/api\/v1\/studio\/runner\/status(\?|$)/, (route) => json(route, {
    projects: { [PROJECT]: { projectName: PROJECT, mode: 'manual', activeJobId: null, activeExecution: null, queuedJobIds: [] } },
  }));
}

/**
 * Install the detail + provenance routes for one landed-state scenario. Added
 * after the base routes so the job-specific handlers win (Playwright matches
 * the most recently registered route first).
 */
async function installJobRoutes(
  page: Page,
  opts: { detailMerge: MergeFact | null; landedState: 'on-branch-only' | 'merged-to-develop' | 'released-to-main'; viewMerge?: MergeFact | null; hasDeliverable?: boolean },
): Promise<void> {
  const idEsc = JOB_ID.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  await page.route(new RegExp(`/api/tasks/${idEsc}/runs(\\?|$)`), (route) =>
    json(route, { runs: [], runnerEvents: [], hasActiveRun: false }));
  await page.route(new RegExp(`/api/tasks/${idEsc}/provenance(\\?|$)`), (route) =>
    json(route, provenanceView(opts.landedState, opts.viewMerge ?? opts.detailMerge)));
  await page.route(new RegExp(`/api/tasks/${idEsc}(\\?|$)`), (route) => json(route,
    detail(opts.detailMerge, opts.hasDeliverable ?? true,
      opts.hasDeliverable === false ? 'not-applicable'
        : opts.landedState === 'on-branch-only' ? 'pending' : 'integrated')));
  await page.route(new RegExp(`/api/v1/projects/[^/]+/tasks/${idEsc}(\\?|$)`), (route) => json(route,
    detail(opts.detailMerge, opts.hasDeliverable ?? true,
      opts.hasDeliverable === false ? 'not-applicable'
        : opts.landedState === 'on-branch-only' ? 'pending' : 'integrated')));
}

async function saveEvidence(page: Page, fileName: string): Promise<void> {
  if (!RESULTS_DIR) return;
  fs.mkdirSync(RESULTS_DIR, { recursive: true });
  await page.getByTestId('studio-triage-panel').screenshot({ path: path.join(RESULTS_DIR, fileName) });
}

async function openJob(page: Page): Promise<void> {
  await page.goto(`/?job=${encodeURIComponent(JOB_ID)}&watchPath=${encodeURIComponent(WATCH_PATH)}`,
    { waitUntil: 'domcontentloaded' });
  await expect(page.getByTestId('studio-triage-panel')).toBeVisible({ timeout: 10_000 });
}

test.describe('Human Review acceptance primary is landed-state aware', () => {
  test.use({ serviceWorkers: 'block' });
  test('isolating batch disables failure continuation with its reason in both themes and at 390 px', async ({ page }) => {
    await installBaseRoutes(page);
    await installJobRoutes(page, { detailMerge: null, landedState: 'on-branch-only' });
    await page.route('**/api/usage/cockpit**', (route) => route.fulfill({ status: 503, body: '{}' }));
    const reason = `${JOB_ID} is a member of batch flight flight-1, which is isolating a red result. Continue, steer and requeue wait until isolation ends; eject the member to act on it now.`;
    await page.route(new RegExp(`/api/tasks/${JOB_ID}/failure/continue(\\?|$)`), (route) =>
      json(route, { available: false, reason, isolationActive: true }));
    const current = detail(null);
    const info = {
      ...current.info,
      integration: {
        ...current.info.integration, deliveryRef: 'task/fixture', detail: 'Delivery pending.',
        failure: { code: 'delivery-pending', label: 'Delivery pending', reason: 'Delivery pending.' },
      },
    };
    await page.route(`**/api/tasks/${JOB_ID}/core**`, route => json(route, {
      ...info, state: 'ready', lane: info.state, projectId: PROJECT, kind: 'task', taskType: 'chore',
      mode: 'coding', order: 1, released: false, coreVersion: '1', runtimeVersion: '1',
      pins: { modelExplicit: false, thinkingLevelExplicit: false, allowWebAccess: false, noBranchExpected: false },
      actions: { canEdit: true, canMove: true, canDelete: true, canContinue: true },
      blocking: { dependencyBlocked: false, dependencyState: 'ready', dependencies: [], dependsOn: [], blockedBy: [] },
      runtime: { location: 'none', leaseState: 'none' },
      statusSummary: { state: 'missing', originalBytes: 0 },
      prompt: { state: 'ready', text: current.promptMarkdown, originalBytes: current.promptMarkdown.length },
      timeline: { state: 'missing', events: [], originalBytes: 0 },
    }));
    await page.route(`**/api/tasks/${JOB_ID}/details/**`, route => {
      const url = new URL(route.request().url());
      const resource = url.pathname.split('/').pop();
      const resources: Record<string, unknown> = {
        overview: info,
        documents: { name: url.searchParams.get('name'), markdown: '', summaryState: null },
        review: { reviewProjection: null, evidence: [] },
        skills: { receipts: [], unreadable: [] },
        git: { integration: info.integration, commits: info.commits, provenance: info.provenance },
      };
      const data = resources[resource ?? ''] ?? {};
      return json(route, { id: JOB_ID, taskKey: info.taskKey, projectId: PROJECT, attemptId: null,
        resource, coreVersion: '1', version: '1', state: 'ready', data, reason: null });
    });
    await page.route(new RegExp(`/api/(?:v1/projects/[^/]+/)?tasks/${JOB_ID}(\\?|$)`), route =>
      json(route, { ...current, info }));
    await openJob(page);
    const action = page.getByTestId('dead-end-continue');
    await expect(action).toBeVisible();
    await expect(action).toBeDisabled();
    expect(await readStudioHint(action)).toBe(reason);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await dismissDevErrorDialog(page);
      if (RESULTS_DIR) await page.getByTestId('integration-dead-end').screenshot({ path: path.join(RESULTS_DIR, `failure-continuation-isolation-${theme}.png`) });
    }
    await page.setViewportSize({ width: 390, height: 844 });
    await expect(action).toBeDisabled();
    if (RESULTS_DIR) await page.screenshot({ path: path.join(RESULTS_DIR, 'failure-continuation-isolation-390px.png'), fullPage: true });
  });
  test('shows brief and concept-fit grounds before acceptance in both themes', async ({ page }) => {
    await installBaseRoutes(page);
    await installJobRoutes(page, { detailMerge: null, landedState: 'on-branch-only', hasDeliverable: false });
    await page.route('**/api/usage/cockpit**', (route) => route.fulfill({ status: 503, body: '{}' }));
    await page.route(new RegExp(`/api/tasks/${JOB_ID}/delivery-claim(\\?|$)`), (route) => json(route, {
      taskKey: JOB_ID, jobId: JOB_ID, lane: '5-human-review', deliveryRef: null,
      integrationBranch: 'develop', releaseBranch: 'main', containmentStatus: 'not-applicable',
      integrated: false, released: null, integratedSha: null, mergeCommit: null,
      mergeSubject: null, mergedAtUtc: null, hasIntegrationRecord: false,
      class: 'deliverable-without-code', findings: [], completionClaim: null, commits: [], detail: null,
      contentReview: {
        mode: 'concept', currentBriefVersion: 'bbbbbbbbbbbbbbbb',
        deliveryBriefVersion: 'aaaaaaaaaaaaaaaa', reviewBriefVersion: 'aaaaaaaaaaaaaaaa',
        requiredAspect: 'concept-fit', contentStatus: 'block',
        contentSummary: 'The Dossier contradicts the selected direction.',
        evidenceChecked: 'Brief: keep the current workflow.',
        missing: 'Dossier: replace the workflow.',
        ranAspects: ['build-tests', 'lint', 'concept-fit'],
        skippedAspects: ['documentation-impact'],
      },
    }));
    await openJob(page);
    const grounds = page.getByTestId('completion-content-review');
    await expect(grounds).toContainText('Delivery brief aaaaaaaaaaaa');
    await expect(grounds).toContainText('Current brief bbbbbbbbbbbb');
    await expect(grounds).toContainText('Contradiction or gap');
    await expect(grounds).toContainText('Skipped: documentation-impact');
    for (const theme of ['dark', 'light'] as const) {
      await setTheme(page, theme);
      await dismissDevErrorDialog(page);
      if (RESULTS_DIR) {
        fs.mkdirSync(RESULTS_DIR, { recursive: true });
        await grounds.screenshot({ path: path.join(RESULTS_DIR, `completion-content-${theme}.png`) });
      }
    }
  });
  test('changed brief offers refusal, content review, difference and written acceptance in both themes and narrow view', async ({ page }) => {
    await installBaseRoutes(page);
    await installJobRoutes(page, { detailMerge: { mergeCommit: MERGE_SHA }, landedState: 'merged-to-develop' });
    await page.route('**/api/usage/cockpit**', (route) => route.fulfill({ status: 503, body: '{}' }));
    await page.route(new RegExp(`/api/tasks/${JOB_ID}/delivery-claim(\\?|$)`), route => json(route, {
      taskKey: JOB_ID, jobId: JOB_ID, lane: '5-human-review', deliveryRef: `task/${JOB_ID}`,
      integrationBranch: 'develop', releaseBranch: 'main', containmentStatus: 'integrated',
      integrated: true, released: false, integratedSha: MERGE_SHA, mergeCommit: MERGE_SHA,
      hasIntegrationRecord: true, class: 'integrated-delivery', findings: [], completionClaim: null,
      commits: [], detail: null,
      contentReview: {
        mode: 'coding', currentBriefVersion: 'brief-v2', deliveryBriefVersion: 'brief-v1',
        reviewBriefVersion: 'brief-v1', requiredAspect: 'requirement-fit', contentStatus: 'pass',
        ranAspects: ['requirement-fit'], skippedAspects: [],
      },
    }));
    await page.route(new RegExp(`/api/v1/projects/[^/]+/tasks/${JOB_ID}/brief-difference(\\?|$)`), route => json(route, {
      fromVersion: 'brief-v1', toVersion: 'brief-v2', before: 'Old owner direction', after: 'New owner direction',
    }));
    let reviewRequests = 0;
    await page.route(new RegExp(`/api/v1/projects/[^/]+/tasks/${JOB_ID}/content-review(\\?|$)`), route => {
      reviewRequests++;
      return json(route, { reviewAttemptId: 'review-v2', briefVersion: 'brief-v2' });
    });
    let override: Record<string, unknown> | null = null;
    await page.route(new RegExp(`/api/v1/projects/[^/]+/tasks/${JOB_ID}/move(\\?|$)`), route => {
      const body = route.request().postDataJSON() as Record<string, unknown>;
      if (body.operatorOverride) {
        override = body;
        return json(route, { status: 'success' });
      }
      return route.fulfill({ status: 409, contentType: 'application/json', body: JSON.stringify({
        code: 'completion-content-gap',
        error: 'Completion refused: delivered against brief v1, current v2; content verdict was for brief v1, current v2.',
      }) });
    });
    await openJob(page);
    const gap = page.getByTestId('stale-brief-acceptance');
    await expect(gap).toContainText('Acceptance is blocked');
    await expect(gap).toContainText('brief-v1');
    await expect(gap).toContainText('brief-v2');
    await page.getByTestId('brief-difference-link').click();
    await expect(page.getByTestId('brief-difference')).toContainText('Old owner direction');
    await expect(page.getByTestId('brief-difference')).toContainText('New owner direction');

    let expectedReviews = 0;
    for (const [theme, width] of [['light', 1280], ['dark', 1280], ['light', 390], ['dark', 390]] as const) {
      if (expectedReviews > 0) await openJob(page);
      await page.setViewportSize({ width, height: 850 });
      await setTheme(page, theme);
      await dismissDevErrorDialog(page);
      if (RESULTS_DIR) {
        fs.mkdirSync(RESULTS_DIR, { recursive: true });
        await gap.screenshot({ path: path.join(RESULTS_DIR, `brief-gap-${theme}-${width}.png`) });
      }
      await page.locator('[data-testid="studio-triage-action-mark-done"]:visible, [data-testid="studio-mobile-triage-action-mark-done"]:visible').click();
      const refusalBanner = page.getByTestId('task-move-refusal');
      await expect(refusalBanner).toContainText('Acceptance refused: delivered against brief v1, current v2');
      await expect(refusalBanner.getByTestId('task-move-refusal-override')).toBeVisible();
      await expect(refusalBanner.getByTestId('task-move-refusal-review')).toBeVisible();
      // A refused optimistic move reopens detail through the core-first API.
      // This fixture supplies the full-detail route, so reopen the same card.
      await openJob(page);
      await expect(gap).toBeVisible();
      if (RESULTS_DIR) await gap.screenshot({ path: path.join(RESULTS_DIR, `brief-refused-${theme}-${width}.png`) });
      await page.getByTestId('review-current-brief').click();
      expectedReviews++;
      await expect.poll(() => reviewRequests).toBe(expectedReviews);
      if (RESULTS_DIR) await gap.screenshot({ path: path.join(RESULTS_DIR, `brief-rereview-${theme}-${width}.png`) });
      await page.getByTestId('accept-with-reason-open').click();
      await page.getByTestId('accept-with-reason-input').fill('short');
      await expect(page.getByTestId('accept-with-reason-submit')).toBeDisabled();
      await page.getByTestId('accept-with-reason-input').fill('I compared the changed requirement and accept this delivery.');
      if (RESULTS_DIR) await gap.screenshot({ path: path.join(RESULTS_DIR, `brief-override-${theme}-${width}.png`) });
      override = null;
      await page.getByTestId('accept-with-reason-submit').click();
      await expect.poll(() => override).not.toBeNull();
      expect(override?.['operatorOverride']).toBe(true);
      expect(override?.['reason']).toBe('I compared the changed requirement and accept this delivery.');
    }
  });
  // F12 (the playthrough, DEMO-18): no delivery branch, no content verdict and
  // no recorded delivery brief. The toolbar, the acceptance next steps and the
  // board note lead with the readiness answer; the other gaps are listed under it.
  test('unrecorded brief and ranked reasons: one primary reason with its next step in both themes', async ({ page }) => {
    await installBaseRoutes(page);
    await installJobRoutes(page, { detailMerge: null, landedState: 'on-branch-only' });
    await page.route('**/api/usage/cockpit**', (route) => route.fulfill({ status: 503, body: '{}' }));
    await page.route(new RegExp(`/api/v1/projects/[^/]+/tasks/${JOB_ID}(\\?|$)`), (route) => {
      const current = detail(null);
      return json(route, { ...current, info: {
        ...current.info,
        integration: { status: 'no-branch', integrationBranch: 'develop', deliveryRef: null, sha: null, detail: null },
      } });
    });
    await page.route(new RegExp(`/api/tasks/${JOB_ID}/delivery-claim(\\?|$)`), route => json(route, {
      taskKey: JOB_ID, jobId: JOB_ID, lane: '5-human-review', deliveryRef: null,
      integrationBranch: 'develop', releaseBranch: 'main', containmentStatus: 'pending',
      integrated: false, released: null, integratedSha: null, mergeCommit: null,
      hasIntegrationRecord: false, class: 'integrated-delivery', findings: [], completionClaim: null,
      commits: [], detail: null,
      contentReview: {
        mode: 'coding', currentBriefVersion: 'cccccccccccccccc', deliveryBriefVersion: null,
        reviewBriefVersion: null, requiredAspect: 'requirement-fit', contentStatus: null,
        ranAspects: ['build-tests'], skippedAspects: [],
      },
    }));
    const reason = 'The current run has no requirement-fit verdict: Only build-tests ran.';
    await page.route('**/api/tasks/acceptance-readiness', route => json(route, {
      checkedAtUtc: '2026-11-16T08:00:00Z', counts: {},
      items: [{
        jobId: JOB_ID, taskKey: `${WATCH_PATH}::${JOB_ID}`, key: null, projectName: PROJECT, title: 'Fixture',
        readiness: 'no-content-verdict', headline: 'No content verdict', reason, stage: 'content',
        refusal: 'Completion refused: delivery brief version is missing; no content verdict (requirement-fit).',
        aspect: 'requirement-fit', contentStatus: null, concern: null, missing: null,
        latestResultRef: null, round: null,
      }],
    }));
    await openJob(page);

    const primary = page.getByTestId('acceptance-next-steps');
    await expect(primary).toHaveAttribute('data-readiness', 'no-content-verdict');
    await expect(primary).toContainText('No content verdict');
    await expect(primary).toContainText(reason);
    await expect(page.getByTestId('acceptance-primary-next-step'))
      .toContainText('Run the requirement-fit review for the current run.');
    await expect(page.getByTestId('acceptance-secondary-gaps')).toContainText('No delivery branch or commit was found for this card.');
    await expect(page.getByTestId('acceptance-secondary-gaps')).toContainText('No brief version was recorded for this delivery or its content verdict.');
    await expect(page.getByTestId('stale-brief-acceptance')).toHaveCount(0);
    await expect(page.getByTestId('delivery-claim-panel')).not.toContainText('changed brief');
    await expect(page.getByTestId('studio-triage-panel').getByTestId('acceptance-refusal-reason')).toContainText(reason);
    for (const theme of ['dark', 'light'] as const) {
      await setTheme(page, theme);
      await dismissDevErrorDialog(page);
      if (RESULTS_DIR) {
        fs.mkdirSync(RESULTS_DIR, { recursive: true });
        await page.screenshot({ path: path.join(RESULTS_DIR, `f12-ranked-reasons-${theme}-1280.png`) });
        await page.getByTestId('delivery-claim-panel').screenshot({ path: path.join(RESULTS_DIR, `f12-grounds-${theme}.png`) });
      }
    }
  });
  test('batch gate refusal offers a round without an override in both themes', async ({ page }) => {
    await installBaseRoutes(page);
    await installJobRoutes(page, { detailMerge: { mergeCommit: MERGE_SHA }, landedState: 'merged-to-develop' });
    await page.route('**/api/tasks/acceptance-readiness', route => json(route, {
      checkedAtUtc: '2026-11-16T08:00:00Z', counts: {},
      items: [{
        jobId: JOB_ID, taskKey: `${WATCH_PATH}::${JOB_ID}`, key: null, projectName: PROJECT, title: 'Fixture',
        readiness: 'integrated-unverified', headline: 'Integrated, not verified',
        reason: 'The batch gate holds no passing evidence for this delivery.', stage: 'batch-gate',
        refusal: 'batch-gate-evidence-missing', overrideAllowed: false,
        aspect: 'requirement-fit', contentStatus: 'pass', concern: null, missing: null,
        latestResultRef: null, round: { prompt: 'Close the acceptance gap on this card.', baseRef: null },
      }],
    }));
    await openJob(page);
    await expect(page.getByTestId('acceptance-next-steps-send-round')).toBeVisible();
    await expect(page.getByTestId('accept-with-reason-open')).toHaveCount(0);
    await expect(page.getByTestId('acceptance-primary-next-step'))
      .toContainText('Send a round to close the batch gate evidence gap');
    await expect(page.getByTestId('acceptance-primary-next-step')).not.toContainText('override');
    await expect(page.getByTestId('acceptance-refusal-action')).toHaveText('Send a round…');
    for (const value of ['dark', 'light'] as const) {
      await setTheme(page, value);
      await dismissDevErrorDialog(page);
      if (RESULTS_DIR) {
        fs.mkdirSync(RESULTS_DIR, { recursive: true });
        await page.screenshot({ path: path.join(RESULTS_DIR, `batch-gate-acceptance-${value}.png`) });
      }
    }
  });
  // AGT-3076: the rebuilt attempt authority store lost this integrated card's
  // run attempt. The delivery panel says why acceptance needs an override
  // before the operator tries to accept.
  test('lost run attempt: says acceptance needs an operator override in both themes', async ({ page }) => {
    await installBaseRoutes(page);
    await installJobRoutes(page, { detailMerge: { mergeCommit: MERGE_SHA }, landedState: 'merged-to-develop' });
    await page.route('**/api/usage/cockpit**', (route) => route.fulfill({ status: 503, body: '{}' }));
    const base = detail({ mergeCommit: MERGE_SHA }, true, 'integrated');
    await page.route(new RegExp(`/api/v1/projects/[^/]+/tasks/${JOB_ID}(\\?|$)`), (route) => json(route, {
      ...base,
      info: {
        ...base.info,
        acceptanceAttemptGap: {
          authorityEpoch: 2,
          subjectRunAttemptId: 'run-agt-3042',
          resultSha: MERGE_SHA,
          reason: "Acceptance refused: no run attempt in the current authority epoch (2) for 'AGT-3042'. "
            + "The review subject names run attempt 'run-agt-3042', which the attempt authority store no longer holds. "
            + 'Accept with an operator override and a written reason to record the acceptance against the delivery evidence.',
        },
      },
    }));
    await page.route(new RegExp(`/api/tasks/${JOB_ID}/delivery-claim(\\?|$)`), (route) => json(route, {
      taskKey: JOB_ID, jobId: JOB_ID, lane: '5-human-review', deliveryRef: 'runner/agent-runner-01/AGT-3042',
      integrationBranch: 'develop', releaseBranch: 'main', containmentStatus: 'integrated',
      integrated: true, released: false, integratedSha: MERGE_SHA, mergeCommit: MERGE_SHA,
      mergeSubject: 'merge(AGT-3042): integrate reviewed delivery', mergedAtUtc: '2026-10-10T12:00:00Z',
      hasIntegrationRecord: true, class: 'integrated-delivery', findings: [], completionClaim: null,
      commits: [], detail: null,
    }));
    await openJob(page);

    const notice = page.getByTestId('acceptance-attempt-gap');
    await expect(notice).toContainText('Acceptance needs an operator override');
    await expect(page.getByTestId('acceptance-attempt-gap-epoch')).toHaveText('2');
    await expect(page.getByTestId('acceptance-attempt-gap-reason'))
      .toContainText('no run attempt in the current authority epoch (2)');
    await expect(notice).toContainText('run-agt-3042');
    for (const theme of ['dark', 'light'] as const) {
      await setTheme(page, theme);
      await dismissDevErrorDialog(page);
      if (RESULTS_DIR) {
        fs.mkdirSync(RESULTS_DIR, { recursive: true });
        await page.getByTestId('delivery-claim-panel').screenshot({
          path: path.join(RESULTS_DIR, `acceptance-attempt-gap-${theme}.png`),
        });
      }
    }
  });

  test('not landed: waits for integration and shows no status pill', async ({ page }) => {
    await installBaseRoutes(page);
    await installJobRoutes(page, { detailMerge: null, landedState: 'on-branch-only' });
    await openJob(page);

    const primary = page.getByTestId('studio-triage-action-mark-done');
    await expect(primary).toBeVisible();
    await expect(primary).toHaveText(/Await integration/);
    await expect(primary).toBeDisabled();
    await primary.hover();
    await expect(page.getByTestId('cac-tooltip')).toContainText('Waiting for the delivery to reach develop.');
    await expect(page.getByTestId('studio-triage-merge-status')).toHaveCount(0);
    await saveEvidence(page, 'merge-action-with-deliverable--mocked.png');
  });

  test('no task diff: offers Accept instead of Merge into Develop', async ({ page }) => {
    await installBaseRoutes(page);
    await installJobRoutes(page, { detailMerge: null, landedState: 'on-branch-only', hasDeliverable: false });
    await openJob(page);

    const primary = page.getByTestId('studio-triage-action-mark-done');
    await expect(primary).toContainText('Accept');
    await expect(primary).not.toContainText('Merge');
    await saveEvidence(page, 'accept-action-without-deliverable--mocked.png');
  });

  test('merged to develop: relabels the primary to "Accept" without a redundant pill', async ({ page }) => {
    await installBaseRoutes(page);
    await installJobRoutes(page, { detailMerge: { mergeCommit: MERGE_SHA }, landedState: 'merged-to-develop' });
    await openJob(page);

    const primary = page.getByTestId('studio-triage-action-mark-done');
    await expect(primary).toBeVisible();
    await expect(primary).toHaveText(/Accept/);

    // The former "Merged to develop" pill is gone; the on-develop state lives
    // once at the task commit (git pane landed ladder), not in this cluster.
    await expect(page.getByTestId('studio-triage-merge-status')).toHaveCount(0);
    await saveEvidence(page, 'accept-action-already-merged--mocked.png');
  });

  test('released to main: still relabels the primary to "Accept" without a pill', async ({ page }) => {
    await installBaseRoutes(page);
    await installJobRoutes(page, { detailMerge: { mergeCommit: MERGE_SHA }, landedState: 'released-to-main' });
    await openJob(page);

    await expect(page.getByTestId('studio-triage-action-mark-done')).toHaveText(/Accept/);
    await expect(page.getByTestId('studio-triage-merge-status')).toHaveCount(0);
  });

  test('landed-state evidence — merged vs not-landed primary', async ({ page }) => {
    await installBaseRoutes(page);
    await installJobRoutes(page, { detailMerge: { mergeCommit: MERGE_SHA }, landedState: 'merged-to-develop' });
    await openJob(page);
    await expect(page.getByTestId('studio-triage-action-mark-done')).toHaveText(/Accept/);
    await test.info().attach('human-review-merged--mocked', {
      body: await page.getByTestId('studio-triage-panel').screenshot(),
      contentType: 'image/png',
    });
  });

  // AGT-2006 held the primary while commit provenance loaded, so a guessed
  // "Merge into Develop" could not flip to "Accept". The label now comes from
  // the task's integration field, and a hidden git pane defers provenance;
  // waiting for that deferred request left the primary on "Checking git
  // status" forever (AGT-3625). The hold applies only to an in-flight request
  // (GitPaneService unit test).
  test('does not wait for provenance that the hidden git pane never requests', async ({ page }) => {
    await installBaseRoutes(page);

    let provenanceRequests = 0;
    const idEsc = JOB_ID.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
    await page.route(new RegExp(`/api/tasks/${idEsc}/provenance(\\?|$)`), async (route) => {
      provenanceRequests++;
      await json(route, provenanceView('merged-to-develop', { mergeCommit: MERGE_SHA }));
    });
    await page.route(new RegExp(`/api/v1/projects/[^/]+/tasks/${idEsc}(\\?|$)`), (route) => json(route, detail(null, true, 'integrated')));
    await page.route(new RegExp(`/api/tasks/${idEsc}(\\?|$)`), (route) => json(route, detail(null, true, 'integrated')));

    await openJob(page);

    const primary = page.getByTestId('studio-triage-action-mark-done');
    await expect(primary).toHaveText(/Accept/);
    await expect(primary).toBeEnabled();
    await expect(primary).not.toHaveAttribute('data-git-loading', 'true');
    expect(provenanceRequests).toBe(0);
    await saveEvidence(page, 'git-pane-hidden-accept--mocked.png');
  });
});
