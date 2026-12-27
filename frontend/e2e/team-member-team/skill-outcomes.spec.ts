import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import type { Locator, Page } from '@playwright/test';
import { expect, test } from '../fixtures/dev-backend';
import { setTheme } from '../helpers/theme';
import type { SkillOutcomeFigures, SkillOutcomesResponse } from '../../src/app/features/team-member-team/skill-library/skill-outcomes/skill-outcomes.model';

/**
 * AGT-5263: the Skill library detail shows the outcome figures of the selected skill per
 * version and project, with the delivery count of each row. The isolated backend has no
 * recorded deliveries, so the outcomes and deliveries routes answer fixture data; the list,
 * the detail and the project registry stay real. Totals are checked against the visible rows.
 */
const resultsDir = join(process.env.JOB_RESULTS_DIR ?? 'test-results', 'skill-outcomes');
const FIGURES = ['delivered', 'cardsReached', 'cardsOpen', 'terminalCards', 'acceptedTerminalCards', 'meanFixRounds', 'cardsWithFindings'] as const;
type Figure = typeof FIGURES[number];
type RowFigures = Record<Figure, number | null>;

function figures(cardsReached: number, cardsOpen: number | null, terminalCards: number | null, acceptedTerminalCards: number | null,
  meanFixRounds: number | null, cardsWithFindings: number | null): SkillOutcomeFigures {
  return { cardsReached, cardsOpen, terminalCards, acceptedTerminalCards, meanFixRounds, cardsWithFindings };
}

/** Reads every figure of one row; "Unknown" becomes null. */
async function rowFigures(row: Locator): Promise<RowFigures> {
  const values = {} as RowFigures;
  for (const figure of FIGURES) {
    const text = (await row.locator(`[data-figure="${figure}"]`).innerText()).trim();
    values[figure] = text === 'Unknown' ? null : Number(text);
  }
  return values;
}

/** The total the card asks for: sums, a terminal-weighted mean, unknown when any row is unknown. */
function expectedTotal(rows: RowFigures[]): Record<Figure, string> {
  const sum = (figure: Figure) => rows.some(row => row[figure] === null) ? null : rows.reduce((total, row) => total + row[figure]!, 0);
  const terminal = sum('terminalCards');
  const mean = terminal && rows.every(row => row.meanFixRounds !== null)
    ? rows.reduce((total, row) => total + row.meanFixRounds! * row.terminalCards!, 0) / terminal : null;
  const text = (value: number | null) => value === null ? 'Unknown' : String(Math.round(value * 100) / 100);
  return Object.fromEntries(FIGURES.map(figure => [figure, text(figure === 'meanFixRounds' ? mean : sum(figure))])) as Record<Figure, string>;
}

async function checkTotals(table: Locator): Promise<RowFigures[]> {
  const rows = table.locator('[data-testid^="skill-outcome-row-"]');
  const visible: RowFigures[] = [];
  for (const row of await rows.all()) visible.push(await rowFigures(row));
  const expected = expectedTotal(visible);
  const total = table.getByTestId('skill-outcome-total');
  for (const figure of FIGURES) await expect(total.locator(`[data-figure="${figure}"]`)).toHaveText(expected[figure]);
  return visible;
}

async function capture(page: Page, outcomes: Locator, name: string): Promise<void> {
  for (const width of [1440, 390]) {
    await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.mouse.move(0, 0);
      const library = page.getByTestId('skill-library');
      expect(await library.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(1);
      await outcomes.evaluate(element => element.scrollIntoView({ block: 'start' }));
      await page.screenshot({ path: join(resultsDir, `skill-outcomes-${name}-${width}-${theme}.png`), animations: 'disabled' });
    }
  }
  await page.setViewportSize({ width: 1440, height: 900 });
}

test('the Skill library detail totals the outcome figures of the visible projects', async ({ page, devBackend }) => {
  test.setTimeout(120_000);
  mkdirSync(resultsDir, { recursive: true });
  const errors: string[] = [];
  page.on('pageerror', failure => errors.push(failure.message));
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()); });

  const response = await fetch(`${devBackend.baseUrl}/api/workspaces`, { headers: { 'X-Client-Id': 'local-default' } });
  expect(response.ok).toBe(true);
  const [workspace] = await response.json() as { id: string; projects?: { id: string; displayName: string }[] }[];
  expect(workspace).toBeDefined();
  // A registered project shows its name; the fixture ids that are not registered show their id.
  const named = workspace.projects?.[0];
  const ids = [named?.id ?? 'demo-app', 'billing-service', 'mobile-client'];

  const outcomes: SkillOutcomesResponse = {
    interpretation: 'observed-co-occurrence', from: null, to: null,
    versions: [
      { version: '1.0.0', projects: [
        { projectId: ids[0], figures: figures(6, 1, 5, 4, 1.4, 2) },
        { projectId: ids[1], figures: figures(4, 2, 2, 1, 0.5, 1) },
        { projectId: ids[2], figures: figures(3, 1, 2, 2, 2, null) },
      ], total: figures(0, null, null, null, null, null) },
      { version: '0.9.0', projects: [
        { projectId: ids[0], figures: figures(2, null, null, null, null, 0) },
        { projectId: ids[1], figures: figures(1, 0, 1, 1, 3, 1) },
      ], total: figures(0, null, null, null, null, null) },
    ],
  };
  const delivered: Record<string, number> = {
    [`1.0.0/${ids[0]}`]: 9, [`1.0.0/${ids[1]}`]: 5, [`1.0.0/${ids[2]}`]: 3, [`0.9.0/${ids[0]}`]: 2, [`0.9.0/${ids[1]}`]: 1,
  };
  const deliveryQueries: string[] = [];
  await page.route(url => url.pathname.endsWith('/skills/studio/angular/outcomes'), route => route.fulfill({ json: outcomes }));
  await page.route(url => url.pathname.endsWith('/skills/studio/angular/deliveries'), async route => {
    const query = new URL(route.request().url()).searchParams;
    deliveryQueries.push(`${query.get('version')}/${query.get('projectId')}`);
    await route.fulfill({ json: { events: [], page: 1, pageSize: 1, total: 0, delivered: delivered[`${query.get('version')}/${query.get('projectId')}`] ?? 0 } });
  });

  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto(`/#/workspace/team/skills?workspace=${encodeURIComponent(workspace.id)}&skill=studio/angular`, { waitUntil: 'domcontentloaded' });
  const library = page.getByTestId('skill-library');
  await expect(library.getByTestId('skill-detail').getByRole('heading', { name: 'studio/angular', exact: true })).toBeVisible();

  const section = library.getByTestId('skill-outcomes');
  await expect(section.getByTestId('skill-outcomes-note')).toHaveText(/do not measure its effect/);
  const current = section.getByTestId('skill-outcomes-version-v1.0.0');
  const previous = section.getByTestId('skill-outcomes-version-v0.9.0');
  await expect(current.locator('[data-testid^="skill-outcome-row-"]')).toHaveCount(3);
  expect(deliveryQueries.sort()).toEqual(Object.keys(delivered).sort());
  if (named) await expect(current.getByTestId(`skill-outcome-row-${named.id}`)).toContainText(named.displayName);

  // Every count total is the sum of its rows; the mean is weighted by terminal cards.
  const rows = await checkTotals(current);
  expect(rows.map(row => row.delivered)).toEqual([9, 5, 3]);
  await expect(current.getByTestId('skill-outcome-total').locator('[data-figure="meanFixRounds"]')).toHaveText('1.33'); // (1.4*5 + .5*2 + 2*2) / 9 = 12 / 9
  // An unknown row value leaves its total unknown.
  await expect(current.getByTestId(`skill-outcome-row-${ids[2]}`).locator('[data-figure="cardsWithFindings"]')).toHaveText('Unknown');
  await expect(current.getByTestId('skill-outcome-total').locator('[data-figure="cardsWithFindings"]')).toHaveText('Unknown');
  await checkTotals(previous);
  await expect(previous.getByTestId(`skill-outcome-row-${ids[0]}`).locator('[data-figure="terminalCards"]')).toHaveText('Unknown');
  await expect(previous.getByTestId('skill-outcome-total').locator('[data-figure="meanFixRounds"]')).toHaveText('Unknown');
  await capture(page, section, 'all');

  // One project: only its rows remain, and each total is recomputed from them.
  await section.getByTestId('skill-outcomes-project-filter').selectOption(ids[1]);
  await expect(current.locator('[data-testid^="skill-outcome-row-"]')).toHaveCount(1);
  await expect(current.getByTestId(`skill-outcome-row-${ids[1]}`)).toBeVisible();
  await expect(previous.locator('[data-testid^="skill-outcome-row-"]')).toHaveCount(1);
  const [only] = await checkTotals(current);
  expect(only).toEqual({ delivered: 5, cardsReached: 4, cardsOpen: 2, terminalCards: 2, acceptedTerminalCards: 1, meanFixRounds: 0.5, cardsWithFindings: 1 });
  await expect(current.getByTestId('skill-outcome-total').locator('[data-figure="cardsWithFindings"]')).toHaveText('1');
  await checkTotals(previous);
  await expect(previous.getByTestId('skill-outcome-total').locator('[data-figure="meanFixRounds"]')).toHaveText('3');

  // A project the skill reached in only one version hides the other version's table.
  await section.getByTestId('skill-outcomes-project-filter').selectOption(ids[2]);
  await expect(previous).toHaveCount(0);
  await expect(current.locator('[data-testid^="skill-outcome-row-"]')).toHaveCount(1);
  await checkTotals(current);
  await section.getByTestId('skill-outcomes-project-filter').selectOption(ids[1]);
  await capture(page, section, 'filtered');

  expect(errors).toEqual([]);
});
