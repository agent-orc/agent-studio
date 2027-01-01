import { expect, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import * as path from 'node:path';

/**
 * AGT-4756: Dossier slice and decision ids in card text are links.
 *
 * The spec injects card markup the way the Dossier chip spec does, so it runs
 * the real host hydrator, the real link component and its tooltip against a
 * mocked resolver, without depending on a seeded repository. The text is the
 * one from AGT-4019 that motivated the card.
 */
const results = process.env.JOB_RESULTS_DIR
  || path.resolve('test-results', 'dossier-item-links');

const INDEX = {
  projectName: 'Agent Studio',
  prefixes: { ES: 'operator-elevated-session' },
  ambiguousPrefixes: [],
  dossiers: [{
    id: 'operator-elevated-session', key: 'AGT-W3466', title: 'Elevated operator session from the terminal',
    status: 'decided', entryPath: 'docs/operator-elevated-session/index.html', prefixes: ['ES'],
    slices: [
      { id: 'ES-3', index: 2, title: 'Terminal sign-in confirmed with step-up',
        card: { key: 'AGT-4017', id: 'agt-4017', watchPath: '/ws', title: 'Terminal sign-in', state: '5-completed' } },
      { id: 'ES-4', index: 3, title: 'Proof-of-possession binding',
        card: { key: 'AGT-4018', id: 'agt-4018', watchPath: '/ws', title: 'Proof of possession', state: '3-progress' } },
      { id: 'ES-6', index: 5, title: 'Lifetime chosen at sign-in', card: null },
      { id: 'ES-8', index: 7, title: 'Batch confirmation in Needs you', card: null },
    ],
  }],
};

const DECISIONS = [
  { code: 'ES-D12', prefix: 'ES', number: 12, label: 'ES-D12 · Operator-role API tokens', anchor: 'd12',
    status: 'decided', chosenOption: 'Option A', chosenBy: 'recommendation' },
  { code: 'ES-D13', prefix: 'ES', number: 13, label: 'ES-D13 · Direct edits of Studio state', anchor: 'd13',
    status: 'superseded', chosenOption: 'Option A', chosenBy: 'operator' },
];

const DOCUMENT = `
  <main data-dossier-item-project="Agent Studio"
        style="width:900px;margin:48px auto;padding:32px;background:var(--studio-bg-elevated);
               border:1px solid var(--studio-border);border-radius:12px;color:var(--studio-fg);
               font:15px system-ui">
    <p data-dossier-item-scope="Agent Studio" style="margin:0 0 16px">
      Retire operator-role API tokens for Dossier AGT-W3466 once ES-6 is live.</p>
    <cac-markdown>
      <h2>Retire operator-role API tokens and flag direct edits</h2>
      <p>Dependencies: ES-3, ES-4, ES-6, ES-8. Decisions ES-D12 option A and ES-D13 option A.</p>
      <p>Unknown XX-3 and an undeclared ES-99 stay text, as does <code>ES-3</code> in code.</p>
      <pre><code>ES-D12</code></pre>
    </cac-markdown>
  </main>`;

test.beforeEach(async ({ page }) => {
  mkdirSync(results, { recursive: true });
  await page.route('**/api/**', route => route.fulfill({ contentType: 'application/json', body: '[]' }));
  await page.route('**/api/projects/*/dossier-item-references', route => route.fulfill({
    contentType: 'application/json', body: JSON.stringify(INDEX),
  }));
  await page.route('**/api/projects/*/workbenches/*/decision-references', route => route.fulfill({
    contentType: 'application/json', body: JSON.stringify(DECISIONS),
  }));
  await page.goto('/');
  await page.locator('app-root').waitFor({ state: 'attached' });
});

async function render(page: Page, theme: 'light' | 'dark'): Promise<void> {
  await page.evaluate(([html, mode]) => {
    if (mode === 'light') document.documentElement.dataset['studioTheme'] = 'light';
    else delete document.documentElement.dataset['studioTheme'];
    document.body.innerHTML = html;
  }, [DOCUMENT, theme] as const);
}

test('AGT-4019 text links its slices to cards and its decisions to Dossier anchors', async ({ page }) => {
  await render(page, 'light');
  const markdown = page.locator('cac-markdown');
  const links = markdown.getByTestId('dossier-item-link');

  await expect(links).toHaveText(['ES-3', 'ES-4', 'ES-6', 'ES-8', 'ES-D12', 'ES-D13']);
  await expect(markdown.getByRole('link', { name: 'Open card AGT-4017 for planned card ES-3: Terminal sign-in confirmed with step-up' }))
    .toHaveAttribute('href', '#task:AGT-4017');
  await expect(markdown.getByRole('link', { name: 'Open planned card ES-6 in Dossier AGT-W3466' }))
    .toHaveAttribute('data-target', 'operator-elevated-session#implementation');
  await expect(markdown.getByRole('link', { name: 'Open decision ES-D12 in Dossier AGT-W3466' }))
    .toHaveAttribute('data-target', 'operator-elevated-session#d12');
  await expect(markdown.getByRole('link', { name: 'Open decision ES-D13 in Dossier AGT-W3466' }))
    .toHaveAttribute('href', /\/workbenches\/operator-elevated-session$/);

  // Unknown ids, undeclared slices and code stay plain.
  await expect(markdown.locator('p code')).toHaveText('ES-3');
  await expect(markdown.locator('pre code')).toHaveText('ES-D12');
  await expect(markdown.locator('p').nth(1).getByTestId('dossier-item-link')).toHaveCount(0);

  // The summary scope links the Dossier key and the slice.
  const summary = page.locator('[data-dossier-item-scope]');
  await expect(summary.getByTestId('dossier-item-link')).toHaveText(['AGT-W3466', 'ES-6']);

  await markdown.getByRole('link', { name: /Open decision ES-D13/ }).hover();
  const tooltip = page.getByTestId('dossier-item-link-tooltip');
  await expect(tooltip).toContainText('Chosen: Option A (chosen by the operator)');
  await expect(tooltip).toContainText('Status: Superseded');

  await page.screenshot({ path: path.join(results, 'dossier-item-links--light.png'), fullPage: true });
});

test('the slice tooltip names the card and its lane in the dark theme', async ({ page }) => {
  await render(page, 'dark');
  const slice = page.locator('cac-markdown').getByRole('link', { name: /Open card AGT-4018/ });
  await slice.hover();

  const tooltip = page.getByTestId('dossier-item-link-tooltip');
  await expect(tooltip).toContainText('Planned card ES-4: Proof-of-possession binding');
  await expect(tooltip).toContainText('Card AGT-4018: Proof of possession');
  await expect(tooltip).toContainText('Dossier AGT-W3466');

  await page.screenshot({ path: path.join(results, 'dossier-item-links--dark.png'), fullPage: true });
});
