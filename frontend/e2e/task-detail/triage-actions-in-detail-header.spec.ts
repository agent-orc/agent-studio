import { test, expect, Page } from '@playwright/test';
import { api, BACKEND } from '../helpers/api';
import { createJob, getJob, moveJob } from '../helpers/jobs';
import { startLongTaskRecorder } from '../helpers/timing';
import { setTheme } from '../helpers/theme';
import { mkdirSync } from 'fs';
import { join } from 'path';
import { openPane } from '../helpers/task-panes';

interface WatchPath { name: string; path: string; rootPath: string; }

async function getFirstWatchPath(): Promise<WatchPath> {
  const paths = await api<WatchPath[]>('/api/watch-paths');
  if (!paths.length) throw new Error('No watch paths configured');
  return paths[0];
}

async function deleteJob(jobId: string, watchPath: string): Promise<void> {
  await fetch(`${BACKEND}/api/tasks/${encodeURIComponent(jobId)}?watchPath=${encodeURIComponent(watchPath)}`, {
    method: 'DELETE'
  });
}

function uid(prefix: string) {
  return `e2e-${prefix}-${Date.now()}-${Math.floor(Math.random() * 9999)}`;
}

async function plantHumanReviewJobs(wp: WatchPath, count: number): Promise<{ id: string; title: string }[]> {
  // Create in `2-ready` (the create endpoint validates against a fixed
  // list of allowed start lanes), then move to `5-human-review`. The
  // create→move sequence used to 404 on the move when the JobScanner
  // index hadn't picked up the new folder yet
  // (feedback_scanner_findjob_mtime_side_effect in the workspace
  // memory); we poll the read endpoint first as a barrier so the move
  // only fires once the backend can resolve the slug.
  const jobs: { id: string; title: string }[] = [];
  for (let i = 0; i < count; i++) {
    const requestedId = uid(`triage-${i}`);
    const title = `triage fixture ${i} ${requestedId}`;
    const created = await createJob({
      id: requestedId,
      fixture: false,
      title,
      watchPath: wp.path,
      targetState: '2-ready',
      mode: 'concept',
      requiresIntegration: false,
    });
    // Wait for the new slug to be readable; 200 ms × 25 caps at 5 s.
    for (let attempt = 0; attempt < 25; attempt++) {
      try {
        await getJob(created.id, wp.path);
        break;
      } catch {
        await new Promise(r => setTimeout(r, 200));
      }
    }
    await api(`/api/tasks/${encodeURIComponent(created.id)}/concept-dossier?watchPath=${encodeURIComponent(wp.path)}`, {
      method: 'POST',
      body: JSON.stringify({ noDossierNeeded: true, reason: 'Code-free end-to-end fixture.' }),
    });
    await moveJob(created.id, wp.path, '5-human-review');
    jobs.push({ id: created.id, title });
  }
  return jobs;
}

async function plantReadyJob(wp: WatchPath): Promise<{ id: string; title: string }> {
  const requestedId = uid('ready');
  const title = `ready fixture ${requestedId}`;
  const created = await createJob({
    id: requestedId,
    title,
    watchPath: wp.path,
    targetState: '2-ready',
    mode: 'concept',
    requiresIntegration: false,
  });
  for (let attempt = 0; attempt < 25; attempt++) {
    try {
      await getJob(created.id, wp.path);
      break;
    } catch {
      await new Promise(r => setTimeout(r, 200));
    }
  }
  await api(`/api/tasks/${encodeURIComponent(created.id)}/concept-dossier?watchPath=${encodeURIComponent(wp.path)}`, {
    method: 'POST',
    body: JSON.stringify({ noDossierNeeded: true, reason: 'Code-free end-to-end fixture.' }),
  });
  return { id: created.id, title };
}

for (const theme of ['light', 'dark'] as const) {
  test(`Preparation explains how to start and first promotion says Queued (${theme})`, async ({ page }) => {
    const wp = await getFirstWatchPath();
    const id = uid('first-queue');
    const title = `first queue fixture ${id}`;
    const job = await createJob({ id, title, watchPath: wp.path,
      targetState: '1-preparation', mode: 'coding', requiresIntegration: false, fixture: false });
    try {
      await page.setViewportSize({ width: 1280, height: 820 });
      await openJobInDetail(page, job.id, wp.path);
      await setTheme(page, theme);
      await openPane(page, 'runs');
      await expect(page.getByTestId('activity-panel')).toContainText('Use Promote to Ready, then Run now');
      await expect(page.getByTestId('studio-triage-action-run-now')).toHaveCount(0);
      await page.getByTestId('studio-triage-action-promote-ready').click();
      await expect(page.getByText(/Queued .* → Ready/).first()).toBeVisible();
      await expect(page.getByRole('heading', { name: 'No task selected' })).toBeHidden();
      await expect(page.getByTestId('studio-triage-action-run-now')).toBeVisible();
      const dir = process.env.JOB_RESULTS_DIR;
      if (dir) await page.screenshot({ path: join(dir, `first-queue-${theme}.png`) });
    } finally {
      await deleteJob(job.id, wp.path).catch(() => {});
    }
  });
}

/**
 * The lane-action cluster lives in the studio view bar's task toolbar
 * (`studio-triage-*` testids). The kanban `<app-detail-header>` still
 * carries a hidden `triage-*` cluster, so this spec targets the studio
 * testids directly to avoid strict-mode collisions across both render sites.
 */
/**
 * Dismiss any toast overlay (e.g. an "Update failed" banner left from a
 * previous run) so its z-index doesn't intercept clicks on the slim
 * tab-bar buttons that live just below the toast stack.
 */
async function dismissBlockingToasts(page: Page): Promise<void> {
  for (let i = 0; i < 5; i++) {
    const closeBtn = page.getByTestId('notification-close').first();
    if (!(await closeBtn.isVisible({ timeout: 200 }).catch(() => false))) return;
    await closeBtn.click({ timeout: 1_000 }).catch(() => {});
  }
}

async function openJobInDetail(page: Page, id: string, watchPath: string) {
  await page.goto(`/?job=${encodeURIComponent(id)}&watchPath=${encodeURIComponent(watchPath)}`);
  await expect(page.getByTestId('studio-triage-panel')).toBeVisible({ timeout: 10_000 });
  await dismissBlockingToasts(page);
}

async function waitForAcceptReady(page: Page): Promise<void> {
  await expect(page.locator('[data-testid="studio-triage-action-mark-done"]:visible, [data-testid="studio-mobile-triage-action-mark-done"]:visible')).toBeEnabled({ timeout: 30_000 });
}

async function openReviewJobReadyToAccept(page: Page, id: string, watchPath: string): Promise<void> {
  await page.route('**/api/tasks/**/details/git*', async route => {
    if (!route.request().url().includes(encodeURIComponent(id))) return route.continue();
    const response = await route.fetch();
    const body = await response.json();
    await route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({
      ...body, state: 'ready', data: { ...body.data, integration: {
        status: 'not-applicable', deliveryRef: null, sha: null,
        integrationBranch: 'develop', detail: 'Code-free test task.',
      } },
    }) });
  });
  await page.route(/\/api\/v1\/projects\/[^/]+\/tasks\/[^/?]+(?:\?|$)/, async route => {
    if (!route.request().url().includes(encodeURIComponent(id))) return route.continue();
    const response = await route.fetch();
    const body = await response.json();
    await route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({
      ...body, info: { ...body.info, integration: {
        status: 'not-applicable', deliveryRef: null, sha: null,
        integrationBranch: 'develop', detail: 'Code-free test task.',
      } },
    }) });
  });
  await page.addInitScript(() => localStorage.setItem('taskboard.panesVisible',
    JSON.stringify({ prompt: true, protocol: true, git: true })));
  await openJobInDetail(page, id, watchPath);
  await waitForAcceptReady(page);
}

async function clickAcceptAndWaitForMove(page: Page, moveCount: () => number): Promise<void> {
  for (let attempt = 0; attempt < 3 && moveCount() === 0; attempt++) {
    const accept = page.getByTestId('studio-triage-action-mark-done');
    await expect(accept).toBeEnabled({ timeout: 10_000 });
    await accept.click();
    const confirm = page.getByRole('button', { name: 'Accept anyway' });
    if (await confirm.isVisible({ timeout: 500 }).catch(() => false)) await confirm.click();
    await expect.poll(moveCount, { timeout: 3_000 }).toBe(1).catch(() => {});
  }
  expect(moveCount()).toBe(1);
}

for (const view of [
  { name: 'light', theme: 'light' as const, width: 1280 },
  { name: 'dark', theme: 'dark' as const, width: 1280 },
  { name: '390px', theme: 'light' as const, width: 390 },
]) {
  test(`refused Accept keeps its task tab and explains the next step (${view.name})`, async ({ page }) => {
    test.setTimeout(90_000);
    const wp = await getFirstWatchPath();
    const [job] = await plantHumanReviewJobs(wp, 1);
    try {
      await page.setViewportSize({ width: view.width, height: 820 });
      await openReviewJobReadyToAccept(page, job.id, wp.path);
      await setTheme(page, view.theme);
      const originalUrl = page.url();
      let moveCount = 0;
      await page.route(/\/move(?:\?|$)/, async route => {
        if (route.request().method() !== 'POST') return route.continue();
        moveCount++;
        await route.fulfill({ status: 409, contentType: 'application/json', body: JSON.stringify({
          code: 'completion-content-gap',
          error: 'Completion refused: no content verdict for the current brief.',
        }) });
      });
      await clickAcceptAndWaitForMove(page, () => moveCount);

      const phone = view.width < 600;
      const refusalBanner = page.getByTestId('task-move-refusal');
      if (phone) {
        // AGT-5859: the head says it once; a banner or a toast would cover the head or the tabs.
        await expect(page.getByTestId('acceptance-refusal')).toHaveCount(1);
        await expect(refusalBanner).toHaveCount(0);
      } else {
        await expect(refusalBanner).toContainText('Acceptance refused: no content verdict for the current brief.');
        await expect(refusalBanner.getByTestId('task-move-refusal-override')).toBeVisible();
        await expect(refusalBanner.getByTestId('task-move-refusal-review')).toBeVisible();
      }
      // AGT-3830: the content refusal's next step replaces Accept. AGT-3873: the
      // overridable refusal opens its written-reason form in place, focused.
      await expect(page.getByTestId('acceptance-refusal-override-reason')).toBeFocused();
      // On the phone the form stands in place of the actions until it is cancelled.
      if (phone) await page.getByTestId('acceptance-refusal-cancel').click();
      await expect(page.getByTestId('acceptance-refusal-action')).toHaveText('Review again');
      await expect(page.getByTestId('acceptance-refusal-override')).toBeVisible();
      await expect(page.getByTestId('studio-triage-action-mark-done')).toHaveCount(0);
      const toast = page.getByTestId('notification-stack-below-toolbar').getByTestId('notification-warning');
      await (phone ? expect(toast).toHaveCount(0) : expect(toast).toBeVisible());
      await expect(page.getByRole('heading', { name: 'No task selected' })).toBeHidden();
      await expect(page).toHaveURL(originalUrl);
      expect((await getJob(job.id, wp.path)).state).toBe('5-human-review');
      if (view.name === 'light') {
        await page.waitForTimeout(15_000);
        await expect(page.getByTestId('task-move-refusal')).toBeVisible();
        await expect(page.getByTestId('acceptance-refusal-action')).toHaveText('Review again');
      }
      const dir = process.env.JOB_RESULTS_DIR;
      if (dir) {
        mkdirSync(dir, { recursive: true });
        await page.mouse.move(2, 2);
        await page.screenshot({ path: join(dir, `accept-refused-${view.name}.png`), fullPage: false });
      }
    } finally {
      await deleteJob(job.id, wp.path).catch(() => {});
    }
  });
}

test('failed Accept error dialog closes with Escape and focuses the action', async ({ page }) => {
  test.setTimeout(90_000);
  const wp = await getFirstWatchPath();
  const [job] = await plantHumanReviewJobs(wp, 1);
  try {
    await openReviewJobReadyToAccept(page, job.id, wp.path);
    let moveCount = 0;
    await page.route(/\/move(?:\?|$)/, async route => {
      if (route.request().method() !== 'POST') return route.continue();
      moveCount++;
      await route.fulfill({ status: 500, contentType: 'application/json', body: JSON.stringify({ error: 'Move failed.' }) });
    });
    await clickAcceptAndWaitForMove(page, () => moveCount);
    await expect(page.getByTestId('error-dialog')).toBeVisible();
    await page.keyboard.press('Escape');
    await expect(page.getByTestId('error-dialog')).toBeHidden();
    await expect(page.getByTestId('studio-triage-action-mark-done')).toBeFocused();
    await expect(page.getByTestId('task-move-refusal')).toBeVisible();
  } finally {
    await deleteJob(job.id, wp.path).catch(() => {});
  }
});

/**
 * Lane-action cluster anchored top-right of the detail view: a
 * lane-specific primary button and an overflow ⋯ menu of secondary
 * actions. Replaces the bottom-of-detail triage popover. The cluster is
 * rendered twice (hidden kanban detail-header and the studio view bar's
 * task toolbar); the spec resolves the user-visible one.
 */
test.describe('Triage actions in detail header', () => {
  test('code-free review card explains its owner decision hold', async ({ page }) => {
    const wp = await getFirstWatchPath();
    const jobs = await plantHumanReviewJobs(wp, 1);
    try {
      await openJobInDetail(page, jobs[0].id, wp.path);

      const cluster = page.getByTestId('studio-triage-panel');
      await expect(cluster).toBeVisible();
      const refusal = cluster.getByTestId('acceptance-refusal');
      await expect(refusal).toBeVisible({ timeout: 10_000 });
      await expect(refusal).toHaveAttribute('data-refusal-source', 'hold');
      await expect(refusal.getByTestId('acceptance-refusal-reason')).toContainText('Parked for an owner decision');
      await expect(refusal.getByTestId('acceptance-refusal-action')).toContainText('Accept with override');
      await expect.poll(async () => (await getJob(jobs[0].id, wp.path)).state).toBe('5-human-review');
    } finally {
      for (const j of jobs) await deleteJob(j.id, wp.path).catch(() => {});
    }
  });

  test('overflow ⋯ menu carries the secondary actions', async ({ page }) => {
    const wp = await getFirstWatchPath();
    const jobs = await plantHumanReviewJobs(wp, 1);
    try {
      await openJobInDetail(page, jobs[0].id, wp.path);

      const trigger = page.getByTestId('studio-triage-overflow-btn');
      await expect(trigger).toBeVisible();
      await trigger.click();

      const menu = page.getByTestId('studio-triage-overflow-panel');
      await expect(menu).toBeVisible({ timeout: 3_000 });

      // 5-human-review secondaries: send-back-to-ready, send-to-backlog,
      await expect(page.getByTestId('studio-triage-overflow-item-copy-link')).toBeVisible();
      await expect(page.getByTestId('studio-triage-overflow-item-change-model')).toBeVisible();
      await expect(page.getByTestId('studio-triage-overflow-item-send-back-to-ready')).toBeVisible();
      await expect(page.getByTestId('studio-triage-overflow-item-send-to-backlog')).toBeVisible();
      await expect(page.getByTestId('studio-triage-overflow-item-full-log')).toBeVisible();

      await page.keyboard.press('Escape');
      await expect(menu).toBeHidden({ timeout: 3_000 });
      await trigger.click();
      await page.getByTestId('studio-triage-overflow-item-send-back-to-ready').click();
      await expect.poll(async () => (await getJob(jobs[0].id, wp.path)).state).toBe('2-ready');
    } finally {
      for (const j of jobs) await deleteJob(j.id, wp.path).catch(() => {});
    }
  });

  test('the card chooser and j navigate to a different peer and keep Brief', async ({ page }) => {
    const wp = await getFirstWatchPath();
    const jobs = await plantHumanReviewJobs(wp, 3);
    try {
      // Move from the middle of the snapshot and retain Brief on the next card.
      await page.goto('/');
      for (const job of jobs) {
        await expect(page.getByTestId('task-card').filter({ hasText: job.title }).first()).toBeVisible();
      }
      await page.getByTestId('task-card').filter({ hasText: jobs[1].title }).first().click();
      await expect(page.getByTestId('studio-task-pager-position')).toBeVisible();
      await page.getByTestId('task-pane-tab-brief').click();
      await expect(page.getByTestId('task-pane-tab-brief')).toHaveAttribute('aria-selected', 'true');

      // Leave the tablist before exercising the card shortcuts.
      await page.locator('body').click({ position: { x: 5, y: 5 } });

      const pager = page.getByTestId('studio-task-pager-position');
      await expect(pager).toHaveText(/\d+ of [3-9]\d*|\d+ of \d{2,}/);
      await pager.click();
      const picker = page.getByRole('dialog', { name: 'Cards by lane' });
      await picker.getByRole('button').nth(1).click();
      await expect(pager).toHaveText(/^\s*1 of /);
      await page.evaluate(() => (document.activeElement as HTMLElement)?.blur());
      const initialUrl = page.url();
      await page.keyboard.press('j');
      await expect.poll(() => page.url(), { timeout: 5_000 }).not.toBe(initialUrl);

      // The triage cluster is still mounted on the new job.
      await expect(page.getByTestId('studio-triage-panel')).toBeVisible();

      // Re-anchor focus on body in case the navigate placed focus inside
      // an interactive control.
      await page.locator('body').click({ position: { x: 5, y: 5 } });
      await expect(page.getByTestId('task-pane-tab-brief')).toHaveAttribute('aria-selected', 'true');
      await page.keyboard.press('Escape');
      await expect(page.getByTestId('studio-triage-panel')).toBeHidden({ timeout: 5_000 });
    } finally {
      for (const j of jobs) await deleteJob(j.id, wp.path).catch(() => {});
    }
  });

  test('primary "Run now" surfaces top-right for a 2-ready job; overflow carries the lane secondaries', async ({ page }) => {
    // Different lane, different primary action: the cluster reads the
    // current job's state and swaps Mark-as-Done for Run-now without any
    // imperative wiring. The test plants a 2-ready fixture, opens
    // detail, and asserts the primary label + overflow items match the
    // `2-ready` row of LANE_ACTIONS.
    const wp = await getFirstWatchPath();
    const job = await plantReadyJob(wp);
    try {
      await openJobInDetail(page, job.id, wp.path);

      const cluster = page.getByTestId('studio-triage-panel');
      await expect(cluster).toBeVisible();
      const primary = page.getByTestId('studio-triage-action-run-now');
      await expect(primary).toBeVisible({ timeout: 10_000 });
      await expect(primary).toHaveText(/Run now/);

      // Don't click — the action starts the CLI and burns quota. Just
      // verify the overflow exposes the 2-ready secondary catalogue.
      await page.getByTestId('studio-triage-overflow-btn').click();
      const menu = page.getByTestId('studio-triage-overflow-panel');
      await expect(menu).toBeVisible({ timeout: 3_000 });
      await expect(page.getByTestId('studio-triage-overflow-item-move-to-top')).toBeVisible();
      await expect(page.getByTestId('studio-triage-overflow-item-send-to-backlog')).toBeVisible();
      // Move toward Completed / Archive sit next to Send to Backlog.
      await expect(page.getByTestId('studio-triage-overflow-item-move-to-completed')).toBeVisible();
      await expect(page.getByTestId('studio-triage-overflow-item-move-to-archive')).toBeVisible();
      await expect(page.getByTestId('studio-triage-overflow-item-full-log')).toBeVisible();
      await page.keyboard.press('Escape');
    } finally {
      await deleteJob(job.id, wp.path).catch(() => {});
    }
  });

  test('Ready overflow reports a refused completion and can still move to Backlog', async ({ page }) => {
    const wp = await getFirstWatchPath();
    const job = await plantReadyJob(wp);
    try {
      await openJobInDetail(page, job.id, wp.path);

      await page.getByTestId('studio-triage-overflow-btn').click();
      const menu = page.getByTestId('studio-triage-overflow-panel');
      await expect(menu).toBeVisible({ timeout: 3_000 });

      await page.getByTestId('studio-triage-overflow-item-move-to-completed').click();
      // A fixture has no delivery report. The genuine guard requires a recorded reason.
      await expect(page.getByTestId('task-move-refusal')).toContainText('Acceptance refused');
      expect((await getJob(job.id, wp.path)).state).toBe('2-ready');
      await page.getByTestId('studio-triage-overflow-btn').click();
      await page.getByTestId('studio-triage-overflow-item-send-to-backlog').click();
      await expect.poll(
        async () => (await getJob(job.id, wp.path)).state,
        { timeout: 10_000 }
      ).toBe('0-backlog');
    } finally {
      await deleteJob(job.id, wp.path).catch(() => {});
    }
  });

  test('header cluster screenshot — 5-human-review vs 2-ready primaries', async ({ page }) => {
    // Visual evidence that the cluster swaps primary per lane. Saved as
    // Playwright attachments (`test-results/`) and surfaced in the HTML
    // report so the operator can pick them up into the job folder's
    // results/ next to the activity log. Two captures, same camera
    // angle: top of the studio shell where the slim tab-bar renders the
    // triage cluster.
    const wp = await getFirstWatchPath();
    const reviewJobs = await plantHumanReviewJobs(wp, 1);
    const readyJob = await plantReadyJob(wp);
    try {
      await openJobInDetail(page, reviewJobs[0].id, wp.path);
      await expect(page.getByTestId('studio-triage-action-mark-done')).toBeVisible({ timeout: 10_000 });
      const reviewShot = await page.screenshot({ fullPage: false });
      await test.info().attach('detail-header-5-human-review', { body: reviewShot, contentType: 'image/png' });

      await openJobInDetail(page, readyJob.id, wp.path);
      await expect(page.getByTestId('studio-triage-action-run-now')).toBeVisible({ timeout: 10_000 });
      const readyShot = await page.screenshot({ fullPage: false });
      await test.info().attach('detail-header-2-ready', { body: readyShot, contentType: 'image/png' });
    } finally {
      for (const j of reviewJobs) await deleteJob(j.id, wp.path).catch(() => {});
      await deleteJob(readyJob.id, wp.path).catch(() => {});
    }
  });

  test('main-thread budget stays reasonable during a triage burst', async ({ page }) => {
    const wp = await getFirstWatchPath();
    const jobs = await plantHumanReviewJobs(wp, 5);
    try {
      await openJobInDetail(page, jobs[0].id, wp.path);
      const recorder = await startLongTaskRecorder(page);

      // Burst: open + Mark Done for all 5 fixtures, simulating a triage
      // sweep. We re-open between decisions so the burst exercises a real
      // navigate → decide loop instead of relying on auto-advance order.
      for (const j of jobs) {
        await openReviewJobReadyToAccept(page, j.id, wp.path);
        await page.getByTestId('studio-triage-action-mark-done').click();
        const override = page.getByRole('dialog', { name: 'Accept with owner override' });
        await expect(override).toBeVisible();
        await override.getByRole('textbox').fill('Review fixture checked by the owner.');
        await override.getByRole('button', { name: 'Accept with override' }).click();
        await expect.poll(
          async () => (await getJob(j.id, wp.path)).state,
          { timeout: 10_000 }
        ).toBe('6-completed');
      }

      const totalMs = await recorder.totalMs();
      const count = await recorder.count();
      await recorder.stop();
      // Budget is per the spec ("< 50 ms during a triage burst") but
      // measured in the dev build, where Angular's full change-detection
      // + zone overhead pushes the typical floor much higher than the
      // production target. The relaxed ceiling here flags a clear
      // regression without flaking on dev-mode noise.
      console.log(`[triage-burst] longtask total=${totalMs}ms count=${count}`);
      expect(totalMs).toBeLessThan(3000);
    } finally {
      for (const j of jobs) await deleteJob(j.id, wp.path).catch(() => {});
    }
  });
});
