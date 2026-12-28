import { test, expect, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { api } from '../helpers/api';
import { createJob, getJob, moveJob } from '../helpers/jobs';
import { setTheme } from '../helpers/theme';
import { openAreaView } from '../helpers/studio-nav';

/**
 * AGT-3576: one header entry answers "what needs me".
 *
 * Attention shortcuts show occurrence facts from the operator stream. The
 * rows are grouped by the decision-event classes of the operator stream and
 * each offers one action. A human review card opens from the list without
 * scrolling the board. Covered at 1280 and 390 px in light and dark themes.
 */

const SHOT_DIR = process.env.JOB_RESULTS_DIR ?? '../results/operator-attention';
const VIEWPORTS = [
  { name: 'desktop', width: 1280, height: 800 },
  { name: 'phone', width: 390, height: 844 },
] as const;

interface WatchPath { path: string; name?: string }

/** Human review is a protected lane: a code-free concept card reaches it from Ready. */
async function plantReviewCard(watchPath: string, title: string): Promise<{ id: string }> {
  const created = await createJob({
    title, watchPath, targetState: '2-ready', mode: 'concept', requiresIntegration: false, fixture: false,
  });
  await expect.poll(() => getJob(created.id, watchPath).then(() => true, () => false), { timeout: 10_000 }).toBe(true);
  await api(`/api/tasks/${encodeURIComponent(created.id)}/concept-dossier?watchPath=${encodeURIComponent(watchPath)}`, {
    method: 'POST',
    body: JSON.stringify({ noDossierNeeded: true, reason: 'Code-free end-to-end fixture.' }),
  });
  await moveJob(created.id, watchPath, '5-human-review');
  return created;
}

async function gotoStudio(page: Page): Promise<void> {
  await page.goto('/', { waitUntil: 'domcontentloaded', timeout: 120_000 });
  await expect(page.getByTestId('studio-attention-trigger')).toBeVisible({ timeout: 120_000 });
}

async function openShortcuts(page: Page): Promise<void> {
  await page.getByTestId('studio-attention-trigger').click();
  await page.getByRole('button', { name: 'Attention shortcuts' }).click();
}

/** Reconciles the shortcut groups with their own rows and the header notice badge. */
async function openAndReconcile(page: Page): Promise<number> {
  await openShortcuts(page);
  const list = page.getByTestId('studio-attention-list');
  await expect(list).toBeVisible();
  let total = 0;
  await expect.poll(async () => {
    const counts = await list.evaluate(dialog =>
      [['Decisions', null], ['Notices', 'studio-attention-notice-count']].map(([name, id]) => {
        const badge = id ? document.querySelector(`[data-testid="${id}"]`) : null;
        const section = dialog.querySelector(`section[aria-label="${name}"]`);
        const rows = section?.querySelectorAll('[data-testid="attention-row"]').length ?? 0;
        const groups = Array.from(section?.querySelectorAll('[data-testid="attention-count-in-group"]') ?? [])
          .reduce((sum, group) => sum + Number(group.textContent), 0);
        return { header: badge ? Number(badge.textContent) : id ? -1 : rows, rows, groups };
      }));
    total = counts.reduce((sum, section) => sum + section.rows, 0);
    return counts.every(section => section.header === section.rows && section.rows === section.groups);
  }).toBe(true);
  return total;
}

async function screenshot(page: Page, name: string): Promise<void> {
  mkdirSync(SHOT_DIR, { recursive: true });
  await page.screenshot({ path: join(SHOT_DIR, `${name}.png`), animations: 'disabled', timeout: 60_000 });
}

test.describe('Operator attention list', () => {
  test('coverage survives failed polls, recovers, and ages retained and new rows while open', async ({ page }) => {
    test.setTimeout(300_000);
    const start = Date.now();
    await page.clock.install({ time: start });
    let fail = true;
    let items: object[] = [];
    let backupFail = false;
    let backupState = 'ok';
    await page.route('**/api/workbenches*', route => route.fulfill({ json: { items: [] } }));
    await page.route('**/api/v1/management/credential-inventory', route => route.fulfill({
      json: { generatedAt: new Date(start).toISOString(), items: [] },
    }));
    await page.route('**/api/operator/backups', route => route.fulfill(backupFail
      ? { status: 503, json: {} }
      : { json: { state: backupState, stale: false, generatedAt: new Date(start).toISOString(),
        warnings: [], backups: [], offHost: {} } }));
    await page.route('**/api/operator/attention', route => route.fulfill(fail
      ? { status: 503, json: {} } : { json: { items, count: items.length } }));
    await gotoStudio(page);
    const trigger = page.getByTestId('studio-attention-trigger');
    await expect(trigger).toHaveAccessibleName(/Partial coverage/);
    await expect(page.getByTestId('attention-trigger-coverage')).toHaveText('Partial');
    await expect(page.getByTestId('studio-attention-trigger')).not.toHaveAccessibleName(/Other decisions/);
    await openShortcuts(page);
    await expect(page.getByTestId('attention-list-coverage')).toContainText('Attention: unavailable');
    await expect(page.getByTestId('attention-list-empty')).toHaveCount(0);
    await expect(page.getByTestId('attention-row')).toHaveCount(0);
    for (const viewport of VIEWPORTS) {
      await page.setViewportSize(viewport);
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await screenshot(page, `attention-unavailable-${viewport.width}-${theme}--mocked`);
        await page.keyboard.press('Escape');
        await screenshot(page, `attention-partial-trigger-${viewport.width}-${theme}--mocked`);
        await openShortcuts(page);
        await expect(page.getByTestId('attention-list-coverage')).toBeVisible();
      }
    }
    await page.keyboard.press('Escape');
    fail = false;
    await openShortcuts(page);
    await expect(page.getByTestId('attention-list-empty')).toBeVisible();
    await expect(trigger).toHaveAccessibleName(/Nothing needs you/);
    await screenshot(page, 'attention-clear-390-dark--mocked');
    await page.keyboard.press('Escape');
    // A failed read after an empty successful snapshot is still incomplete.
    fail = true;
    await openShortcuts(page);
    await expect(page.getByTestId('attention-list-coverage')).toContainText('Attention: stale');
    await expect(page.getByTestId('studio-attention-trigger')).not.toHaveAccessibleName(/Other decisions/);
    await expect(page.getByTestId('attention-list-empty')).toHaveCount(0);
    await page.keyboard.press('Escape');
    const fact = (id: string, observedAt: number) => ({ id, type: 'decision-card.opened',
      project: 'alpha', cardKey: id, cards: [id], title: `Decision ${id}`, reason: 'Choose the storage location.',
      observedAt: new Date(observedAt).toISOString(), suggestedOperations: [] });
    fail = false;
    backupState = 'disabled';
    const ageStart = await page.evaluate(() => Date.now());
    items = [fact('AGT-9001', ageStart)];
    await openAndReconcile(page);
    await page.keyboard.press('Escape');
    fail = true;
    backupFail = true;
    await openAndReconcile(page);
    await expect(page.getByTestId('attention-list-coverage')).toContainText('Backups: stale');
    await expect(page.getByTestId('studio-attention-trigger')).toHaveAccessibleName(/Other decisions 1 Notices/);
    await expect(page.getByTestId('attention-group-installation')).toContainText('Backups off');
    for (const viewport of VIEWPORTS) {
      await page.setViewportSize(viewport);
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await expect(page.getByTestId('attention-row')).toHaveCount(2);
        expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
        await screenshot(page, `attention-stale-${viewport.width}-${theme}--mocked`);
      }
    }
    await page.clock.fastForward(ageStart + 125_000 - await page.evaluate(() => Date.now()));
    const retained = page.getByTestId('attention-row').filter({ hasText: 'AGT-9001' });
    await expect(retained.getByTestId('attention-row-age')).toHaveText('2 min');
    const addedAt = await page.evaluate(() => Date.now());
    items = [fact('AGT-9001', ageStart), fact('AGT-9002', addedAt)];
    fail = false;
    backupFail = false;
    backupState = 'ok';
    await page.clock.fastForward(15_000);
    const added = page.getByTestId('attention-row').filter({ hasText: 'AGT-9002' });
    await expect(added.getByTestId('attention-row-age')).toHaveText('just now');
    await page.clock.fastForward(60_000);
    await expect(added.getByTestId('attention-row-age')).toHaveText('1 min');
    await expect(retained.getByTestId('attention-row-age')).toHaveText('3 min');
    await expect(page.getByTestId('attention-list-coverage')).toHaveCount(0);
    await page.keyboard.press('Escape');
    await expect(page.getByTestId('studio-attention-list')).toBeHidden();
  });

  test('backup action opens installation Operations and scrolls to the backup block', async ({ page }) => {
    test.setTimeout(120_000);
    await page.route('**/api/workbenches*', route => route.fulfill({ json: { items: [] } }));
    await page.route('**/api/operator/attention', route => route.fulfill({ json: { items: [], count: 0 } }));
    await page.route('**/api/operator/backups', route => route.fulfill({ json: {
      state: 'disabled', stale: false, generatedAt: new Date().toISOString(), warnings: [], backups: [], offHost: {},
    } }));
    // Hold the real Security response so its later expansion cannot be hidden by a fast read.
    let releaseSecurity!: () => void;
    const securityReady = new Promise<void>(resolve => { releaseSecurity = resolve; });
    await page.route('**/api/security/posture', async route => {
      const response = await route.fetch();
      await securityReady;
      await route.fulfill({ response });
    });
    await gotoStudio(page);
    for (const viewport of VIEWPORTS) {
      await page.setViewportSize(viewport);
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await openAndReconcile(page);
        await page.getByTestId('attention-row').filter({ hasText: 'Backups off' })
          .getByTestId('attention-row-action').click();
        await expect(page).toHaveURL(/workspace\/settings\/operations/);
        const panel = page.getByTestId('operations-backups');
        await expect(panel).toBeVisible();
        await expect(page.getByTestId('operations-backups-state')).toBeVisible();
        releaseSecurity();
        await expect(page.getByTestId('operations-security-summary')).toBeVisible();
        await expect(page.getByRole('heading', { name: 'Installation backups', exact: true })).toBeInViewport();
        await screenshot(page, `attention-backup-destination-${viewport.width}-${theme}--mocked`);
      }
    }
  });

  test('shows an open environment incident first with its two destinations in both themes and on a phone', async ({ page }) => {
    const [watch] = await api<WatchPath[]>('/api/watch-paths?includeFixtures=true');
    const project = watch.name ?? 'alpha';
    const incident = {
      id: `environment.incident-open|${project}|production/20261116`, type: 'environment.incident-open',
      project, cardKey: 'health-production-1', cards: ['health-production-1'],
      title: `${project} · Production incident`, reason: 'Production since 2026-11-16 01:00 UTC: http: HTTP 503',
      observedAt: '2026-11-16T01:00:00Z', suggestedOperations: ['card.inspect'], evidence: [],
    };
    await page.route('**/api/operator/attention', route => route.fulfill({ json: { items: [incident], count: 1 } }));
    await gotoStudio(page);
    for (const { name, width, height } of VIEWPORTS) {
      await page.setViewportSize({ width, height });
      for (const theme of (name === 'desktop' ? ['light', 'dark'] : ['light']) as ('light' | 'dark')[]) {
        await setTheme(page, theme);
        await openShortcuts(page);
        const row = page.getByTestId('attention-group-incident').getByTestId('attention-row');
        await expect(row).toContainText('Production since 2026-11-16 01:00 UTC');
        await expect(row).toContainText('HTTP 503');
        await expect(row.getByTestId('attention-row-action')).toHaveText('Open incident card');
        await expect(row.getByTestId('attention-open-operations')).toBeVisible();
        await screenshot(page, `incident-${name}-${theme}--mocked`);
        await page.getByTestId('studio-attention-list').getByRole('button', { name: 'Close' }).click();
      }
    }
    await openShortcuts(page);
    await page.getByTestId('attention-open-operations').click();
    await expect(page).toHaveURL(/\/projects\/[^/]+\/operations/);
  });

  test('overlap starvation names both cards and permits Run anyway from Needs you', async ({ page }) => {
    const item = { id: 'dispatch.overlap-starved|Agent Studio/AGT-3988|comparison', type: 'dispatch.overlap-starved',
      project: 'Agent Studio', cardKey: 'AGT-3988', cards: ['AGT-3988', 'AGT-3481'],
      reason: 'AGT-3988 waits for AGT-3481 on backend/Features/Runner/ProjectRunner.cs. Only scope overlap prevents dispatch while slots are free.',
      observedAt: '2026-11-24T03:26:04Z', suggestedOperations: ['dispatch.run-anyway', 'card.inspect'], evidence: [] };
    let permitted = false;
    let fail = true;
    await page.route('**/api/operator/attention', route => route.fulfill({ json: { items: permitted ? [] : [item], count: permitted ? 0 : 1 } }));
    await page.route('**/api/projects/Agent%20Studio/dispatch/run-anyway', route => {
      expect(route.request().method()).toBe('POST');
      expect(route.request().postDataJSON()).toEqual({ fact: item.id });
      if (fail) return route.fulfill({ status: 409, json: { error: 'Comparison changed.' } });
      permitted = true;
      return route.fulfill({ json: { permitted: true, expiresInMinutes: 10 } });
    });
    await page.route('**/api/workbenches*', route => route.fulfill({ json: { items: [] } }));
    await gotoStudio(page);
    for (const { name, width, height } of VIEWPORTS) {
      await page.setViewportSize({ width, height });
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await openAndReconcile(page);
        const row = page.getByTestId('attention-group-overlap').getByTestId('attention-row');
        await expect(row).toContainText('AGT-3988 waits for AGT-3481');
        await expect(row.getByTestId('attention-run-anyway')).toBeEnabled();
        await row.scrollIntoViewIfNeeded();
        await screenshot(page, `overlap-${name}-${theme}--mocked`);
        await page.getByTestId('studio-attention-list').getByRole('button', { name: 'Close' }).click();
      }
    }
    await openAndReconcile(page);
    await page.getByTestId('attention-run-anyway').click();
    await expect(page.getByTestId('attention-overlap-error')).toBeVisible();
    await expect(page.getByTestId('attention-run-anyway')).toBeEnabled();
    fail = false;
    await page.getByTestId('attention-run-anyway').click();
    await expect(page.getByTestId('attention-group-overlap')).toHaveCount(0);
  });

  test('disk pressure appears in Needs you with a host action', async ({ page }) => {
    await page.route('**/api/host/filesystems', route => route.fulfill({ json: {
      host: 'studio-api', observedAt: new Date().toISOString(), level: 'healthy', reason: 'Healthy', filesystems: [],
      remoteHosts: [{ id: 'gate-ssh:gate-host', host: 'gate-host', observedAt: new Date().toISOString(),
        level: 'critical', reason: 'Gate disk is critical; admission paused.',
        filesystems: [{ purpose: 'gate work', path: '/srv/gates', freeBytes: 6 * 1073741824, totalBytes: 246 * 1073741824 }] }],
    } }));
    const item = { id: 'host.disk-pressure|review-01', type: 'host.disk-pressure', project: null,
      cardKey: null, cards: [], title: 'Host review-01 disk space low',
      reason: 'Host review-01: review work file system at / is critical: 6.5 GiB free (2.6%). New work is paused.',
      observedAt: new Date().toISOString(), suggestedOperations: ['stalls.inspect'], evidence: [] };
    await page.route('**/api/operator/attention', route => route.fulfill({ json: { items: [item], count: 1 } }));
    await gotoStudio(page);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await openAndReconcile(page);
      const row = page.getByTestId('attention-group-disk').getByTestId('attention-row');
      await expect(row).toContainText('6.5 GiB free');
      await expect(row).toContainText('New work is paused');
      await expect(row.getByTestId('attention-row-action')).toHaveText('Open hosts');
      await row.scrollIntoViewIfNeeded();
      await screenshot(page, `disk-pressure-desktop-${theme}--mocked`);
      await page.getByTestId('studio-attention-list').getByRole('button', { name: 'Close' }).click();
    }
    await openAndReconcile(page);
    await page.getByTestId('attention-group-disk').getByTestId('attention-row-action').click();
    await expect(page).toHaveURL(/environment/);
    await page.getByTestId('remote-host-primary-row').filter({ hasText: 'gate-host' }).click();
    const load = page.getByTestId('remote-host-detail-toggle-load');
    if (await load.getAttribute('aria-expanded') !== 'true') await load.click();
    const disks = page.getByTestId('remote-host-filesystems');
    await expect(disks).toContainText('/srv/gates');
    await expect(disks).toContainText('free of');
    await disks.scrollIntoViewIfNeeded();
    await screenshot(page, 'gate-disk-operations-dark--mocked');
  });

  // AGT-5229: an escalated head that holds Ready cards for more than 24 hours asks for its step.
  test('a chain head holding Ready cards appears in Needs you with its blocker and held cards', async ({ page }) => {
    const item = { id: 'chain-head.holding-ready|Agent Studio|AGT-5052|2026-12-19T08:00:00.0000000Z',
      type: 'chain-head.holding-ready', project: 'Agent Studio', cardKey: 'AGT-5052', cards: ['AGT-5076', 'AGT-5081'],
      title: 'Publish the release workflow', stepCategory: 'permission',
      reason: 'AGT-5052 is escalated: The GitHub App lacks the workflows permission, push refused. It needs a permission step '
        + '(category permission) and holds 2 Ready cards (AGT-5076, AGT-5081) for 30 h.',
      observedAt: new Date(Date.now() - 30 * 3_600_000).toISOString(),
      suggestedOperations: ['card.inspect', 'capacity.read'], evidence: [] };
    await page.route('**/api/operator/attention', route => route.fulfill({ json: { items: [item], count: 1 } }));
    await gotoStudio(page);
    for (const { name, width, height } of VIEWPORTS) {
      await page.setViewportSize({ width, height });
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await openAndReconcile(page);
        const group = page.getByTestId('attention-group-chain-head');
        await expect(group).toContainText('Ready cards held by a blocked card');
        const row = group.getByTestId('attention-row');
        await expect(row).toContainText('lacks the workflows permission');
        await expect(row).toContainText('AGT-5076, AGT-5081');
        await expect(row.getByTestId('attention-row-action')).toHaveText('Open blocking card');
        await row.scrollIntoViewIfNeeded();
        await screenshot(page, `chain-head-${name}-${theme}--mocked`);
        await page.getByTestId('studio-attention-list').getByRole('button', { name: 'Close' }).click();
      }
    }
  });

  test('review host drift shows a status cue and opens its host detail', async ({ page }) => {
    await page.setViewportSize({ width: 1280, height: 800 });
    await page.route('**/api/workbenches*', route => route.fulfill({
      status: 200, contentType: 'application/json', body: JSON.stringify({ items: [] }),
    }));
    await page.route('**/api/v1/management/credential-inventory', route => route.fulfill({
      status: 200, contentType: 'application/json', body: JSON.stringify({ generatedAt: new Date().toISOString(), items: [] }),
    }));
    await page.route('**/api/operator/backups', route => route.fulfill({
      status: 200, contentType: 'application/json', body: JSON.stringify({ state: 'ok', warnings: [], backups: [], offHost: {} }),
    }));
    const item = { id: 'review-host.drift|first-run-review', type: 'review-host.drift', project: null,
      cardKey: null, cards: ['AGT-3648'],
      reason: 'Review host first-run-review worked on AGT-3648 while running commit f947f2b, image review@sha256:bbbb; Stable expects commit 3d61e8b, image review@sha256:aaaa. Graded cards: AGT-3648.',
      observedAt: new Date().toISOString(), suggestedOperations: [],
      evidence: [{ label: 'Review host', href: '/workspace/settings/environment?host=first-run-review' }] };
    await page.route('**/api/operator/attention', route => route.fulfill({
      status: 200, contentType: 'application/json', body: JSON.stringify({ items: [item], count: 1 }),
    }));
    await gotoStudio(page);
    await setTheme(page, 'light');
    // AGT-5402: the button names the drift in its tooltip; the shortcuts panel shows the cue.
    await expect(page.getByTestId('studio-attention-trigger')).toHaveAccessibleName(/review host differs from Stable/);
    await openShortcuts(page);
    await expect(page.getByTestId('review-host-drift-cue')).toBeVisible();
    await expect(page.locator('[data-attention-type="review-host.drift"]')).toContainText('AGT-3648');
    await expect(page.locator('[data-attention-type="review-host.drift"] [data-testid="attention-row-reason"]'))
      .toHaveCSS('display', 'block');
    await screenshot(page, 'review-host-drift-attention-1280-light');
    await setTheme(page, 'dark');
    await screenshot(page, 'review-host-drift-attention-1280-dark');
    await page.setViewportSize({ width: 390, height: 844 });
    await expect(page.getByTestId('review-host-drift-cue')).toBeVisible();
    await screenshot(page, 'review-host-drift-attention-390-dark');
    await page.locator('[data-attention-type="review-host.drift"] [data-testid="attention-row-action"]').click();
    await expect(page).toHaveURL(/environment\?host=first-run-review/);
  });

  test('accepts three Human Review cards from Needs you and auto-advance with a stale board projection', async ({ page }) => {
    test.setTimeout(240_000);
    const [watch] = await api<WatchPath[]>('/api/watch-paths?includeFixtures=true');
    expect(watch).toBeTruthy();
    const suffix = Date.now().toString(36);
    const cards: { id: string; title: string }[] = [];
    try {
      for (let index = 0; index < 3; index++) {
        const title = `Acceptance queue ${suffix} ${index}`;
        cards.push({ ...await plantReviewCard(watch.path, title), title });
      }
      const cardDetails = await Promise.all(cards.map(card => getJob(card.id, watch.path)));
      const coreUrl = (id: string) => `/api/tasks/${encodeURIComponent(id)}/core?project=${encodeURIComponent(cardDetails[0].projectName)}`;
      await expect.poll(async () => Promise.all(cards.map(async card => {
        try { return (await api<{ state: string }>(coreUrl(card.id))).state; }
        catch (error) { return String(error); }
      })), { timeout: 60_000 }).toEqual(['ready', 'ready', 'ready']);
      const coreKeys = await Promise.all(cards.map(card => api<{ taskKey: string }>(coreUrl(card.id))));
      expect(coreKeys.map(core => core.taskKey)).toEqual(cardDetails.map(card =>
        (card as unknown as { taskKey: string }).taskKey));
      const ids = new Set(cards.map(card => card.id));
      // Reproduce the owner route: the board snapshot is behind the fresh
      // detail endpoint, even though all three cards need no integration.
      await page.route('**/api/v1/studio/board**', async route => {
        const headers = route.request().headers();
        delete headers['if-none-match'];
        delete headers['if-modified-since'];
        const response = await route.fetch({ headers });
        const body = await response.json() as { humanReview?: { id: string; integration?: unknown }[] };
        body.humanReview = [
          ...(body.humanReview ?? []).filter(card => !ids.has(card.id)),
          ...[...cardDetails].reverse().map(card => ({
            ...card, integration: { status: 'pending', integrationBranch: 'develop' },
          })),
        ];
        await route.fulfill({ response, json: body });
      });
      // These planted concept cards have no settled content review. Keep
      // the UI's normal Accept request, then give the backend a fixture-only
      // content override so the test can exercise three persisted moves.
      await page.route(/\/api\/v1\/projects\/[^/]+\/tasks\/[^/]+\/move(\?|$)/, async route => {
        const id = new URL(route.request().url()).pathname.split('/').at(-2);
        const body = route.request().postDataJSON() as { targetState: string };
        if (!id || !ids.has(id) || body.targetState !== '6-completed') return route.continue();
        const response = await route.fetch({ postData: JSON.stringify({ ...body,
          operatorOverride: true,
          reason: 'Browser fixture has no settled content review; its integration verdict is under test.',
        }) });
        await route.fulfill({ response });
      });
      await gotoStudio(page);
      await expect(page.getByRole('region', { name: 'Human review cards' }))
        .toContainText(cards[2].title, { timeout: 20_000 });

      const newest = cards[2];
      const newestDetail = await getJob(newest.id, watch.path) as unknown as { id: string; key?: string };
      const key = newestDetail.key || newest.id;
      await expect.poll(async () => {
        const attention = await api<{ items: { cardKey: string | null }[] }>('/api/operator/attention');
        return attention.items.map(item => item.cardKey);
      }, { timeout: 30_000 }).toContain(key);
      await openShortcuts(page);
      const row = page.getByTestId('attention-group-human-review').getByTestId('attention-row')
        .filter({ has: page.getByTestId('attention-row-card').getByText(key, { exact: true }) });
      await expect(row).toBeVisible({ timeout: 30_000 });
      await row.getByTestId('attention-row-action').click();

      const primary = page.getByTestId('studio-triage-action-mark-done');
      for (const [index, card] of [cards[2], cards[1], cards[0]].entries()) {
        // The view bar names the open task (it replaced the task tab).
        await expect(page.getByTestId('studio-view-title')).toContainText(card.title, { timeout: 15_000 });
        await expect(primary).toHaveText(/Accept/, { timeout: 15_000 });
        await expect(primary).toBeEnabled({ timeout: 15_000 });
        if (index === 0) {
          await expect(page.getByTestId('studio-task')).toContainText(card.title, { timeout: 15_000 });
          await setTheme(page, 'light');
          await screenshot(page, 'accept-queue-light');
          await setTheme(page, 'dark');
          await screenshot(page, 'accept-queue-dark');
          await page.setViewportSize({ width: 390, height: 844 });
          await screenshot(page, 'accept-queue-390px');
          await page.setViewportSize({ width: 1280, height: 800 });
        }
        const moveResponse = page.waitForResponse(response => response.request().method() === 'POST'
          && response.url().includes(`/tasks/${card.id}/move`));
        await primary.click();
        const persisted = await moveResponse;
        expect(persisted.status(), await persisted.text()).toBeLessThan(300);
        await expect.poll(() => getJob(card.id, watch.path).then(job => job.state),
          { timeout: 30_000 }).toBe('6-completed');
      }
    } finally {
      for (const card of cards)
        await api(`/api/tasks/${encodeURIComponent(card.id)}?watchPath=${encodeURIComponent(watch.path)}`,
          { method: 'DELETE' }).catch(() => undefined);
    }
  });

  test('lists real escalated and human review cards and opens the review card', async ({ page }) => {
    test.setTimeout(180_000);
    const [watch] = await api<WatchPath[]>('/api/watch-paths');
    expect(watch, 'the isolated stack has a project').toBeTruthy();
    const suffix = Date.now().toString(36);
    const review = await plantReviewCard(watch.path, `Attention review ${suffix}`);
    const escalated = await createJob({
      title: `Attention escalation ${suffix}`, watchPath: watch.path, targetState: '5e-escalated', fixture: false,
    });
    try {
      const reviewCard = await getJob(review.id, watch.path) as unknown as { key?: string; id: string };
      const reviewKey = reviewCard.key || reviewCard.id;
      await gotoStudio(page);
      // The task index and the fact read publish asynchronously.
      await expect.poll(async () => {
        const body = await api<{ items: { cardKey: string | null }[] }>('/api/operator/attention');
        return body.items.map(item => item.cardKey);
      }, { timeout: 30_000 }).toEqual(expect.arrayContaining([reviewKey]));
      await page.reload();
      await expect(page.getByTestId('studio-attention-trigger')).toBeVisible({ timeout: 120_000 });
      await expect.poll(async () => Number(await page.getByTestId('studio-attention-count').textContent()),
        { timeout: 30_000 }).toBeGreaterThanOrEqual(2);

      for (const viewport of VIEWPORTS) {
        await page.setViewportSize({ width: viewport.width, height: viewport.height });
        for (const theme of ['light', 'dark'] as const) {
          await setTheme(page, theme);
          await openAndReconcile(page);
          const list = page.getByTestId('studio-attention-list');
          await expect(list.getByTestId('attention-group-human-review')).toBeVisible();
          await expect(list.getByTestId('attention-group-escalation')).toBeVisible();
          await screenshot(page, `attention-real-${viewport.width}-${theme}`);
          await page.keyboard.press('Escape');
          await expect(list).toBeHidden();
        }
      }

      await page.setViewportSize({ width: 1280, height: 800 });
      await page.getByTestId('studio-attention-trigger').click();
      await page.getByTestId('decision-queue-row').filter({ hasText: `Attention review ${suffix}` }).click();
      await expect(page.getByRole('heading', { name: 'Three-sentence brief' })).toBeVisible();
      await expect(page.getByRole('heading', { name: 'Delivered work' })).toBeVisible();
      await page.getByTestId('decision-owner-action').press('Enter');
      await expect(page.getByTestId('decision-question')).toBeHidden();
      await expect(page.getByTestId('studio-view-title')).toContainText(`Attention review ${suffix}`, { timeout: 15_000 });
    } finally {
      for (const job of [review, escalated]) {
        await api(`/api/tasks/${encodeURIComponent(job.id)}?watchPath=${encodeURIComponent(watch.path)}`,
          { method: 'DELETE' }).catch(() => undefined);
      }
    }
  });

  test('counts decisions and notices separately and dismisses an escalation group with a reason', async ({ page }) => {
    test.setTimeout(360_000);
    const [watch] = await api<WatchPath[]>('/api/watch-paths');
    const cards = [];
    const titles = ['Review the rollout', 'Choose the recovery step'];
    try {
      for (const title of titles)
        cards.push(await createJob({ title, watchPath: watch.path, targetState: '5e-escalated', mode: 'concept',
          requiresIntegration: false, fixture: false }));
      // Only the notice is synthetic. The two decisions and the dismissal use the isolated server.
      await page.route('**/api/operator/attention', async route => {
        const response = await route.fetch();
        const body = await response.json();
        const items = body.items.filter((item: { type: string; title: string }) =>
          item.type === 'escalation.opened' && titles.includes(item.title));
        items.push({ id: 'disk-fixture', type: 'host.disk-pressure', project: null, cards: [],
          cardKey: null, title: 'Review host', reason: 'Review disk space is low.', isDecision: false,
          observedAt: new Date().toISOString(), suggestedOperations: [] });
        await route.fulfill({ response, json: { items, count: items.length } });
      });
      await page.route('**/api/v1/studio/board?**', route => route.fulfill({ json: {} }));
      await page.route('**/api/workbenches*', route => route.fulfill({ json: { items: [] } }));
      await page.route('**/api/operator/backups', route => route.fulfill({ json: {
        state: 'ok', stale: false, warnings: [], backups: [], offHost: {},
      } }));
      await page.route('**/api/v1/management/credential-inventory', route => route.fulfill({ json: {
        generatedAt: new Date().toISOString(), items: [],
      } }));
      await gotoStudio(page);
      await expect(page.getByTestId('studio-attention-count')).toHaveText('2', { timeout: 45_000 });
      await expect(page.getByTestId('studio-attention-trigger')).toHaveAccessibleName(/Notices 1\b/);
      for (const surface of ['header', 'list']) {
        if (surface === 'list') await openAndReconcile(page);
        for (const width of [1024, 390]) {
          await page.setViewportSize({ width, height: 850 });
          for (const theme of ['light', 'dark'] as const) {
            await setTheme(page, theme);
            await screenshot(page, `attention-decisions-notices-${surface}-${width}-${theme}`);
          }
        }
      }
      await page.getByTestId('attention-group-escalation').getByTestId('attention-dismiss-group').click();
      await expect(page.getByTestId('confirm-dialog-confirm')).toBeDisabled();
      await page.getByTestId('confirm-dialog-reason-input').fill('Both decisions are tracked in the handover.');
      await page.getByTestId('confirm-dialog-confirm').click();
      await expect(page.getByTestId('studio-attention-count')).toHaveText('0');
      await page.reload({ waitUntil: 'commit', timeout: 90_000 });
      await expect(page.getByTestId('studio-attention-trigger')).toHaveAccessibleName(/Notices 1\b/, { timeout: 60_000 });
      await openAndReconcile(page);
      await expect(page.getByTestId('attention-group-escalation')).toHaveCount(0);
      await expect(page.getByTestId('attention-row')).toHaveCount(1);
      await page.keyboard.press('Escape');
      await openAreaView(page, 'decisions', 'log');
      await expect(page.getByText('No recorded answers available.')).toBeVisible();
    } finally {
      for (const card of cards) await moveJob(card.id, watch.path, '7-archive');
    }
  });

  test('groups every decision-event class and counts exactly the visible rows', async ({ page }) => {
    await page.route('**/api/workbenches*', route => route.fulfill({
      status: 200, contentType: 'application/json', body: JSON.stringify({ items: [] }),
    }));
    await page.route('**/api/v1/management/credential-inventory', route => route.fulfill({
      status: 200, contentType: 'application/json',
      body: JSON.stringify({ generatedAt: new Date().toISOString(), items: [] }),
    }));
    await page.route('**/api/operator/backups', route => route.fulfill({
      status: 200, contentType: 'application/json',
      body: JSON.stringify({ state: 'ok', warnings: [], backups: [], offHost: {} }),
    }));
    const observedAt = new Date(Date.now() - 42 * 60_000).toISOString();
    const row = (id: string, type: string, cardKey: string | null, reason: string, project: string | null = 'alpha') =>
      ({ id, type, project, cardKey, cards: cardKey ? [cardKey] : [], reason, observedAt, suggestedOperations: [] });
    const items = [
      row('1', 'decision-card.opened', 'AGT-9001', 'Which store should hold the dossier index?'),
      row('2', 'escalation.opened', 'AGT-9002', 'The gate failed twice on the same test.'),
      row('3', 'human-review.ready', 'AGT-9003', 'AGT-9003 is ready for human review.'),
      row('4', 'batch.red', null, 'Batch b-17 is red: 3 tests failed.'),
      row('5', 'batch.isolating', null, 'Batch b-17 isolates its red members in 2 diagnostic batches.'),
      row('10', 'batch-gate.stuck', null, 'Batch b-18 is running for 151 min with 4 pending members. No automatic next step is recorded.'),
      row('6', 'push.pending-overdue', 'AGT-9004', 'Push of AGT-9004 has been pending for 14 minutes: remote rejected.'),
      row('11', 'push.blocked', 'AGT-9006', 'Push of AGT-9006 is blocked: Publication stopped: the approved merge result c58e247a1 is not on the local develop integration line, so nothing was pushed to origin/develop.'),
      row('7', 'quota.exhausted', null, 'claude reached its provider limit until 12:00: rate limited', null),
      row('8', 'quota.fallback-active', 'AGT-9005', 'AGT-9005 runs on the codex fallback.'),
      row('9', 'backend.stalled', null, 'agent-runner-01 refuses claims. Check the host admission.', null),
    ];
    await page.route('**/api/operator/attention', route => route.fulfill({
      status: 200, contentType: 'application/json', body: JSON.stringify({ items, count: items.length }),
    }));
    await gotoStudio(page);
    await expect(page.getByTestId('studio-attention-trigger')).toHaveAccessibleName(/Other decisions 2 Notices/);

    for (const viewport of VIEWPORTS) {
      await page.setViewportSize({ width: viewport.width, height: viewport.height });
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        expect(await openAndReconcile(page)).toBe(items.length);
        const list = page.getByTestId('studio-attention-list');
        const groups = await list.locator('[data-testid^="attention-group-"]').evaluateAll(nodes =>
          nodes.map(node => node.getAttribute('data-testid')));
        expect(groups).toEqual([
          'attention-group-decision', 'attention-group-escalation', 'attention-group-human-review',
          'attention-group-push-blocked', 'attention-group-batch', 'attention-group-push', 'attention-group-quota', 'attention-group-host',
        ]);
        for (const reason of await list.getByTestId('attention-row-reason').allTextContents())
          expect(reason.trim().length).toBeGreaterThan(0);
        await expect(list.locator('[data-attention-type="batch-gate.stuck"] [data-testid="attention-row-action"]'))
          .toHaveText('Open batch panel');
        await expect(list.getByTestId('attention-row-action')).toHaveCount(items.length);
        expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
        await screenshot(page, `attention-classes-${viewport.width}-${theme}`);
        if (viewport.width === 390) {
          const stuck = list.locator('[data-attention-type="batch-gate.stuck"]');
          await stuck.scrollIntoViewIfNeeded();
          expect(await stuck.getByTestId('attention-row-reason').evaluate(element =>
            element.scrollHeight <= element.clientHeight + 1)).toBe(true);
          await screenshot(page, `attention-batch-stuck-390-${theme}`);
        }
        await page.keyboard.press('Escape');
        await expect(list).toBeHidden();
      }
    }

    await page.setViewportSize({ width: 1280, height: 800 });
    await openAndReconcile(page);
    await page.locator('[data-attention-type="batch-gate.stuck"] [data-testid="attention-row-action"]').click();
    await expect(page.getByTestId('studio-attention-list')).toBeHidden();
    await expect(page.getByTestId('batch-panel')).toBeVisible();
    await expect(page.getByTestId('batch-panel').getByText(/^alpha · /)).toBeVisible();
    await page.keyboard.press('Escape');
    await openAndReconcile(page);
    await page.getByTestId('attention-group-host').getByTestId('attention-row-action').click();
    // The hosts section lives in the Environment settings surface.
    await expect(page).toHaveURL(/workspace\/settings\/environment/);
  });

  test('owner day shows titles, decisions, installation warnings and reconciled counts', async ({ page }) => {
    const observedAt = new Date(Date.now() - 2 * 60 * 60_000).toISOString();
    const row = (id: string, type: string, cardKey: string | null, title: string, reason: string) => ({
      id, type, project: 'Owner day', cardKey, cards: cardKey ? [cardKey] : [], title, reason,
      observedAt, suggestedOperations: [],
    });
    const items = [
      row('e9', 'escalation.opened', 'DEMO-9', 'Blocked deployment', 'Gate failed twice.'),
      ...Array.from({ length: 8 }, (_, i) => row(`r${i}`, 'human-review.ready', `DEMO-${i + 1}`,
        `Review card ${i + 1}`, i === 5 ? 'Cannot be accepted: brief changed.' :
          `Grade ${i === 4 ? 'B' : i === 7 ? 'C' : 'A'} · ${i === 4 ? 2 : 0} concerns.`)),
      row('batch', 'batch.red', null, 'Batch gate', 'Three tests failed.'),
    ];
    await page.route('**/api/workbenches*', route => route.fulfill({
      status: 200, contentType: 'application/json', body: JSON.stringify({ items: [{
        projectName: 'Owner day', workbench: { id: 'concept', key: 'DOC-17',
          title: 'Concept Dossier', status: 'decision-pending', openDecisionCount: 2,
          updatedAtUtc: observedAt },
      }] }),
    }));
    await page.route('**/api/operator/attention', route => route.fulfill({
      status: 200, contentType: 'application/json', body: JSON.stringify({ items, count: items.length }),
    }));
    let decisionRecorded = false;
    await page.route('**/api/tasks/acceptance-readiness', route => {
      const requested = (route.request().postDataJSON() as { items: { jobId: string }[] }).items;
      const review = requested.map(({ jobId }) => {
        const ready = jobId === 'DEMO-1' || (decisionRecorded && jobId === 'DEMO-2');
        return { taskKey: jobId, key: jobId, projectName: 'Owner day', readiness: ready ? 'ready' : 'no-content-verdict',
          headline: ready ? 'Ready to accept' : 'No content verdict',
          reason: ready ? 'All completion checks pass.' : 'The review has no content verdict. Add a settled content review before accepting.' };
      });
      return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({
        checkedAtUtc: new Date().toISOString(), counts: { ready: review.filter(item => item.readiness === 'ready').length }, items: review,
      }) });
    });
    await page.route('**/api/operator/backups', route => route.fulfill({
      status: 200, contentType: 'application/json',
      body: JSON.stringify({ state: 'disabled', stale: false, generatedAt: observedAt,
        warnings: [], backups: [], offHost: {} }),
    }));
    await page.route('**/api/v1/management/credential-inventory', route => route.fulfill({
      status: 200, contentType: 'application/json',
      body: JSON.stringify({ generatedAt: observedAt, items: [{ id: 'cred-1', label: 'Provider token',
        state: 'expiring', detail: 'Expires soon.' }] }),
    }));
    await gotoStudio(page);
    await expect(page.getByTestId('studio-attention-trigger')).toHaveAccessibleName(/Other decisions 1 Notices/);
    for (const viewport of VIEWPORTS) {
      await page.setViewportSize({ width: viewport.width, height: viewport.height });
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await openAndReconcile(page);
        const list = page.getByTestId('studio-attention-list');
        await expect(list.getByTestId('attention-group-dossier')).toContainText('2 open decisions');
        await expect(list.getByTestId('attention-group-installation')).toContainText('Backups off');
        await expect(list.getByTestId('attention-row-title').filter({ hasText: 'Blocked deployment' })).toBeVisible();
        await expect(list.getByTestId('attention-review-ready-count')).toHaveText(/1 of 8 ready to accept/);
        const reviewRows = list.getByTestId('attention-group-human-review').getByTestId('attention-row');
        await expect(reviewRows.first().getByTestId('attention-review-status')).toContainText('Ready to accept');
        await expect(reviewRows.nth(1).getByTestId('attention-review-status')).toContainText('No content verdict');
        await expect(reviewRows.nth(1).getByTestId('attention-row-reason')).toContainText('Add a settled content review');
        if (viewport.width === 390) {
          await reviewRows.nth(1).scrollIntoViewIfNeeded();
          expect(await reviewRows.nth(1).getByTestId('attention-row-reason').evaluate(element =>
            element.scrollHeight <= element.clientHeight + 1)).toBe(true);
        }
        await screenshot(page, `owner-day-${viewport.width}-${theme}`);
        await list.getByTestId('attention-group-installation').scrollIntoViewIfNeeded();
        await screenshot(page, `owner-day-installation-${viewport.width}-${theme}`);
        await page.keyboard.press('Escape');
      }
    }
    decisionRecorded = true;
    await openAndReconcile(page);
    await expect(page.getByTestId('attention-review-ready-count')).toHaveText(/2 of 8 ready to accept/);
    await page.keyboard.press('Escape');
  });
});

test.describe('Decision Desk', () => {
  test('opens the ranked queue, keeps all five Dossier choices and follows recorded outcomes', async ({ page }) => {
    test.setTimeout(180_000);
    const observedAt = '2026-11-28T11:00:00Z';
    const old = '2026-11-27T11:00:00Z';
    const project = 'Release control';
    const hold = (id: string, key: string, cards: string[], title: string, at: string) => ({
      id, type: 'escalation.opened', project, cardKey: key, cards, title, observedAt: at,
      reason: 'The publication proof is still missing.', suggestedOperations: [], isDecision: true,
    });
    const older = hold('one-hold', 'REL-11', ['REL-11'], 'Inspect the rollback manifest', old);
    const larger = hold('large-hold', 'REL-12', ['REL-12', 'REL-13'], 'Decide on release validation', observedAt);
    await page.route('**/api/v1/studio/board?**', route => route.fulfill({ json: {} }));
    const notice = { ...older, id: 'quota-notice', title: 'Quota check', type: 'quota.exhausted', isDecision: false,
      project: null, cardKey: null, cards: [], reason: 'Quota reset time is unknown.' };
    let items = [older, larger, notice];
    let recorded = false;
    let detailStatus = 200;
    const known = <T>(value: T) => ({ state: 'known', value });
    const unavailable = { state: 'unavailable' };
    const link = (label: string, href: string) => ({ label, href });
    const itemLink = (key: string) => link(key, `/api/tasks/${key}?project=release-control`);
    const dossierLink = link('Dossier evidence', '/api/projects/release-control/workbenches/release-guide');
    const questions: string[] = [];
    await page.route('**/api/operator/attention', route => route.fulfill({ json: { items, count: items.length } }));
    await page.route('**/api/operator/backups', route => route.fulfill({ json: {
      state: 'ok', stale: false, generatedAt: observedAt, warnings: [], backups: [], offHost: {},
    } }));
    await page.route('**/api/v1/management/credential-inventory', route => route.fulfill({ json: { generatedAt: observedAt, items: [] } }));
    await page.route('**/api/workbenches*', route => route.fulfill({ json: { items: recorded ? [] : [{
      projectName: project, workbench: {
        id: 'release-guide', title: 'Release checklist Dossier', status: 'decision-pending',
        openDecisionCount: 1, updatedAtUtc: observedAt,
      },
    }] } }));
    const prompt = link('Authored prompt', '/api/tasks/REL-12/files/prompt.md?project=release-control');
    const commitSha = '8f3c22a1348a275c7740dbeb37657b05c033a238';
    const commitFiles = link('Commit files', `/api/tasks/REL-12/commits/${commitSha}/files?project=release-control`);
    await page.context().route('**/api/tasks/REL-12/files/prompt.md?*', route =>
      route.fulfill({ contentType: 'text/plain', body: 'Validate the release manifest against the rollback plan.' }));
    await page.context().route(url => url.pathname === `/api/tasks/REL-12/commits/${commitSha}/files`, route =>
      route.fulfill({ json: { sha: commitSha, files: [{ path: 'release/manifest.json', status: 'M', additions: 5, deletions: 1 }] } }));
    await page.route('**/api/operator/attention/detail', route => {
      const query = route.request().postDataJSON();
      questions.push(query.occurrenceId);
      if (query.subjectKind === 'dossier') {
        expect(query.subjectKey).toBe('release-guide');
        expect(query.project).toBe(project);
        expect(query.occurrenceId).toBe(`dossier|release-guide|${query.decisionId ?? ''}`);
      } else {
        expect(query.subjectKind).toBe('card');
        expect(query.subjectKey).toBe(query.occurrenceId === older.id ? 'REL-11' : 'REL-12');
      }
      if (detailStatus !== 200) return route.fulfill({ status: detailStatus });
      const dossier = query.subjectKind === 'dossier';
      const source = query.occurrenceId === older.id ? older : larger;
      const owner = dossier ? dossierLink : itemLink(source.cardKey);
      const options = (dossier
        ? ['Require manifest proof', 'Allow a temporary waiver', 'Require two reviewers', 'Move proof to the gate', 'Retain the checklist']
        : ['Ask for a covering report', 'Hold for the gate report']).map((label, index) => ({
          id: `option-${index}`, label, consequences: index === 0 ? 'Requires evidence for the current release SHA.' : null,
        }));
      const current = {
        plane: 'remote', attemptId: 'remote-42', subjectSha: '8f3c22a', receivedAt: observedAt, outcome: 'ProductFailure',
        aspects: [{ aspect: 'Content', status: 'concerns', summary: 'The report does not cover the release SHA.' }],
      };
      return route.fulfill({ json: {
        ...query, revision: 'fixture-revision', title: dossier ? 'Release checklist Dossier' : source.title, owner,
        question: dossier ? 'What proof should the release checklist require?' : source.title + '?',
        requester: known('Release coordinator'), observedAt, whyNow: dossier
          ? 'The checklist is waiting for an owner decision.' : 'The local review passed. Remote Review found a gap in publication proof.',
        whatWaits: known(dossier ? [] : source.cards.map(key => ({ key, link: itemLink(key) }))),
        noAnswerOutcome: known(dossier ? 'The Dossier remains pending.' : 'The held cards remain parked.'),
        noAnswerAt: unavailable, options, safeChoice: unavailable, permittedActions: [],
        recommendation: known({ optionId: 'option-0', reason: known('The current release needs matching proof.'), provenance: owner }),
        evidence: [dossier ? dossierLink : prompt],
        decisionId: dossier ? 'publication-proof' : null, dueState: dossier && recorded ? 'decided' : 'pending',
        recordedChoice: dossier && recorded ? known({
          optionIds: ['option-0'], reason: known('Keep the proof tied to the release.'), actor: 'Owner', at: observedAt,
        }) : unavailable,
        delivery: dossier || source.id === older.id ? null : {
          brief: { original: { state: 'known', goal: { sentence: 'Validate the release manifest.', source: prompt },
            expectedOutput: { sentence: 'Deliver the rollback report.', source: prompt },
            acceptance: { sentence: 'Show that the release and rollback plans use the same manifest.', source: prompt } } },
          reviewSubject: known({ resultSha: '8f3c22a', runAttemptId: 'release-run-42' }),
          results: known([{ path: 'rollback-report.md', sizeBytes: 3812, link: link('rollback-report.md', '/api/tasks/REL-12/results/rollback-report.md') }]),
          commits: known([{
            commit: { sha: commitSha, shortSha: '8f3c22a', message: 'Validate the release manifest',
              filesChanged: 1, files: ['release/manifest.json'], at: observedAt },
            files: commitFiles,
          }]),
          integration: unavailable, publication: unavailable,
          coveringProof: { ...unavailable, explanation: 'No covering gate receipt was recorded.' },
          currentReview: known(current),
          review: { attempts: [current, { ...current, plane: 'local', attemptId: 'local-21', outcome: 'pass', aspects: [] }] },
          stop: { code: 'integration-dead-end', reason: 'The gate receipt covers an older result.', aspect: 'Content', reviewAttemptId: 'remote-42' },
          followUps: known([{ findingId: 'proof', title: 'Request a current rollback receipt', key: 'REL-18', link: itemLink('REL-18') }]),
        },
      } });
    });

    const errors: string[] = [];
    page.on('pageerror', error => errors.push(error.message));
    await page.setViewportSize({ width: 1440, height: 900 });
    await gotoStudio(page);
    await expect(page.getByTestId('studio-attention-count')).toHaveText('2');
    await expect(page.getByTestId('studio-attention-trigger')).toHaveAccessibleName(/Other decisions 1 Notices/);
    await page.getByTestId('studio-attention-trigger').press('Enter');
    await expect(page).toHaveURL(/#\/decisions$/);
    const question = page.getByTestId('decision-question');
    await expect(question).toHaveText(larger.title + '?');
    await expect(question).toBeFocused();
    await expect(page.getByTestId('decision-queue-row')).toHaveCount(3);
    await expect(page.getByTestId('decision-queue-row').first()).toContainText(larger.title);
    await expect(page.getByTestId('decision-notices-toggle')).toHaveAttribute('aria-expanded', 'false');
    expect(questions).toEqual([larger.id]);
    await expect(page.getByText('Delay unknown.')).toBeVisible();
    await expect(page.getByText('Unknown', { exact: true })).toBeVisible();
    await expect(page.getByRole('link', { name: 'REL-18' })).toBeVisible();
    await expect(page.getByText('local-21')).toBeVisible();
    await expect(page.getByText('remote-42', { exact: true }).first()).toBeVisible();

    const capture = async (width: number, theme: 'light' | 'dark', state: string) => {
      await setTheme(page, theme);
      await page.getByTestId('studio-main').evaluate(element => { element.scrollTop = 0; });
      expect(await page.getByTestId('studio-main').evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
      await screenshot(page, `decision-desk-${state}-${width}-${theme}`);
    };
    const captureDelivery = async (width: number) => {
      for (const theme of ['light', 'dark'] as const) {
        await capture(width, theme, 'open');
        await page.getByRole('heading', { name: 'Delivered work' }).scrollIntoViewIfNeeded();
        await screenshot(page, `decision-desk-delivery-${width}-${theme}`);
      }
    };
    await captureDelivery(1440);
    await page.getByRole('button', { name: 'View evidence' }).press('Enter');
    const sources = page.getByRole('heading', { name: 'Source documents' });
    await expect(sources).toBeFocused();
    await page.keyboard.press('Tab');
    const evidence = page.getByRole('link', { name: 'Authored prompt', exact: true });
    await expect(evidence).toBeFocused();
    await screenshot(page, 'decision-desk-evidence-1440-dark');
    const opened = page.waitForEvent('popup');
    await page.keyboard.press('Enter');
    const artifact = await opened;
    await expect(artifact.getByText('Validate the release manifest against the rollback plan.')).toBeVisible();
    await artifact.close();

    const first = page.getByTestId('decision-queue-row').first();
    await first.press('ArrowDown');
    await expect(question).toHaveText(older.title + '?');
    await expect(page.getByTestId('decision-queue-row').nth(1)).toBeFocused();
    await page.keyboard.press('End');
    await expect(question).toHaveText('What proof should the release checklist require?');
    const choices = page.getByTestId('decision-options');
    await expect(choices.getByRole('listitem')).toHaveCount(5);
    await expect(page.getByTestId('decision-queue-row')).toHaveCount(3);
    await page.setViewportSize({ width: 390, height: 844 });
    const picker = page.getByTestId('decision-mobile-selector');
    await expect(picker).toHaveValue('dossier|Release control|release-guide');
    await expect(choices.getByRole('listitem')).toHaveCount(5);
    await page.getByRole('button', { name: 'View evidence' }).press('Enter');
    await expect(page.getByRole('link', { name: 'Dossier evidence' })).toBeVisible();
    await screenshot(page, 'decision-desk-evidence-390-dark');
    await picker.selectOption(larger.id);
    await expect(question).toHaveText(larger.title + '?');
    await captureDelivery(390);
    expect(await question.evaluate(element => Boolean(element.compareDocumentPosition(
      document.getElementById('desk-recommendation')!) & Node.DOCUMENT_POSITION_FOLLOWING))).toBe(true);

    const delivered = page.getByRole('region', { name: 'Delivered work' });
    const files = delivered.getByRole('link', { name: 'Commit files (8f3c22a)', exact: true });
    await expect(files).toHaveAttribute('href', commitFiles.href);
    const fileListOpened = page.waitForEvent('popup');
    await files.press('Enter');
    const fileList = await fileListOpened;
    await expect(fileList.getByText('release/manifest.json', { exact: false })).toBeVisible();
    await fileList.close();

    items = [older, notice];
    await page.getByRole('button', { name: 'Refresh', exact: true }).press('Enter');
    await expect(question).toHaveText(older.title + '?');
    await expect(question).toBeFocused();
    await expect(page.getByTestId('studio-attention-count')).toHaveText('1');
    await expect(page.getByTestId('studio-attention-trigger')).toHaveAccessibleName(/Other decisions 1 Notices/);

    detailStatus = 503;
    await page.getByRole('button', { name: 'Refresh', exact: true }).press('Enter');
    await expect(page.getByText('Decision evidence is unavailable.', { exact: false })).toBeVisible();
    await expect(question).toBeFocused();
    detailStatus = 403;
    await page.getByRole('button', { name: 'Refresh', exact: true }).press('Enter');
    await expect(page.getByText('You do not have access to this decision’s evidence.')).toBeVisible();
    await expect(page.getByTestId('decision-owner-action')).toBeHidden();
    await expect(page.getByRole('button', { name: 'Refresh', exact: true })).toBeFocused();
    await page.getByTestId('studio-attention-trigger').press('Enter');
    await expect(question).toBeFocused();
    await page.keyboard.press('Shift+Tab');
    await expect(picker).toBeFocused();

    detailStatus = 200;
    await openAreaView(page, 'decisions', 'log');
    await expect(page.getByText('No recorded answers available.')).toBeVisible();
    recorded = true;
    await page.getByRole('button', { name: 'Refresh', exact: true }).click();
    await expect(page.getByRole('heading', { name: 'What proof should the release checklist require?' })).toBeVisible();
    await expect(page.getByText('Keep the proof tied to the release.')).toBeVisible();
    expect(errors).toEqual([]);
  });

  test('reconciles the selected question when an open Dossier is refreshed', async ({ page }) => {
    test.setTimeout(180_000);
    const project = 'Release control';
    const dossierId = 'release-guide';
    const title = 'Release checklist Dossier';
    const observedAt = '2026-11-28T11:00:00Z';
    const occurrence = `dossier|${dossierId}|`;
    const makePoint = (id: string, question: string) => ({ id, occurrenceId: occurrence + id, question });
    const proof = makePoint('proof', 'What publication proof is required?');
    const reviewer = makePoint('reviewer', 'Who checks the release report?');
    const rollback = makePoint('rollback', 'What triggers a rollback?');
    const deadline = makePoint('deadline', 'When does the release window close?');
    let open = [proof, reviewer];
    let revision = 1;
    const owner = { label: 'Dossier', href: '/api/projects/release-control/workbenches/release-guide' };
    const unavailable = { state: 'unavailable' };
    await page.route('**/api/operator/attention', route => route.fulfill({ json: { items: [], count: 0 } }));
    await page.route('**/api/workbenches*', route => route.fulfill({ json: { items: [{
      projectName: project, workbench: { id: dossierId, title, status: 'decision-pending',
        openDecisionCount: open.length, updatedAtUtc: observedAt },
    }] } }));
    await page.route('**/api/operator/attention/detail', route => {
      const query = route.request().postDataJSON();
      expect(query.occurrenceId).toBe(occurrence + (query.decisionId ?? ''));
      expect(query.subjectKey).toBe(dossierId);
      expect(query.subjectKind).toBe('dossier');
      expect(query.project).toBe(project);
      if (query.revision && query.revision !== String(revision)) return route.fulfill({ status: 412 });
      const point = query.decisionId
        ? [proof, reviewer, rollback, deadline].find(entry => entry.id === query.decisionId)
        : open.length === 1 ? open[0] : undefined;
      const answered = point && !open.some(entry => entry.id === point.id);
      return route.fulfill({ json: {
        ...query, revision: String(revision), title, owner, question: point?.question,
        requester: unavailable, observedAt, whyNow: answered ? 'The Dossier records this decision.' : 'The Dossier is waiting.',
        whatWaits: { state: 'known', value: [] }, noAnswerOutcome: unavailable, noAnswerAt: unavailable,
        options: point ? [{ id: 'choice', label: `Choice for ${point.id} at revision ${revision}` }] : [],
        safeChoice: unavailable, permittedActions: [], recommendation: unavailable, evidence: [],
        decisionId: point?.id, decisionPoints: point ? null : open,
        dueState: answered ? 'decided' : 'pending', recordedChoice: unavailable,
      } });
    });

    await gotoStudio(page);
    await expect(page.getByTestId('studio-attention-trigger')).toHaveAccessibleName(/Other decisions 1 Notices/);
    await page.getByTestId('studio-attention-trigger').press('Enter');
    const question = page.getByTestId('decision-question');
    const picker = page.getByRole('combobox', { name: 'Dossier question' });
    const refresh = page.getByRole('button', { name: 'Refresh', exact: true });
    await expect(question).toHaveText(proof.question);
    await picker.selectOption(reviewer.id);
    await expect(question).toHaveText(reviewer.question);

    open = [rollback, reviewer];
    revision++;
    await refresh.press('Enter');
    await expect(picker.getByRole('option')).toHaveText([rollback.question, reviewer.question]);
    await expect(picker).toHaveValue(reviewer.id);
    await expect(page.getByText('Choice for reviewer at revision 2')).toBeVisible();

    open = [rollback, deadline];
    revision++;
    await refresh.press('Enter');
    await expect(picker.getByRole('option')).toHaveText([rollback.question, deadline.question]);
    await expect(picker).toHaveValue(rollback.id);
    await expect(question).toHaveText(rollback.question);
    await expect(question).toBeFocused();

    open = [deadline];
    revision++;
    await refresh.press('Enter');
    await expect(question).toHaveText(deadline.question);
    await expect(picker).toBeHidden();
    await expect(page.getByTestId('studio-attention-trigger')).toHaveAccessibleName(/Other decisions 1 Notices/);

    open = [rollback, deadline];
    revision++;
    await refresh.press('Enter');
    await expect(picker.getByRole('option')).toHaveText([rollback.question, deadline.question]);
    await expect(picker).toHaveValue(deadline.id);
    await expect(page.getByText('Choice for deadline at revision 5')).toBeVisible();
  });

  test('keeps focus on an empty or loading desk and opens the real Standing grants section', async ({ page }) => {
    test.setTimeout(180_000);
    const now = new Date().toISOString();
    await page.route('**/api/auth/iam', route => route.fulfill({ json: {
      roles: [], permissions: [], groups: [], invitations: [], bindings: [], serviceAccounts: [], users: [],
    } }));
    await page.route('**/api/auth/runner-enrollments', route => route.fulfill({ json: [] }));
    await page.route('**/api/auth/runners', route => route.fulfill({ json: [] }));
    await page.route('**/api/auth/iam/operator-agents', route => route.fulfill({ json: [] }));
    await page.route('**/api/auth/iam/operator-kill-switch', route => route.fulfill({ json: {
      kills: [], drills: [], nextDrillAt: null, drillIntervalHours: 720,
      operationsServerConfigured: false, outOfBandRequestPending: false,
    } }));
    await page.route(url => url.pathname === '/api/auth/audit/operator-activity', route => route.fulfill({ json: {
      operatorAgents: [], entries: [],
      integrity: { state: 'verified', checkedAt: now, verifiedThrough: 0, message: null, alert: false },
      forwarding: { sinkKind: 'none', configured: false, headSequence: 0, forwardedSequence: 0,
        pending: 0, lastForwardedAt: null, oldestPendingAt: null, lastError: null },
    } }));
    await page.route('**/api/auth/iam/operator-catalogue', route => route.fulfill({ json: {
      operations: [{ id: 'card.requeue', title: 'Requeue a card', tier: 'T1', scopeKind: 'project' }],
      defaultGrantDays: 7, maxGrantDays: 30, defaultRatePerHour: 10, maxRatePerHour: 120,
    } }));
    await page.route('**/api/auth/iam/standing-grants', route => route.fulfill({ json: [{
      id: 'sgr_release', principalId: 'opa_release', principalName: 'Release operator', tier: 'T1',
      operations: ['card.requeue'], scope: { kind: 'project', project: 'Release control' },
      ratePerHour: 6, usesLastHour: 2, window: { startUtc: '09:00', endUtc: '17:00' },
      issuedAt: now, expiresAt: new Date(Date.now() + 7 * 86_400_000).toISOString(), state: 'active', reason: 'Release retries',
    }] }));
    let releaseMembership!: () => void;
    const pending = new Promise<void>(resolve => { releaseMembership = resolve; });
    await page.route('**/api/operator/attention', async route => {
      await pending;
      await route.fulfill({ json: { items: [], count: 0 } });
    });
    await page.route('**/api/workbenches*', route => route.fulfill({ json: { items: [] } }));
    await gotoStudio(page);
    await page.getByTestId('studio-attention-trigger').press('Enter');
    const heading = page.getByRole('heading', { name: 'Decisions', exact: true });
    await expect(heading).toBeFocused();
    await expect(page.getByText('Loading decisions…')).toBeVisible();
    releaseMembership();
    await expect(page.getByText('No open decisions.')).toBeVisible();
    await expect(heading).toBeFocused();
    await page.getByRole('button', { name: 'Standing grants', exact: true }).press('Enter');
    await expect(page).toHaveURL(/#\/users$/);
    const grant = page.getByTestId('access-grant-sgr_release');
    await expect(grant).toContainText('2 / 6 per hour', { timeout: 30_000 });
    await expect(grant).toContainText('09:00 to 17:00 UTC');
    await expect(grant.getByRole('button', { name: 'Revoke' })).toBeVisible();
    await expect(page.getByRole('heading', { name: 'Standing grants' })).toBeFocused();
  });
});
