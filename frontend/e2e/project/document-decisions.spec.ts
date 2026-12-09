import { expect, test, type Page, type TestInfo } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import type { DocumentDecisionEntry, WorkbenchListItem } from '../../src/app/models/project-docs.model';
import { setTheme } from '../helpers/theme';

const PROJECT = { id: 'PROJ-002', displayName: 'Agent Studio', shortCode: 'AGT', workspaceId: 'workspace',
  sourceType: 'local-folder', storageLocation: '/projects/studio', rootPath: '/projects/studio', urls: [] };
const MODEL: DocumentDecisionEntry[] = [
  { id: 'MC-D8', title: 'Export retention', question: 'How long should downloadable reports be available?',
    status: 'open', recommended: 'A', options: { A: '30 days', B: '90 days' } },
  { id: 'MC-D2', title: 'Delivery durability', question: 'How do hosts deliver usage during an outage?',
    status: 'assumed', assumedOption: 'A', options: { A: 'Persistent outbox and durable ACK' } },
  { id: 'MC-D1', title: 'Storage', question: 'Which store should own the call ledger?',
    status: 'decided', selectedOption: 'A', confirmedBy: 'Owner', options: { A: 'Task Server SQLite with a host outbox' } },
  { id: 'MC-D9', title: 'Coverage on the board',
    status: 'superseded', supersededBy: 'MC-D8', options: {} },
];
const CHECKS: DocumentDecisionEntry[] = [
  { id: 'AC-D4', title: 'Repository command contract', question: 'Which entry point owns the author checks?',
    status: 'assumed', assumedOption: 'A', options: { A: 'Named repository checks' } },
  { id: 'AC-D5', title: 'Admission guard', question: 'When should an author check wait for capacity?',
    status: 'assumed', assumedOption: 'A', options: { A: 'Protect the review reservation' } },
];

async function routes(page: Page) {
  const values = new Map([
    ['model-call-ledger', { title: 'Model call ledger', key: 'AGT-W3474', entries: structuredClone(MODEL), revision: 1 }],
    ['remote-author-checks', { title: 'Remote author checks', key: 'AGT-W3475', entries: structuredClone(CHECKS), revision: 1 }],
  ]);
  const item = (id: string): WorkbenchListItem => {
    const value = values.get(id)!;
    return {
      id, title: value.title, key: value.key, status: 'documented', valid: true, error: null,
      summary: 'Implementation and decisions for the document.', phase: null,
      entryPath: `docs/${id}/index.md`, entryFormat: 'markdown', updatedAtUtc: '2026-12-07T10:00:00Z', sourceTaskKeys: [],
      decisionEntries: value.entries, decisionRevision: String(value.revision),
      openDecisionCount: value.entries.filter(entry => entry.status === 'open').length,
      assumedDecisionCount: value.entries.filter(entry => entry.status === 'assumed').length,
    };
  };
  const writes: string[][] = [];
  await page.route('**/api/**', async route => {
    const { pathname } = new URL(route.request().url());
    const json = (body: unknown) => route.fulfill({ json: body });
    if (pathname.endsWith('/auth/status')) return json({ profile: 'local', authenticated: true });
    if (pathname === '/api/v1/projects' || pathname === '/api/projects') return json([PROJECT]);
    if (pathname === '/api/v1/workspaces')
      return json([{ id: 'workspace', displayName: 'Workspace', isDefault: true, projects: [PROJECT] }]);
    if (pathname === '/api/workbenches')
      return json({ count: values.size, items: [...values.keys()].map(id => ({
        projectName: PROJECT.displayName, workbench: item(id),
      })) });
    if (pathname.endsWith('/workbenches')) return json({ count: values.size, items: [...values.keys()].map(item) });
    const read = /\/workbenches\/([^/]+)$/.exec(pathname);
    if (read && values.has(read[1])) return json({ workbench: item(read[1]), html: '# Model call ledger',
      fingerprint: 'a'.repeat(64), workingTreeModified: false });
    const write = /\/dossiers\/([^/]+)\/decisions$/.exec(pathname);
    if (write) {
      const value = values.get(write[1])!;
      const body = route.request().postDataJSON();
      expect(body.action).toBe('confirm-assumed');
      expect(body.expectedRevision).toBe(String(value.revision));
      writes.push(body.decisionIds);
      value.entries = value.entries.map(entry => body.decisionIds.includes(entry.id)
        ? { ...entry, status: 'decided', selectedOption: entry.assumedOption, confirmedBy: 'Owner' } : entry);
      value.revision++;
      return json({ changed: true, revision: String(value.revision) });
    }
    if (pathname.endsWith('/reference-status')) return json({ items: [] });
    if (pathname === '/api/usage/cockpit') return json({ workspaceId: 'workspace', clis: [], cost: null });
    if (pathname.endsWith('/product-state')) return json({ documents: [], cards: [], files: [] });
    if (pathname.endsWith('/runner/status')) return json({ projects: {} });
    if (pathname.endsWith('/crash-recovery/pending')) return json({ pending: [] });
    return route.continue();
  });
  return writes;
}

async function capture(page: Page, info: TestInfo, file: string) {
  const root = process.env['JOB_RESULTS_DIR'] || info.outputDir;
  mkdirSync(root, { recursive: true });
  await page.screenshot({ path: join(root, file), animations: 'disabled' });
}

for (const theme of ['light', 'dark'] as const) {
  for (const [size, width, height] of [['desktop', 1440, 900], ['tablet', 1024, 840], ['phone', 390, 844]] as const) {
    test(`document decisions and confirmation queue in ${theme} at ${size}`, async ({ page }, info) => {
      const writes = await routes(page);
      const errors: string[] = [];
      page.on('pageerror', error => errors.push(error.message));
      page.on('console', message => {
        if (message.type() === 'error' && /(?:Error|NG\d{4}):/.test(message.text())) errors.push(message.text());
      });
      await page.setViewportSize({ width, height });
      await page.goto('/#/projects/agent-studio/workbenches/model-call-ledger');
      await setTheme(page, theme);
      await page.getByRole('button', { name: 'View decisions' }).click();
      const register = page.getByRole('region', { name: 'Decisions', exact: true });
      await expect(register.getByTestId('status-indicator')).toHaveText(['Open', 'Assumed', 'Decided', 'Superseded']);
      await expect(page.getByTestId('workbench-viewer-open-decisions')).toHaveText('1 open');
      await expect(page.getByTestId('workbench-viewer-assumed-decisions')).toHaveText('1 assumed');
      await capture(page, info, `decisions-${size}-${theme}.png`);

      await page.goto('/#/workbenches');
      await page.getByRole('button', { name: 'Waiting for me (3)' }).click();
      const queue = page.getByRole('region', { name: 'Waiting for me' });
      await expect(queue.getByRole('heading', { name: 'Model call ledger' })).toBeVisible();
      await expect(queue.getByRole('heading', { name: 'Remote author checks' })).toBeVisible();
      await queue.getByRole('button', { name: 'Select all' }).click();
      await expect(queue.getByRole('button', { name: 'Confirm selected (3)' })).toBeVisible();
      await queue.getByRole('checkbox', { name: 'Select AC-D5' }).uncheck();
      await queue.evaluate(element => element.parentElement?.scrollTo({ top: 0 }));
      await capture(page, info, `waiting-${size}-${theme}.png`);
      await queue.getByRole('button', { name: 'Confirm selected (2)' }).click();
      await expect(queue.getByRole('checkbox')).toHaveCount(1);
      expect(writes).toEqual([['MC-D2'], ['AC-D4']]);
      await queue.getByRole('button', { name: 'Confirm AC-D5' }).click();
      await expect(queue.getByText('No decisions are waiting for confirmation.')).toBeVisible();
      expect(writes).toEqual([['MC-D2'], ['AC-D4'], ['AC-D5']]);
      expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
      expect(errors).toEqual([]);
    });
  }
}
