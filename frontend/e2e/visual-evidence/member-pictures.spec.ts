import { mkdirSync } from 'node:fs';
import { join } from 'node:path';

import { expect, test } from '@playwright/test';

import { draw, memberPictureColours, memberPictureSets } from '../../src/app/features/member-pictures/lazy';
import * as people from '../../src/app/features/member-pictures/people/people';

const results = process.env['JOB_RESULTS_DIR'] ?? join(process.cwd(), 'test-results');
const surfaces = { light: ['#ffffff', '#1f2430'], dark: ['#1e1e2e', '#e6e9f5'] } as const;

test.describe('Member picture overview', () => {
  for (const [theme, [background, text]] of Object.entries(surfaces)) {
    test(`shows all 36 pictures on ${theme}`, async ({ page }) => {
      const rows = memberPictureSets.map(({ set, pictures }) => {
        const cells = pictures.map((picture, index) => {
          const colour = memberPictureColours[index % memberPictureColours.length];
          return `<figure>${draw(set, picture, colour)}<figcaption>${picture}</figcaption></figure>`;
        });
        return `<h2>${set}</h2><section>${cells.join('')}</section>`;
      });
      await page.setViewportSize({ width: 1240, height: 1000 });
      await page.setContent(`<style>
        body { margin: 24px; background: ${background}; color: ${text}; font: 14px sans-serif; }
        section { display: grid; grid-template-columns: repeat(6, 1fr); gap: 16px; }
        figure { margin: 0; text-align: center; }
        svg { display: block; width: 100%; border-radius: 12px; }
        figcaption { margin-top: 4px; }
      </style>${rows.join('')}`);

      const pictures = page.locator('svg');
      await expect(pictures).toHaveCount(36);
      const drawn = await pictures.evaluateAll((all) =>
        all.every((svg) => [...svg.querySelectorAll('path')].some((path) => path.getBBox().width > 0)));
      expect(drawn).toBe(true);
      mkdirSync(results, { recursive: true });
      await page.screenshot({ path: join(results, `member-pictures-${theme}.png`), fullPage: true });
    });
  }
});

test('shows the six default faces in all thirteen styles', async ({ page }) => {
  const faces = Object.entries(people.DEFAULT_FACES);
  const rows = people.STYLE_CHOICES.drawings.map(({ name }) => {
    const cells = faces.map(([, face]) =>
      `<td>${people.draw(face, { ...people.DEFAULT_STYLE, drawing: name })}</td>`);
    return `<tr><th scope="row">${name}</th>${cells.join('')}</tr>`;
  });
  const [background, text] = surfaces.light;
  await page.setViewportSize({ width: 1240, height: 1000 });
  await page.setContent(`<style>
    body { margin: 24px; background: ${background}; color: ${text}; font: 16px sans-serif; }
    th { padding-right: 16px; text-align: left; }
    svg { display: block; width: 168px; border-radius: 12px; }
  </style><table><tr><th></th>${faces.map(([role]) => `<th scope="col">${role}</th>`).join('')}</tr>${rows.join('')}</table>`);

  const pictures = page.locator('svg');
  await expect(pictures).toHaveCount(6 * 13);
  const drawn = await pictures.evaluateAll((all) =>
    all.every((svg) => [...svg.querySelectorAll('path')].some((path) => path.getBBox().width > 0)));
  expect(drawn).toBe(true);
  mkdirSync(results, { recursive: true });
  await page.screenshot({ path: join(results, 'member-pictures-people.png'), fullPage: true });
});
