import { expect, test } from '../fixtures/dev-backend';
import { setTheme, type Theme } from '../helpers/theme';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import type { Page } from '@playwright/test';

/**
 * AGT-4787: the Instructions view. One catalogue of prompts, skills, agent
 * docs and persona charters with owner and release history, filtered by
 * owner; a prompt detail with its history by release; and a persona page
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

test('Instructions view filters by owner, shows release history, and links personas', async ({ page, devBackend }) => {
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
  const personaInstructions = page.getByTestId('persona-instructions');
  await expect(personaInstructions).toBeVisible({ timeout: 30_000 });
  await expect(page.getByTestId('persona-instruction-owned-prompt:code-review-step.md')).toBeVisible();
  await expect(page.getByTestId('persona-instruction-read-charter:quality-lead')).toBeVisible();
  await expect(page.getByTestId('persona-instruction-read-prompt:mode-framing-research.md')).toBeVisible();
  await personaInstructions.scrollIntoViewIfNeeded();
  await shoot(page, 'instructions-persona-quality-lead');
});
