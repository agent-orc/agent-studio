import { expect, test, type Page } from '@playwright/test';
import { mkdir } from 'node:fs/promises';
import { join } from 'node:path';
import { api } from '../helpers/api';
import { createJob, getJob } from '../helpers/jobs';
import { setTheme } from '../helpers/theme';

const startedAt = '2026-12-14T12:00:00Z';
const completedAt = '2026-12-14T12:04:42Z';
const brief = '## Summary\n\nRecord the delivery verdict in the task detail.\n\n## Acceptance criteria\n\n- [x] Keep the review receipt with the task.\n- [ ] Send a follow-up to confirm the final check.';

test.use({ viewport: { width: 1440, height: 900 }, reducedMotion: 'reduce' });

async function installEvidence(page: Page, id: string): Promise<void> {
  const definitions = [
    { id: 'pre-brief-check', label: 'Brief check', kind: 'module' },
    { id: 'pre-prompt-enrichment', label: 'Prompt enrichment', kind: 'module' },
    { id: 'core-agent-run', label: 'Agent execution', kind: 'core' },
    { id: 'post-semantic-review', label: 'Review evidence', kind: 'aspect' },
    { id: 'post-delivery', label: 'Delivery check', kind: 'tool' },
  ].map(step => ({ ...step, displayName: step.label, runMode: 'sequential', dependsOn: [], idempotent: false, stub: false }));
  const steps = definitions.map((step, index) => ({
    stepId: step.id, kind: step.kind, status: 'passed', startedAt, completedAt,
    durationMs: [1800, 6200, 246000, 18000, 10000][index],
  }));
  await page.route(url => url.pathname.endsWith(`/tasks/${id}/pipeline`), route => route.fulfill({ json: {
    pipeline: {
      id: 'standard-task-pipeline', displayName: 'Standard', version: 1,
      pre: definitions.filter(step => step.kind === 'module'),
      core: definitions.filter(step => step.kind === 'core'),
      post: definitions.filter(step => step.kind === 'aspect' || step.kind === 'tool'), allSteps: definitions,
    },
    execution: { pipelineId: 'standard-task-pipeline', pipelineVersion: 1, jobId: id, startedAt, completedAt, attempt: 2, steps },
    cost: { steps: [], totalTokens: 0, totalCostUsd: 0, anyModelUnknown: false }, config: {},
  } }));
  await page.route(url => url.pathname.endsWith(`/tasks/${id}/files/enrichment-report.json`), route => route.fulfill({ json: {
    ruleBlocks: [
      { id: 'angular-components', version: 'v1', sourcePath: 'docs/quality/angular-components.md', decision: 'included' },
      { id: 'not-selected', version: 'v2', sourcePath: 'other.md', decision: 'skipped' },
    ],
  } }));
  await page.route(url => url.pathname.endsWith(`/tasks/${id}/output`), route => route.fulfill({ json: [
    { stream: 'user', text: 'Keep the delivery checks on the card.', timestamp: startedAt },
    { stream: 'stdout', text: 'The review receipt is recorded. The follow-up can confirm the final check.', timestamp: completedAt },
  ] }));
  const receipt = {
    id: 'receipt-1', source: 'task-check', severity: 'info', title: 'Delivery review recorded',
    body: 'The verification receipt is linked from the task detail.', createdAt: completedAt,
    runIndex: 2, artifacts: [], fileRefs: [], acknowledged: false, followupJobId: null,
  };
  const tokenSummary = { totalTokens: 180000, estimatedApiCostUsd: 1.24, calls: 5 };
  await page.route(url => /^\/api\/v1\/projects\//.test(url.pathname)
    && url.pathname.endsWith(`/tasks/${id}`), async route => {
    const response = await route.fetch();
    const task = await response.json();
    await route.fulfill({ response, json: {
      ...task, info: { ...task.info, tokenSummary }, reviewEvidence: [receipt],
    } });
  });
  await page.route(url => url.pathname.endsWith(`/tasks/${id}/details/review`), async route => {
    const response = await route.fetch();
    const resource = await response.json();
    await route.fulfill({ response, json: {
      ...resource, state: 'ready', data: { ...resource.data, evidence: [receipt] },
    } });
  });
  await page.route(url => url.pathname.endsWith(`/tasks/${id}/details/usage`), async route => {
    const response = await route.fetch();
    const resource = await response.json();
    await route.fulfill({ response, json: {
      ...resource, state: 'ready', data: { ...resource.data, tokenSummary },
    } });
  });
}

test('the task page renders the brief, evidence and operations together and sends a follow-up', async ({ page }, testInfo) => {
  const [{ path: watchPath }] = await api<{ path: string }[]>('/api/watch-paths');
  const { id } = await createJob({
    title: 'Verify the task delivery record',
    watchPath, cliType: 'codex', agent: 'codex', model: 'gpt-5.5',
    promptMarkdown: brief, targetState: '1-preparation',
  });
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  try {
    await installEvidence(page, id);
    const requests: unknown[] = [];
    await page.route(url => url.pathname.endsWith(`/tasks/${id}/continue`), route => {
      requests.push(route.request().postDataJSON());
      return route.fulfill({ status: 202, json: { status: 'queued', queued: { reason: 'project-busy', position: 1 } } });
    });
    const { key } = await getJob(id, watchPath) as { key?: string };
    expect(key).toBeTruthy();
    const detailUrl = `/#/tasks/${key}`;
    await page.goto(detailUrl);
    const detail = page.getByTestId('detail-panes');
    await expect(detail.getByRole('heading', { name: 'Brief & acceptance criteria' })).toBeVisible();
    await expect(detail.getByRole('heading', { name: 'Review evidence & visual proof' })).toBeVisible();
    await expect(detail.getByRole('heading', { name: 'Git commits, diffs & delivery gates' })).toBeVisible();
    await expect(detail.getByRole('heading', { name: 'Live protocol & steer' })).toBeVisible();
    await expect(detail.getByRole('heading', { name: 'Pipeline & cost' })).toBeVisible();
    await expect(detail.getByRole('heading', { name: 'Version pins & dependencies' })).toBeVisible();
    await expect(page.getByRole('tablist', { name: 'Task panes' })).toHaveCount(0);
    await expect(detail.getByText('Keep the review receipt with the task.')).toBeVisible();
    await expect(detail.getByText('Delivery review recorded')).toBeVisible();
    const pins = detail.getByRole('list', { name: 'Recorded instruction versions' });
    await expect(pins.getByText('angular-components', { exact: true })).toBeVisible();
    await expect(pins.getByText('v1', { exact: true })).toBeVisible();
    await expect(pins.getByText('not-selected')).toHaveCount(0);
    await expect(page.getByTestId('task-summary-tile-pipeline')).toContainText('5/5 passed · 4m 42s');
    await expect(page.getByTestId('task-header-duration')).toHaveText('Run 4m 42s');
    await expect(page.getByTestId('task-header-usage')).toContainText('$1.24');
    const edit = detail.getByRole('button', { name: 'Edit prompt.md' });
    await expect(edit).toBeEnabled();

    const feed = detail.locator('[data-task-section="runs"]');
    const compose = feed.getByRole('textbox', { name: 'Message this task' });
    const send = feed.getByRole('button', { name: 'Send', exact: true });
    await expect(compose).toBeInViewport();
    await expect(send).toBeDisabled();
    await expect(feed.getByText('The follow-up can confirm the final check.', { exact: false })).toBeVisible();

    await page.evaluate(() => document.fonts.ready);
    const output = process.env.JOB_RESULTS_DIR ?? testInfo.outputDir;
    await mkdir(output, { recursive: true });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.screenshot({ path: join(output, `task-detail-${theme}.png`), animations: 'disabled' });
    }

    await edit.click();
    await expect(detail.getByTestId('file-card-prompt-cancel')).toBeVisible();
    await detail.getByTestId('file-card-prompt-cancel').click();
    await compose.fill('Confirm the final delivery check.');
    await send.click();
    await expect(detail.getByTestId('activity-chat-queued')).toContainText('Message queued');
    await expect(compose).toHaveValue('');
    expect(requests).toEqual([{ prompt: 'Confirm the final delivery check.', mode: 'continue' }]);

    await page.getByTestId('task-summary-tile-proof').click();
    await expect(detail.getByTestId('pane-git')).toBeInViewport();
    await page.getByTestId('task-summary-tile-cost').click();
    await expect(detail.getByRole('heading', { name: 'Version pins & dependencies' })).toBeInViewport();
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.screenshot({ path: join(output, `task-detail-pins-${theme}.png`), animations: 'disabled' });
    }
    await page.setViewportSize({ width: 1024, height: 900 });
    const header = page.getByTestId('task-header');
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      expect(await header.evaluate(el => el.scrollWidth <= el.clientWidth)).toBe(true);
    }
    await page.goto(`${detailUrl}/review`);
    await expect(page.locator('[data-task-section="review"]')).toBeFocused();
    await expect(page.getByTestId('activity-chat-compose')).toBeVisible();
    await page.goto(`${detailUrl}?view=timeline%3Aactivity`);
    await expect(page.locator('[data-task-section="pipeline"]')).toBeFocused();
    await expect(page.getByTestId('prompt-tab-timeline')).toHaveAttribute('aria-selected', 'true');
    await expect.poll(() => new URL(page.url()).hash).toBe(`#/tasks/${key}/runs`);
    expect(errors).toEqual([]);
  } finally {
    await api(`/api/tasks/${id}?watchPath=${encodeURIComponent(watchPath)}`, { method: 'DELETE' });
  }
});
