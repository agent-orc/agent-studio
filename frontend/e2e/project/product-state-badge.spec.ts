import { expect, test } from '../fixtures/dev-backend';
import type { Page, TestInfo } from '@playwright/test';
import { spawnSync } from 'node:child_process';
import * as fs from 'node:fs';
import * as path from 'node:path';
import { setTheme } from '../helpers/theme';
import { openProjectDirectory } from '../helpers/studio-nav';

/**
 * AGT-4785: the product state on the document page header and the document
 * board, from the real backend over this repository. The deploys are reported
 * through the instance deploy record API, the same calls the deploy scripts
 * make (docs/operations/instance-deploy-records.md), at real commits of the
 * integration branch; every other fact (path history, VERSION, tags, the
 * model-call-ledger Dossier) is this repository's own.
 */
test.use({ serviceWorkers: 'block', viewport: { width: 1600, height: 900 } });

const DOCUMENT = 'model-call-ledger';
const PAGE = 'docs/model-call-ledger/index.html';
const DESCRIPTOR = 'docs/model-call-ledger/workbench.json';
const OTHER_PATHS = ['docs/start/README.md', 'AGENTS.md', 'VERSION'];

interface Entry {
  subject: string;
  state: string;
  changedAfterRelease: boolean;
  release: { version: string; productVersion: string | null } | null;
  environments: { name: string; state: string; release: { commitSha: string } | null }[];
}
interface ProductState {
  availability: string;
  branch: string | null;
  tip: string | null;
  environments: { id: string; currentRelease: { commitSha: string } | null }[];
  releases: { id: string; version: string; commitSha: string; productVersion: string | null;
    productTag: string | null; commitsAfterTag: number | null }[];
  documents: Entry[];
  paths: Entry[];
}

function evidencePath(testInfo: TestInfo, fileName: string): string {
  const jobResultsDir = process.env['JOB_RESULTS_DIR']?.trim();
  if (!jobResultsDir) return testInfo.outputPath(fileName);
  const resultsDir = path.resolve(jobResultsDir, 'product-state');
  fs.mkdirSync(resultsDir, { recursive: true });
  return path.join(resultsDir, fileName);
}

function git(cwd: string, ...args: string[]): string {
  const result = spawnSync('git', args, { cwd, encoding: 'utf8' });
  if (result.status !== 0) throw new Error(`git ${args.join(' ')}: ${result.stderr}`);
  return result.stdout.trim();
}

async function call<T>(url: string, init?: RequestInit): Promise<T> {
  const response = await fetch(url, { ...init, signal: AbortSignal.timeout(30_000) });
  const text = await response.text();
  expect(response.ok, `${init?.method ?? 'GET'} ${url}: ${response.status} ${text}`).toBe(true);
  return (text ? JSON.parse(text) : null) as T;
}

async function quietBootProbes(page: Page): Promise<void> {
  // Provider model discovery may start a slow CLI; it is not part of this surface.
  await page.route(/\/api\/cli\/[^/]+\/models$/, route =>
    route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ models: [], source: 'e2e' }) }));
  await page.route('**/api/crash-recovery/pending', route =>
    route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ pending: [] }) }));
}

test('the document page and the document board show the product state from real delivery facts', async ({ page, devBackend }, testInfo) => {
  test.setTimeout(300_000);
  const base = devBackend.baseUrl;
  const watchPaths = await call<{ name: string }[]>(`${base}/api/watch-paths`);
  let project: string | null = null;
  for (const candidate of watchPaths) {
    const response = await fetch(`${base}/api/projects/${encodeURIComponent(candidate.name)}/workbenches?history=true`);
    if (!response.ok) continue;
    const catalogue = await response.json() as { items?: { id: string }[] };
    if (catalogue.items?.some(item => item.id === DOCUMENT)) { project = candidate.name; break; }
  }
  expect(project, 'The real backend must expose this repository and its model-call-ledger Dossier.').toBeTruthy();

  // Two deploys of the Studio itself: the commit before the document's last
  // change, then that last change, which is live afterwards.
  const repo = devBackend.workspace;
  const live = git(repo, 'log', '-1', '--format=%H', 'develop', '--', PAGE, DESCRIPTOR);
  const before = git(repo, 'rev-parse', `${live}^`);
  // Local mutations name a registered client; the reporter token then authorises the deploy reports.
  const client = await call<{ id: string }>(`${base}/api/clients/register`, {
    method: 'POST', headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ displayName: `product-state-e2e-${Date.now().toString(36)}` }),
  });
  const token = await call<{ secret: string }>(`${base}/api/instance/deploy/reporter-tokens`, {
    method: 'POST', headers: { 'content-type': 'application/json', 'x-client-id': client.id },
    body: JSON.stringify({ name: 'product-state-e2e' }),
  });
  const reporter = {
    'content-type': 'application/json', 'x-client-id': client.id, authorization: `Bearer ${token.secret}`,
  };
  // PROJ-002 integrates on develop; the isolated project would otherwise read the repository default branch.
  await call(`${base}/api/projects/${encodeURIComponent(project!)}/integration-branch`, {
    method: 'PUT', headers: { 'content-type': 'application/json', 'x-client-id': client.id },
    body: JSON.stringify({ branch: 'develop' }),
  });
  const stamp = Date.now().toString(36);
  for (const [index, commit] of [before, live].entries()) {
    const runId = `e2e-${stamp}-${index + 1}`;
    const runs = `${base}/api/instance/deploy/runs`;
    await call(runs, { method: 'POST', headers: reporter,
      body: JSON.stringify({ runId, targetCommit: commit, version: `2026.12.08.${index + 1}` }) });
    for (const state of ['running', 'succeeded'])
      await call(`${runs}/${runId}/steps/server_switch`, { method: 'PUT', headers: reporter, body: JSON.stringify({ state }) });
    await call(`${runs}/${runId}/finish`, { method: 'POST', headers: reporter, body: JSON.stringify({ outcome: 'succeeded' }) });
  }

  const query = `${base}/api/product-state?project=${encodeURIComponent(project!)}&documents=${DOCUMENT}`
    + `&paths=${[PAGE, DESCRIPTOR, ...OTHER_PATHS].join(',')}&releases=true`;
  let facts: ProductState | null = null;
  await expect.poll(async () => {
    facts = await call<ProductState>(query);
    return facts.availability !== 'warming'
      && facts.environments.some(environment => environment.currentRelease?.commitSha === live);
  }, { timeout: 120_000, intervals: [1_000, 2_000, 5_000] }).toBe(true);
  fs.writeFileSync(evidencePath(testInfo, 'product-state-model-call-ledger.json'), JSON.stringify(facts, null, 2));
  expect(facts!.branch).toBe('develop');
  const version = git(repo, 'show', `${live}:VERSION`);
  const document = facts!.documents[0];
  expect(document.state).toBe('live');
  expect(document.release?.productVersion).toBe(version);
  const descriptor = facts!.paths.find(entry => entry.subject === DESCRIPTOR)!;
  expect(descriptor.environments.find(environment => environment.state === 'live')?.release?.commitSha).toBe(live);
  expect(facts!.releases.filter(release => release.commitSha === live || release.commitSha === before)
    .map(release => release.productVersion)).toEqual([version, version]);

  await quietBootProbes(page);
  await page.goto('/', { waitUntil: 'domcontentloaded', timeout: 60_000 });
  await page.addStyleTag({ content: '[data-testid="offline-banner"] { display: none !important; }' });
  const close = page.locator('app-orchestrator-side-sheet [data-testid="sidesheet-close"]');
  if (await close.isVisible()) await close.click({ force: true });
  await openProjectDirectory(page);
  const projectRow = page.getByTestId(`studio-explorer-project-${project}`);
  await expect(projectRow).toBeVisible();
  if (await projectRow.getAttribute('aria-expanded') === 'false') await projectRow.click();
  await page.getByTestId(`studio-explorer-project-workbenches-${project}`).click();

  const label = `Live on Production · ${version}`;
  const card = page.getByTestId(`workbench-overview-item-${project}-${DOCUMENT}`);
  const boardBadge = page.getByTestId(`workbench-overview-product-state-${project}-${DOCUMENT}`);
  await expect(boardBadge).toHaveText(label, { timeout: 60_000 });
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await card.scrollIntoViewIfNeeded();
    await card.screenshot({ path: evidencePath(testInfo, `board-card-${DOCUMENT}-${theme}.png`) });
  }

  await card.getByRole('button', { name: 'Open full view' }).click();
  const header = page.getByTestId('workbench-viewer-header');
  const headerBadge = page.getByTestId('workbench-viewer-product-state');
  await expect(headerBadge).toHaveText(label, { timeout: 60_000 });
  await expect(header.getByTestId('workbench-viewer-title')).toHaveText('Model call ledger');
  for (const theme of ['light', 'dark'] as const) {
    await page.emulateMedia({ colorScheme: theme });
    await setTheme(page, theme);
    await page.mouse.move(0, 0);
    await header.screenshot({ path: evidencePath(testInfo, `header-${DOCUMENT}-${theme}.png`) });
    await headerBadge.focus();
    const tooltip = page.locator('.app-tooltip-overlay');
    await expect(tooltip).toContainText(`Production: live since`);
    await expect(tooltip).toContainText(`= ${version}`);
    await page.screenshot({ path: evidencePath(testInfo, `header-${DOCUMENT}-tooltip-${theme}.png`) });
    await headerBadge.blur();
  }
  // The crowded 1280 px row shortens the title, never the product state.
  await page.setViewportSize({ width: 1280, height: 800 });
  await page.emulateMedia({ colorScheme: 'light' });
  await setTheme(page, 'light');
  await expect(headerBadge).toHaveText(label);
  const truncated = await headerBadge.evaluate(element => {
    const text = element.querySelector('.status-indicator__label') as HTMLElement;
    return text.scrollWidth > text.clientWidth;
  });
  expect(truncated).toBe(false);
  await header.screenshot({ path: evidencePath(testInfo, `header-${DOCUMENT}-1280-light.png`) });
});
