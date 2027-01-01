import { readStudioHint } from '../helpers/studio-hint';
import { expect, test } from '../fixtures/dev-backend';
import { setTheme, type Theme } from '../helpers/theme';
import { mkdirSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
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
const PROTOTYPE = resolve(__dirname, '..', '..', '..', 'docs', 'design', 'prototype-inc3', 'index.html');

/** No status label in the table is cut off at its cell edge (AGT-5118: "State unknown" was clipped). */
async function expectNoClippedStateLabel(page: Page): Promise<void> {
  const clipped = await page.getByTestId('instruction-table').locator('.status-indicator__label')
    .evaluateAll(labels => labels.filter(label => label.scrollWidth > label.clientWidth + 1).map(label => label.textContent));
  expect(clipped).toEqual([]);
}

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

test('installed skill detail links to the Team Skill library', async ({ page, devBackend }) => {
  test.setTimeout(120_000);
  mkdirSync(resultsDir, { recursive: true });
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/#/instructions', { waitUntil: 'domcontentloaded' });
  await dismissRecoveryPrompt(page);
  const response = await fetch(`${devBackend.baseUrl}/api/admin/instructions`, { headers: { 'X-Client-Id': 'local-default' } });
  expect(response.ok).toBe(true);
  const catalogue = page.getByTestId('instruction-catalogue');
  await catalogue.getByRole('tab', { name: /^Skills/ }).click();
  const row = catalogue.getByTestId('instruction-row-skill:.agents/skills/studio-angular/SKILL.md');
  expect(await readStudioHint(row.getByTestId('instruction-version').locator('code'))).toMatch(/^Package version sha256:/);
  await expect(row.getByTestId('instruction-version')).toContainText('Package version');
  await shoot(page, 'instructions-installed-packages');
  await row.getByRole('button').click();
  const detail = page.getByTestId('instruction-detail');
  const libraryLink = detail.getByRole('button', { name: 'Open Skill library' });
  await expect(libraryLink).toBeVisible();
  for (const width of [1440, 390]) {
    await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
    await libraryLink.scrollIntoViewIfNeeded();
    expect(await detail.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(1);
    await shoot(page, `instructions-package-detail-${width}`);
  }
  await libraryLink.click();
  await expect(page.getByTestId('skill-library')).toBeVisible();
});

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

  // Keep the catalogue and detail reads real. Set a known render count on the
  // existing telemetry response so the assertion detects a broken template join.
  await page.route(url => url.pathname === '/api/admin/prompts', async route => {
    const response = await route.fetch();
    const body = await response.json() as { items: { name: string; calls: { calls7d: number } }[] };
    const prompt = body.items.find(item => item.name === 'code-review-step.md');
    if (prompt) prompt.calls.calls7d = 17;
    await route.fulfill({ response, json: body });
  });

  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/#/instructions', { waitUntil: 'domcontentloaded', timeout: 30_000 });
  await dismissRecoveryPrompt(page);

  const catalogue = page.getByTestId('instruction-catalogue');
  await expect(catalogue).toBeVisible({ timeout: 30_000 });
  const tabs = catalogue.getByRole('tablist', { name: 'Instruction kind' });
  await expect(tabs.getByRole('tab')).toHaveText([
    /^All\s*\d+$/, /^Prompts\s*\d+$/, /^Role charters\s*\d+$/, /^Skills\s*\d+$/, /^Agent docs\s*\d+$/,
  ]);
  const table = catalogue.getByTestId('instruction-table');
  for (const name of ['Identifier', 'Version', 'Kind', 'Owner', '7d renders', 'State']) {
    await expect(table.getByRole('columnheader', { name, exact: true })).toBeVisible();
  }
  await expect(table.getByRole('columnheader', { name: 'Last change' })).toHaveCount(0);
  // AGT-5118: one full-width table, no prompt tree beside it.
  await expect(page.locator('app-prompt-catalogue-nav')).toHaveCount(0);
  await expect(page.getByTestId('prompt-admin-splitter')).toHaveCount(0);
  const panelBox = (await page.getByTestId('prompt-admin-detail').boundingBox())!;
  const tableBox = (await table.boundingBox())!;
  expect(tableBox.x - panelBox.x).toBeLessThan(64);
  expect(tableBox.width).toBeGreaterThan(panelBox.width * 0.9);

  const prompt = page.getByTestId('instruction-row-prompt:code-review-step.md');
  const charter = page.getByTestId('instruction-row-charter:quality-lead');
  const agentDoc = page.getByTestId('instruction-row-agent-doc:AGENTS.md');
  const skill = page.getByTestId('instruction-row-skill:.agents/skills/task-api/SKILL.md');
  // Prompts carry the kept version number or the content digest; files the commit count of their history.
  await expect(prompt.getByTestId('instruction-version')).toHaveText(/^(v\d+|[0-9a-f]{7})$/);
  await expect(skill.getByTestId('instruction-version')).toHaveText(/^v\d+$/);
  await expect(agentDoc.getByTestId('instruction-version')).toHaveText(/^v\d+$/);
  await expect(charter.getByTestId('instruction-version')).not.toBeEmpty();
  expect(await readStudioHint(prompt.getByTestId('instruction-version').locator('code'))).toMatch(/Last change \d{4}-\d{2}-\d{2}/);
  await expect(prompt.getByTestId('instruction-state')).toHaveText('Reviewed');
  await expect(prompt.getByTestId('instruction-renders')).toHaveText('17');
  await expect(skill.getByTestId('instruction-renders')).toBeEmpty();
  await expect(page.getByTestId('instruction-history-note')).toHaveCount(0);
  await expectNoClippedStateLabel(page);

  await dismissRecoveryPrompt(page);
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.screenshot({ path: join(resultsDir, `instructions-${theme}.png`), animations: 'disabled' });
  }
  const prototype = await page.context().newPage();
  await prototype.setViewportSize({ width: 1440, height: 900 });
  await prototype.goto(`${pathToFileURL(PROTOTYPE).href}#instructions`);
  for (const theme of ['light', 'dark'] as const) {
    await prototype.evaluate(value => document.documentElement.setAttribute('data-theme', value), theme);
    await prototype.waitForTimeout(300);
    await prototype.screenshot({ path: join(resultsDir, `prototype-instructions-${theme}.png`) });
  }
  await prototype.close();

  // Without the tree beside it the full-width catalogue keeps every kind tab in view at 1024 px.
  await page.setViewportSize({ width: 1024, height: 900 });
  await expect(tabs.getByTestId('instruction-filter-type-agent-doc')).toBeVisible();
  await expect(catalogue.getByRole('button', { name: /More tabs/ })).toHaveCount(0);
  await page.setViewportSize({ width: 1440, height: 900 });

  await tabs.getByTestId('instruction-filter-type-prompt').click();
  await expect(prompt).toBeVisible();
  await expect(charter).toHaveCount(0);
  await tabs.getByTestId('instruction-filter-type-charter').click();
  await expect(charter).toBeVisible();
  await expect(prompt).toHaveCount(0);
  await tabs.getByTestId('instruction-filter-type-agent-doc').click();
  await expect(agentDoc).toBeVisible();
  await expect(charter).toHaveCount(0);
  const skillsTab = tabs.getByTestId('instruction-filter-type-skill');
  await skillsTab.click();
  await expect(skillsTab).toHaveAttribute('aria-selected', 'true');
  await expect(skill).toBeVisible();
  await expect(agentDoc).toHaveCount(0);
  const query = catalogue.getByRole('searchbox', { name: 'Filter instructions' });
  await query.fill('  TASK-API/SKILL  ');
  await expect(table.locator('tbody tr')).toHaveCount(1);
  await expect(skill).toBeVisible();
  await query.fill('code-review-step');
  await expect(table).toContainText('No instruction matches these filters.');
  await tabs.getByTestId('instruction-filter-type-all').click();
  await expect(prompt).toBeVisible();
  await expect(table.locator('tbody tr')).toHaveCount(1);
  await query.clear();

  await page.getByTestId('instruction-filter-owner').selectOption('quality-lead');
  await expect(page.getByTestId('instruction-row-prompt:code-review-step.md')).toBeVisible();
  await expect(page.getByTestId('instruction-row-charter:quality-lead')).toBeVisible();
  await expect(page.getByTestId('instruction-row-agent-doc:AGENTS.md')).toHaveCount(0);
  await expect(page.getByTestId('instruction-owner-prompt:code-review-step.md')).toHaveText('Quality lead');
  expect(await readStudioHint(prompt.getByTestId('instruction-version').locator('code'))).toMatch(/in v\d|not in a release yet/);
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
  await page.getByTestId('prompt-admin-back').click();
  await expect(catalogue).toBeVisible();
  await expect(page.locator('.prompts__detail-title')).toHaveCount(0);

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
  if (item.id === 'charter:quality-lead') {
    return { subject: item.path, kind: 'file', state: 'unknown', release: null, changedAfterRelease: false,
      plannedNotDeployed: [], environments: [], lastChange: null };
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
  await page.setViewportSize({ width: 1440, height: 900 });
  await expect(page.getByTestId('instruction-product-state-charter:quality-lead')).toContainText('State unknown');
  await expectNoClippedStateLabel(page);
  await shoot(page, 'instructions-product-state-1440');
  await page.setViewportSize({ width: 1920, height: 1200 });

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
