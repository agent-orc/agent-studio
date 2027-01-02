import { expect, test, type Page } from '@playwright/test';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { api } from '../helpers/api';
import { createJob, getJob } from '../helpers/jobs';
import { openPane, openPaneTab } from '../helpers/task-panes';
import { setSettledTheme } from '../helpers/theme';
import { measurePanels, report } from '../system/panel-layout';

const panelBaseline = JSON.parse(readFileSync(join(__dirname, '../system/panel-layout-baseline.json'), 'utf8'));
const startedAt = '2026-12-14T12:00:00Z';
const completedAt = '2026-12-14T12:04:42Z';
const brief = '## Summary\n\nRecord the delivery verdict in the task detail.\n\n## Acceptance criteria\n\n- [x] Keep the review receipt with the task.\n- [ ] Send a follow-up to confirm the final check.';

test.use({ viewport: { width: 1440, height: 900 }, reducedMotion: 'reduce' });

async function installEvidence(page: Page, id: string): Promise<void> {
  const statusMarkdown = [
    '# Status', '', '- Result: Success', '', '## Overview', '',
    '- Problem: The review receipt was missing from the delivery record.',
    '- Solution: Linked the receipt to the card and checked the delivery pipeline.',
    '', '## Verification', '', '- All five delivery steps passed.',
  ].join('\n');
  await page.route(url => url.pathname.endsWith(`/tasks/${id}/details/documents`)
    && url.searchParams.get('name') === 'status', async route => {
    const response = await route.fetch();
    const document = await response.json();
    await route.fulfill({ response, json: {
      ...document, state: 'ready', data: { ...document.data, name: 'status', markdown: statusMarkdown },
    } });
  });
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
      ...task, statusMarkdown, info: { ...task.info, tokenSummary }, reviewEvidence: [receipt],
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

test('the card loads evidence on demand and sends a follow-up from Activity', async ({ page }, testInfo) => {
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
    const expensive: string[] = [];
    page.on('request', request => {
      const url = new URL(request.url());
      // The usage analysis of a card lives below /projects/, not below /tasks/.
      if (/\/tasks\/.*(?:(?:commits|commit|git)\/diff|\/(?:output|log|logs)(?:\/|$)|details\/usage)|\/token-usage\/analysis(?:\/|$)/
        .test(url.pathname)) expensive.push(url.pathname);
    });
    await page.goto(detailUrl);
    const detail = page.getByTestId('detail-panes');
    await expect(page.getByTestId('task-header')).toBeVisible();
    await page.evaluate(() => document.fonts.ready);
    await expect(page.getByTestId('task-summary-tile-pipeline')).toContainText('5/5 passed');
    await expect(page.getByTestId('task-summary-tiles')).toBeVisible();
    await expect(page.getByTestId('overview-status')).toBeVisible();
    expect(expensive).toEqual([]);
    const tabs = page.getByRole('tablist', { name: 'Task panes' });
    await expect(tabs.getByRole('tab')).toHaveCount(10);
    await page.getByTestId('studio-triage-overflow-btn').click();
    await expect(page.getByTestId('studio-triage-overflow-item-copy-link')).toBeVisible();
    await page.keyboard.press('Escape');
    await expect(page.getByTestId('studio-triage-overflow-panel')).toBeHidden();
    await expect(page.getByTestId('task-header')).toBeVisible();
    for (const width of [1440, 390, 1024]) {
      await page.setViewportSize({ width, height: 900 });
      for (const theme of ['light', 'dark'] as const) {
        await setSettledTheme(page, theme);
        for (const view of ['overview', 'activity'] as const) {
          await openPane(page, view);
          if (view === 'activity') await expect(detail.getByTestId('activity-chat-compose')).toBeVisible();
          else await expect(detail.getByTestId('overview-status')).toBeVisible();
          await expect(page.getByTestId('task-header')).toBeVisible();
          await page.evaluate(() => document.fonts.ready);
          await expect(detail.locator('.pane').first()).toBeVisible();
          const scan = await detail.evaluate(measurePanels);
          const findings = report([{ area: 'task', page: view, width, ...scan }], panelBaseline);
          expect(findings.added).toEqual([]);
          const measurements = await detail.evaluate(el => ({
            width: el.clientWidth, content: el.scrollWidth, inset: parseFloat(getComputedStyle(el).paddingInlineStart),
            panels: [...el.querySelectorAll('.pane')].filter(node => node.checkVisibility() && node.clientHeight > 0)
              .map(node => [node.getBoundingClientRect().width, node.clientHeight]),
          }));
          expect(measurements.content, JSON.stringify(measurements)).toBeLessThanOrEqual(measurements.width + 1);
          expect(measurements.panels.length).toBeGreaterThan(0);
          for (const [panelWidth, panelHeight] of measurements.panels) {
            expect(panelHeight).toBeGreaterThan(0);
            expect(Math.abs(panelWidth - measurements.width + 2 * measurements.inset)).toBeLessThanOrEqual(2);
          }
          await page.mouse.move(0, 0);
          await expect(page.getByRole('tooltip')).toHaveCount(0);
          await page.screenshot({
            path: join(process.env.JOB_RESULTS_DIR ?? testInfo.outputDir, view, `after-${width}-${theme}.png`),
            animations: 'disabled',
          });
        }
      }
    }
    await openPane(page, 'brief');
    await openPaneTab(page, 'description');
    const edit = detail.getByRole('button', { name: 'Edit prompt.md' });
    await edit.click();
    await expect(detail.getByTestId('file-card-prompt-cancel')).toBeVisible();
    await detail.getByTestId('file-card-prompt-cancel').click();
    await openPaneTab(page, 'evidence');
    await expect(detail.getByText('Delivery review recorded')).toBeVisible();
    await openPane(page, 'related');
    const pins = detail.getByRole('list', { name: 'Recorded instruction versions' });
    await expect(pins.getByText('angular-components', { exact: true })).toBeVisible();
    await expect(pins.getByText('v1', { exact: true })).toBeVisible();
    await expect(pins.getByText('not-selected')).toHaveCount(0);
    await openPane(page, 'activity');
    const compose = detail.getByRole('textbox', { name: 'Message this task' });
    await compose.fill('Confirm the final delivery check.');
    await detail.getByRole('button', { name: 'Send', exact: true }).click();
    await expect(detail.getByTestId('activity-chat-queued')).toContainText('Message queued');
    await expect(compose).toHaveValue('');
    expect(requests).toEqual([{ prompt: 'Confirm the final delivery check.', mode: 'continue' }]);
    expect(errors).toEqual([]);
    await openPane(page, 'overview');
    await page.getByTestId('task-summary-tile-proof').click();
    await expect(detail.getByTestId('code-panel')).toBeVisible();
    await openPane(page, 'overview');
    await page.getByTestId('task-summary-tile-cost').click();
    await expect(page.getByTestId('task-pane-tab-cost')).toHaveAttribute('aria-selected', 'true');
    const chat = page.getByTestId('task-chat');
    // From 1000 px the chat is open beside the card (AGT-5860).
    await expect(page.locator('app-orchestrator-side-sheet')).toBeVisible();
    await chat.click();
    await expect(page.locator('app-orchestrator-side-sheet')).toBeHidden();
    await chat.click();
    await expect(page.locator('app-orchestrator-side-sheet')).toBeVisible();
    await page.getByTestId('task-reading-mode').click();
    await expect(page.getByTestId('studio-titlebar')).toBeHidden();
    await page.reload();
    await expect(page.getByRole('button', { name: 'Show navigation' })).toBeVisible();
    await page.getByTestId('task-reading-mode').click();
    await expect(page.getByTestId('studio-titlebar')).toBeVisible();
  } finally {
    await api(`/api/tasks/${id}?watchPath=${encodeURIComponent(watchPath)}`, { method: 'DELETE' });
  }
});
