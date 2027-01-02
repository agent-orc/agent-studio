import { join } from 'node:path';
import type { Page, Route } from '@playwright/test';
import { test, expect } from '../fixtures/dev-backend';
import { api } from '../helpers/api';
import { openPane } from '../helpers/task-panes';
import { setTheme } from '../helpers/theme';

test.setTimeout(180_000);

const evidence = process.env['JOB_RESULTS_DIR'];

/**
 * AGT-4727: a card whose brief check found problems shows the count on the
 * board card and the findings in the card detail, and "Run anyway" sends the
 * operator's reason. The e2e backend runs without the brief check
 * (BriefCheck__Enabled=false), so the spec projects the record onto the real
 * board and overview reads; the run-anyway request is answered here.
 */
const FINDINGS = {
  status: 'findings',
  hash: 'fixture',
  updatedAt: '2026-12-08T09:00:00Z',
  checkedAt: '2026-12-08T09:00:00Z',
  cliType: 'codex',
  model: 'gpt-6.2-sol',
  thinkingLevel: 'medium',
  guideVersion: '1.0.0',
  costUsd: 0.004,
  findings: [
    {
      item: '3',
      quote: 'Use the column layout described in the cost concept AGT-4500.',
      proposal: 'Write the CSV column names and their order directly in Do.',
    },
    {
      item: '4',
      quote: 'The Excel export follows in a later card.',
      proposal: 'Name the follow-up card by its key, or as "card to be created" with its title.',
    },
    {
      item: '5',
      quote: 'The export runs as a background job and the route answers 202 Accepted within 100 ms.',
      proposal: 'Align Acceptance with Do step 3: the route returns the CSV in the same request with 200 OK.',
    },
  ],
};

function inject(node: unknown, id: string, record: Record<string, unknown>): void {
  if (Array.isArray(node)) {
    for (const item of node) inject(item, id, record);
    return;
  }
  if (!node || typeof node !== 'object') return;
  const object = node as Record<string, unknown>;
  if (object['id'] === id && 'state' in object) object['briefCheck'] = record;
  for (const value of Object.values(object)) inject(value, id, record);
}

async function project(route: Route, id: string, record: Record<string, unknown>, field?: string): Promise<void> {
  const response = await route.fetch();
  if (!response.ok() || !(response.headers()['content-type'] ?? '').includes('json')) {
    await route.fulfill({ response });
    return;
  }
  const body = await response.json();
  if (field && body?.[field]) body[field].briefCheck = record;
  else inject(body, id, record);
  // The rewritten body is sent uncompressed, so the original encoding headers must go.
  const headers = Object.fromEntries(Object.entries(response.headers())
    .filter(([name]) => !['content-encoding', 'content-length'].includes(name.toLowerCase())));
  await route.fulfill({ status: response.status(), headers, json: body });
}

async function screenshot(page: Page, name: string, target: ReturnType<Page['getByTestId']>): Promise<void> {
  if (!evidence) return;
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await target.screenshot({ path: join(evidence, `${name}-${theme}.png`) });
  }
}

test('brief check findings show on the board card and in the detail, and run anyway sends the reason', async ({ page, devBackend }) => {
  void devBackend;
  const [watchPath] = await api<Array<{ name: string; path: string }>>('/api/watch-paths');
  const id = `e2e-brief-check-${Date.now()}`;
  const title = `Brief check fixture ${id.slice(-6)}`;
  await api('/api/tasks', {
    method: 'POST',
    body: JSON.stringify({
      id, title, watchPath: watchPath.path, agent: 'codex', cliType: 'codex', mode: 'coding',
      targetState: '1-preparation', fixture: false,
      summary: 'Adds a CSV export of the cost table so operators can analyse costs in a spreadsheet.',
      promptMarkdown: '## Goal\n\nOperators can download the cost table as a CSV file.',
    }),
  });

  try {
    const boardRecord = { status: 'findings', findingCount: FINDINGS.findings.length };
    await page.route('**/api/v1/studio/board**', (route) => project(route, id, boardRecord));
    await page.route('**/api/tasks/grouped**', (route) => project(route, id, boardRecord));
    // The detail reads the card through the full task read or the overview resource.
    await page.route(new RegExp(`/api/v1/projects/[^/]+/tasks/${id}(\\?|$)`), (route) => project(route, id, FINDINGS));
    await page.route(new RegExp(`/api/tasks/${id}/details/overview`), (route) => project(route, id, FINDINGS, 'data'));
    let released: unknown = null;
    await page.route(new RegExp(`/api/tasks/${id}/brief-check/run-anyway`), async (route) => {
      released = route.request().postDataJSON();
      await route.fulfill({ json: { briefCheck: { ...FINDINGS, status: 'released', actor: 'human:owner' } } });
    });

    await page.setViewportSize({ width: 1440, height: 900 });
    await page.goto('/');
    const card = page.getByTestId('task-card').filter({ hasText: title });
    const chip = card.getByTestId('task-card-brief-check');
    await expect(chip).toContainText('3 brief findings');
    await screenshot(page, 'brief-check-board-card', card);

    await page.goto(`/?job=${encodeURIComponent(id)}&watchPath=${encodeURIComponent(watchPath.path)}`);
    await openPane(page, 'brief', 30_000);
    const panel = page.getByTestId('brief-check-panel');
    await expect(panel).toBeVisible({ timeout: 30_000 });
    await expect(page.getByTestId('brief-check-state')).toContainText('Has gaps');
    const findings = page.getByTestId('brief-check-findings').locator('li');
    await expect(findings).toHaveCount(3);
    await expect(findings.first()).toContainText('Checklist item 3');
    await expect(findings.nth(1)).toContainText('Name the follow-up card by its key');
    await expect(page.getByTestId('brief-check-meta')).toContainText('gpt-6.2-sol (medium) · $0.0040');
    await screenshot(page, 'brief-check-detail-panel', panel);

    await page.getByTestId('brief-check-reason').fill('The layout is in the repository.');
    await page.getByTestId('brief-check-run-anyway').click();
    await expect.poll(() => released).toEqual({ reason: 'The layout is in the repository.' });
  } finally {
    await api(`/api/tasks/${encodeURIComponent(id)}?watchPath=${encodeURIComponent(watchPath.path)}`, { method: 'DELETE' })
      .catch(() => undefined);
  }
});
