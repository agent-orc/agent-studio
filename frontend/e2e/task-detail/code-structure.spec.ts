import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { expect, test, type Page } from '@playwright/test';
import { structureFixture, type StructureFixture } from '../helpers/code-structure-fixture';
import { CODE_CARD, installCodeCard } from '../helpers/code-tab-fixture';
import { setSettledTheme } from '../helpers/theme';

/** AGT-5862: the Structure view of the Code tab. */

const SHOTS = join(process.env['JOB_RESULTS_DIR'] ?? 'test-results', 'code-structure');

async function open(page: Page, fixture: StructureFixture): Promise<void> {
  await installCodeCard(page, fixture);
  await page.goto(`/#/tasks/${CODE_CARD}/code/structure`);
  await expect(page.getByTestId('code-parts')).toBeVisible({ timeout: 20_000 });
  await expect(page.getByTestId('code-part').first()).toBeVisible();
}

const noSidewaysScroll = (page: Page): Promise<boolean> => page.evaluate(() => document.documentElement.scrollWidth <= innerWidth);

/** Every text of the drawing that touches another one, or leaves the panel or its own part. */
const misplacedLabels = (page: Page): Promise<string[]> => page.getByTestId('code-parts-map').evaluate(map => {
  const bounds = map.closest('section')!.getBoundingClientRect();
  const labels = [...map.querySelectorAll('[data-map-label]')].map(element => ({ element, text: element.textContent!, box: element.getBoundingClientRect() }));
  const wrong = labels.filter(({ box, element }) => {
    const own = element.closest('.part')?.querySelector('.part__box')?.getBoundingClientRect() ?? bounds;
    return box.left < own.left || box.right > own.right || box.top < own.top || box.bottom > own.bottom;
  }).map(({ text }) => `${text} is outside`);
  labels.forEach((one, at) => labels.slice(at + 1).forEach(other => {
    if (one.box.left < other.box.right && other.box.left < one.box.right && one.box.top < other.box.bottom && other.box.top < one.box.bottom) {
      wrong.push(`${one.text} touches ${other.text}`);
    }
  }));
  return wrong;
});

test.describe('Structure of a change', () => {
  test.use({ serviceWorkers: 'block', viewport: { width: 1440, height: 900 } });

  for (const parts of [1, 3, 6, 12]) {
    test(`${parts} parts are drawn with every number apart, and as a list on a phone`, async ({ page }) => {
      const fixture = structureFixture(parts);
      const { structure } = fixture;
      await open(page, fixture);
      await expect(page.getByTestId('code-parts-note')).toContainText(parts === 1 ? '1 part' : `${parts} parts`);
      await expect(page.getByTestId('code-part')).toHaveCount(Math.min(parts, 9));
      const drawn = await page.getByTestId('code-part').evaluateAll(boxes => boxes.map(box => (box as SVGElement).dataset['part']));
      const expected = structure.links.filter(link => drawn.includes(link.from) && drawn.includes(link.to));
      const arrows = await page.getByTestId('code-part-arrow').evaluateAll(all => all.map(arrow =>
        `${(arrow as SVGElement).dataset['from']} ${(arrow as SVGElement).dataset['to']} ${arrow.textContent!.trim()}`));
      expect(arrows.sort()).toEqual(expected.map(link => `${link.from} ${link.to} ${link.uses.toLocaleString('en-US')}`).sort());
      expect(await misplacedLabels(page)).toEqual([]);
      await expect(page.getByTestId('code-parts-links').locator('li')).toHaveCount(structure.links.length);
      if (parts === 12) {
        await page.getByTestId('code-parts-more').click();
        await expect(page.getByTestId('code-part')).toHaveCount(12);
      }

      await page.setViewportSize({ width: 390, height: 844 });
      await expect(page.getByTestId('code-parts-map')).toHaveCount(0);
      const rows = page.getByTestId('code-part');
      await expect(rows).toHaveCount(parts);
      for (const part of structure.parts) {
        const row = page.locator(`[data-testid="code-part"][data-part="${part.id}"]`);
        await expect(row).toContainText(part.name);
        await expect(row).toContainText(`${part.files} ${part.files === 1 ? 'file' : 'files'}, +${part.added.toLocaleString('en-US')} −${part.removed.toLocaleString('en-US')}`);
        await expect(row).toContainText(part.lines ? `${Math.floor(part.coveredLines! / part.lines * 100)} % with a test` : '– with a test');
        for (const link of structure.links.filter(entry => entry.from === part.id)) {
          const name = structure.parts.find(entry => entry.id === link.to)!.name;
          await expect(row).toContainText(`uses ${name} ${link.uses === 1 ? 'once' : `${link.uses.toLocaleString('en-US')} times`}`);
        }
      }
      const outside = await page.getByTestId('code-parts').evaluate(panel => {
        const { left, right } = panel.getBoundingClientRect();
        return [...panel.querySelectorAll('li *')].filter(element => element.getBoundingClientRect().left < left || element.getBoundingClientRect().right > right).length;
      });
      expect(outside).toBe(0);
      expect(await noSidewaysScroll(page)).toBe(true);
    });
  }

  test('a part shows only its files, and the whole list comes back', async ({ page }) => {
    const fixture = structureFixture(6);
    await open(page, fixture);
    const git = page.getByRole('button', { name: /^Git, Server, 6 files/ });
    await git.focus();
    await page.keyboard.press('Enter');
    await expect(page.getByTestId('code-part-note')).toContainText('Files of Git');
    const paths = fixture.structure.files.filter(file => file.part === 'server/backend/Git').map(file => file.path);
    const shown = (): Promise<(string | undefined)[]> => page.getByTestId('git-tree-file').evaluateAll(rows => rows.map(row => (row as HTMLElement).dataset['path']));
    expect((await shown()).sort()).toEqual([...paths].sort());
    await expect(page.getByTestId('code-file-name')).toContainText('GitCard.cs');
    await page.reload();
    await expect(page.getByTestId('code-part-note')).toContainText('Files of Git', { timeout: 20_000 });
    await expect(page.getByTestId('git-tree-file')).toHaveCount(paths.length);
    await page.getByTestId('code-part-all').click();
    await expect(page.getByTestId('code-part-note')).toHaveCount(0);
    await expect(page.getByTestId('git-tree-file')).toHaveCount(fixture.files.length);
  });

  test('a new entry opens its file at the line, and a file name opens the file', async ({ page }) => {
    const fixture = structureFixture(6);
    await open(page, fixture);
    await expect(page.getByTestId('code-new-entry')).toHaveCount(8);
    await page.getByTestId('code-new-more').click();
    await expect(page.getByTestId('code-new-entry')).toHaveCount(21);
    const entry = fixture.structure.created.find(thing => thing.name === 'app-code-parts')!;
    await page.getByRole('button', { name: entry.name, exact: true }).click();
    await expect(page).toHaveURL(new RegExp(`/code/files/${entry.path}\\?line=${entry.line}$`));
    await expect(page.getByTestId('code-selected-line')).toContainText(`Line ${entry.line}`);
    await expect(page.locator('[data-testid="code-line"][aria-selected="true"]')).toBeInViewport();

    await page.getByTestId('code-view-structure').click();
    await expect(page.getByTestId('code-untested-file')).toHaveCount(6);
    await page.getByTestId('code-untested-more').click();
    const measured = fixture.structure.files;
    await expect(page.getByTestId('code-untested-file')).toHaveCount(measured.length);
    await page.getByRole('button', { name: 'GitList.cs' }).click();
    await expect(page.getByTestId('code-file-name')).toContainText('GitList.cs');
  });

  test('pictures of twelve parts', async ({ page }) => {
    mkdirSync(SHOTS, { recursive: true });
    await page.setViewportSize({ width: 1440, height: 1500 });
    await open(page, structureFixture(12));
    await setSettledTheme(page, 'light');
    await page.getByTestId('code-parts-more').click();
    await page.screenshot({ path: join(SHOTS, 'after-1440-light-12-parts.png'), animations: 'disabled' });
  });

  test('pictures of the view', async ({ page }) => {
    mkdirSync(SHOTS, { recursive: true });
    await open(page, structureFixture(6));
    for (const [width, height, theme] of [[1440, 1500, 'light'], [1440, 1500, 'dark'], [390, 2600, 'light'], [390, 2600, 'dark']] as const) {
      await page.setViewportSize({ width, height });
      await setSettledTheme(page, theme);
      await expect(page.getByTestId('code-part')).toHaveCount(6);
      await page.screenshot({ path: join(SHOTS, `after-${width}-${theme}.png`), animations: 'disabled' });
    }
  });
});
