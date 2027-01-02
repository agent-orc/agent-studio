import { expect, test } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { openPane } from '../helpers/task-panes';
import { setTheme } from '../helpers/theme';

const ID = 'card-steward-fixture';
const WATCH_PATH = '/tmp/card-steward-project';
const PROJECT = 'Steward fixture';
const REASON = 'This requirement applies to every project.';
const finding = {
  item: 'Card steward',
  quote: 'Hard-code the test build in the review planner.',
  reason: 'Project decisions belong in project data.',
  proposal: 'Move the build requirement to the project rules.',
  sources: ['N-12', '.agent-studio/prompt-rules/review.md'],
  teamMemberInstanceId: 'prs_fixture',
};

test('the owner can read a sourced objection and disagree with a reason', async ({ page }) => {
  let released = false;
  await page.route('**/api/**', route => {
    const pathname = decodeURIComponent(new URL(route.request().url()).pathname);
    const briefCheck = released
      ? { status: 'released', actorAction: 'disagree', actorReason: REASON, findings: [finding] }
      : { status: 'findings', findings: [finding] };
    const info = {
      id: ID, taskKey: `${WATCH_PATH}::${ID}`, key: 'AGT-9001', displayKey: 'AGT-9001',
      title: 'Build the project dependency tests',
      state: released ? '2-ready' : '1-preparation', watchPath: WATCH_PATH,
      projectName: PROJECT, agent: 'codex', order: 1, commits: [], briefCheck,
    };
    if (pathname === '/api/v1/studio/auth/status') {
      return route.fulfill({ json: { profile: 'local', bootstrapRequired: false, authenticated: true,
        user: { id: 'owner', username: 'owner', role: 'owner', projects: [] } } });
    }
    if (pathname === '/api/watch-paths') {
      return route.fulfill({ json: [{ name: PROJECT, path: WATCH_PATH, rootPath: WATCH_PATH }] });
    }
    if (pathname === '/api/v1/studio/board') {
      return route.fulfill({ json: { backlog: [], preparation: released ? [] : [info], ready: released ? [info] : [],
        orchestratorPrep: [], progress: [], failedPickup: [], codeNotComplete: [], review: [],
        autoReview: [], humanReview: [], escalated: [], completed: [], archive: [] } });
    }
    if (pathname === `/api/tasks/${ID}/brief-check/disagree`) {
      expect(route.request().postDataJSON()).toEqual({ reason: REASON });
      released = true;
      return route.fulfill({ json: { briefCheck: { ...briefCheck, status: 'released', actorAction: 'disagree', actorReason: REASON } } });
    }
    if (pathname.endsWith(`/tasks/${ID}`)) {
      return route.fulfill({ json: { info, promptMarkdown: finding.quote, statusMarkdown: null,
        log: [], promptHistory: [], titleHistory: [], contextUsage: null, reviewEvidence: [], summaryState: null } });
    }
    if (pathname.endsWith(`/tasks/${ID}/runs`)) return route.fulfill({ json: { runs: [] } });
    if (pathname.endsWith(`/tasks/${ID}/session-events`)) return route.fulfill({ json: { events: [], sessionChain: [] } });
    if (pathname.endsWith(`/tasks/${ID}/pipeline`)) {
      return route.fulfill({ json: {
        pipeline: { id: 'fixture', displayName: 'Fixture', version: 1, pre: [], core: [], post: [], allSteps: [] },
        execution: null, cost: { steps: [], totalTokens: 0, totalCostUsd: 0 }, config: {},
      } });
    }
    if (pathname.endsWith(`/tasks/${ID}/plan`)) {
      return route.fulfill({ json: { hasPlan: false, items: [], unassignedSubActions: [] } });
    }
    if (pathname.endsWith(`/tasks/${ID}/agent-work-summary`)) {
      return route.fulfill({ json: { calls: 0, toolCalls: 0, toolCounts: [], recovered: false } });
    }
    if (pathname === '/api/usage/cockpit') return route.fulfill({ json: { workspaceId: null, clis: [], cost: null } });
    if (pathname.endsWith('/workbenches')) return route.fulfill({ json: { items: [] } });
    if (pathname === '/api/tasks/archive') return route.fulfill({ json: { items: [], total: 0 } });
    if (pathname === '/api/v1/studio/runner/status') return route.fulfill({ json: { projects: {} } });
    if (pathname === '/api/environment') return route.fulfill({ json: { isDev: false, devTools: {} } });
    return route.fulfill({ json: [] });
  });

  await page.setViewportSize({ width: 1440, height: 1000 });
  await page.goto(`/?job=${ID}&watchPath=${encodeURIComponent(WATCH_PATH)}`);
  await openPane(page, 'brief');
  const panel = page.getByTestId('brief-check-panel');
  const disagree = panel.getByRole('button', { name: 'Disagree and release' });
  await expect(panel).toContainText(finding.reason);
  await expect(page.getByTestId('error-dialog-overlay')).toHaveCount(0);
  await expect(panel).toContainText('N-12');
  await expect(panel).toContainText(finding.sources[1]);
  await expect(disagree).toBeDisabled();

  const evidence = process.env.JOB_RESULTS_DIR ?? resolve('test-results');
  mkdirSync(evidence, { recursive: true });
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await panel.screenshot({ path: join(evidence, `card-steward-${theme}.png`) });
  }

  await panel.getByRole('textbox', { name: 'Reason' }).fill(REASON);
  await disagree.click();
  await expect(page.getByTestId('brief-head')).toContainText('Disagreement recorded');
  await expect(panel).toContainText(REASON);
  await expect(disagree).toHaveCount(0);
});
