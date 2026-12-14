import { expect, test } from '../fixtures/dev-backend';
import { setTheme, type Theme } from '../helpers/theme';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import type { Page } from '@playwright/test';

/**
 * AGT-4787: the Instructions view. One catalogue of prompts, skills, agent
 * docs and team member charters with owner and release history, filtered by
 * owner; a prompt detail with its history by release; and a team member page
 * listing the instructions it owns and reads. Runs against the isolated
 * backend, whose catalogue reads this checkout and its Git history.
 */
const resultsDir = process.env.JOB_RESULTS_DIR ?? 'test-results';
const themes: Theme[] = ['dark', 'light'];

async function dismissRecoveryPrompt(page: Page): Promise<void> {
  const prompt = page.getByTestId('crash-recovery-prompt');
  if (!await prompt.isVisible({ timeout: 3_000 }).catch(() => false)) return;
  const dismissAll = page.getByTestId('crash-recovery-dismiss-all');
  if (await dismissAll.isVisible().catch(() => false)) await dismissAll.click();
  else await page.getByTestId('crash-recovery-dismiss').first().click();
  await expect(prompt).toBeHidden();
}

async function shoot(page: Page, name: string): Promise<void> {
  for (const theme of themes) {
    await setTheme(page, theme);
    await page.screenshot({ path: join(resultsDir, `${name}-${theme}.png`), fullPage: true });
  }
}

test('Instructions view filters by owner, shows release history, and links team members', async ({ page, devBackend }) => {
  test.setTimeout(180_000);
  mkdirSync(resultsDir, { recursive: true });

  // The first catalogue read starts the Git history producer; wait until it has published.
  await expect.poll(async () => {
    const response = await fetch(`${devBackend.baseUrl}/api/admin/instructions`, {
      headers: { 'X-Client-Id': 'local-default' },
    });
    return response.ok ? ((await response.json()) as { history: { state: string } }).history.state : `http-${response.status}`;
  }, { timeout: 60_000, intervals: [1_000] }).toBe('ready');

  await page.setViewportSize({ width: 1920, height: 1200 });
  await page.goto('/#/workspace/settings/prompts', { waitUntil: 'domcontentloaded', timeout: 30_000 });
  await dismissRecoveryPrompt(page);

  const catalogue = page.getByTestId('instruction-catalogue');
  await expect(catalogue).toBeVisible({ timeout: 30_000 });
  for (const type of ['prompt', 'skill', 'agent-doc', 'charter']) {
    await expect(page.getByTestId(`instruction-filter-type-${type}`)).toBeVisible();
  }
  await expect(page.getByTestId('instruction-row-agent-doc:AGENTS.md')).toBeVisible();
  await expect(page.getByTestId('instruction-row-skill:.agents/skills/task-api/SKILL.md')).toBeVisible();
  await expect(page.getByTestId('instruction-history-note')).toHaveCount(0);

  await page.getByTestId('instruction-filter-owner').selectOption('quality-lead');
  await expect(page.getByTestId('instruction-row-prompt:code-review-step.md')).toBeVisible();
  await expect(page.getByTestId('instruction-row-charter:quality-lead')).toBeVisible();
  await expect(page.getByTestId('instruction-row-agent-doc:AGENTS.md')).toHaveCount(0);
  await expect(page.getByTestId('instruction-owner-prompt:code-review-step.md')).toHaveText('Quality lead');
  await expect(page.getByTestId('instruction-row-prompt:code-review-step.md')).toContainText(/in v\d|not in a release yet/);
  await dismissRecoveryPrompt(page);
  await catalogue.scrollIntoViewIfNeeded();
  await shoot(page, 'instructions-filtered-by-owner');

  await page.getByTestId('instruction-row-prompt:code-review-step.md').getByRole('button').click();
  await expect(page.locator('.prompts__detail-title')).toContainText('Code-review step');
  const history = page.getByTestId('instruction-release-history');
  await expect(history).toBeVisible();
  await expect(page.getByTestId('instruction-detail-owner')).toContainText('Quality lead');
  await expect(history.locator('[data-testid^="instruction-release-v"]').first()).toBeVisible();
  await shoot(page, 'instructions-prompt-release-history');

  await page.goto('/#/workspace/team/quality-lead', { waitUntil: 'domcontentloaded', timeout: 30_000 });
  await dismissRecoveryPrompt(page);
  await page.getByRole('button', { name: 'Charter', exact: true }).click();
  const teamMemberInstructions = page.getByTestId('team-member-instructions');
  await expect(teamMemberInstructions).toBeVisible({ timeout: 30_000 });
  await expect(page.getByTestId('team-member-instruction-owned-prompt:code-review-step.md')).toBeVisible();
  await expect(page.getByTestId('team-member-instruction-read-charter:quality-lead')).toBeVisible();
  await expect(page.getByTestId('team-member-instruction-read-prompt:mode-framing-research.md')).toBeVisible();
  await teamMemberInstructions.scrollIntoViewIfNeeded();
  await shoot(page, 'instructions-team-member-quality-lead');
});

/**
 * AGT-4817: product state on the Instructions view. The isolated backend has
 * no Studio deploy history, so the real catalogue, detail and team member answers
 * get deterministic AGT-4785 entries laid over them here: the code-review
 * prompt changed on develop after the release PROD runs, everything else in
 * the repository is live on PROD. InstructionCatalogTests covers the backend
 * read that fills the same field.
 */
const productRelease = { id: 'r-2026.12.01.2', version: '2026.12.01.2', commitSha: 'e'.repeat(40),
  createdAtUtc: '2026-12-01T09:00:00Z', productVersion: '0.9.5', productTag: 'v0.9.5', commitsAfterTag: 0 };

function productStateFor(item: { path: string | null; isOverride: boolean; id: string }) {
  if (item.isOverride || !item.path) return null;
  const prod = { environmentId: 'production', name: 'PROD', kind: 'production', planned: false,
    release: productRelease, sinceUtc: '2026-12-01T10:00:00Z' };
  if (item.id === 'prompt:code-review-step.md') {
    return { subject: item.path, kind: 'file', state: 'on-develop', release: productRelease, changedAfterRelease: true,
      plannedNotDeployed: [], environments: [{ ...prod, state: 'older' }],
      lastChange: { sha: 'f'.repeat(40), atUtc: '2026-12-05T14:30:00Z' } };
  }
  return { subject: item.path, kind: 'file', state: 'live', release: productRelease, changedAfterRelease: false,
    plannedNotDeployed: [], environments: [{ ...prod, state: 'live' }],
    lastChange: { sha: 'e'.repeat(40), atUtc: '2026-11-30T16:00:00Z' } };
}

type CatalogueItem = { path: string | null; isOverride: boolean; id: string; productState?: unknown };

async function overlayProductStates(page: Page): Promise<void> {
  await page.route(url => url.pathname.startsWith('/api/admin/instructions'), async route => {
    const response = await route.fetch();
    const body = await response.json() as Record<string, unknown>;
    const fill = (item: CatalogueItem) => ({ ...item, productState: productStateFor(item) });
    if (Array.isArray(body['items'])) {
      body['items'] = (body['items'] as CatalogueItem[]).map(fill);
      body['productStates'] = { project: 'Agent Studio', availability: 'complete', detail: null };
    }
    if (body['item']) body['item'] = fill(body['item'] as CatalogueItem);
    if (Array.isArray(body['owned'])) body['owned'] = (body['owned'] as CatalogueItem[]).map(fill);
    if (Array.isArray(body['reads'])) {
      body['reads'] = (body['reads'] as { item: CatalogueItem }[]).map(read => ({ ...read, item: fill(read.item) }));
    }
    await route.fulfill({ response, json: body });
  });
}

test('Instructions view filters by product state and dates the live and the changed revision', async ({ page, devBackend }) => {
  test.setTimeout(180_000);
  mkdirSync(resultsDir, { recursive: true });
  expect(devBackend.baseUrl).toContain('127.0.0.1');
  await overlayProductStates(page);

  await page.setViewportSize({ width: 1920, height: 1200 });
  await page.goto('/#/workspace/settings/prompts', { waitUntil: 'domcontentloaded', timeout: 30_000 });
  await dismissRecoveryPrompt(page);

  const catalogue = page.getByTestId('instruction-catalogue');
  await expect(catalogue).toBeVisible({ timeout: 30_000 });
  const stateFilter = page.getByTestId('instruction-filter-product-state');
  await expect(stateFilter).toBeVisible();
  await expect(page.getByTestId('instruction-product-state-prompt:code-review-step.md'))
    .toContainText('Changed on develop, not released');
  await expect(page.getByTestId('instruction-product-state-agent-doc:AGENTS.md')).toContainText('Live on PROD · 0.9.5');

  await stateFilter.selectOption('changed-after-release');
  await expect(page.getByTestId('instruction-visible-count')).toContainText(/^\s*1 of/);
  await expect(page.getByTestId('instruction-row-prompt:code-review-step.md')).toBeVisible();
  await dismissRecoveryPrompt(page);
  await catalogue.scrollIntoViewIfNeeded();
  await shoot(page, 'instructions-filtered-changed-on-develop');

  await stateFilter.selectOption('live');
  await page.getByTestId('instruction-filter-type-skill').click();
  await expect(page.getByTestId('instruction-row-skill:.agents/skills/task-api/SKILL.md')).toBeVisible();
  await expect(page.getByTestId('instruction-row-prompt:code-review-step.md')).toHaveCount(0);
  await shoot(page, 'instructions-filtered-live-on-prod');

  await stateFilter.selectOption('changed-after-release');
  await page.getByTestId('instruction-filter-type-all').click();
  await page.getByTestId('instruction-row-prompt:code-review-step.md').getByRole('button').click();
  const since = page.getByTestId('instruction-product-state-since');
  await expect(since).toContainText('Previous revision live on PROD since 01.12.2026');
  await expect(since).toContainText('Changed on develop since 05.12.2026');
  await expect(page.getByTestId('instruction-product-state')).toContainText('Changed on develop, not released');
  await shoot(page, 'instructions-prompt-changed-on-develop');
});
