import { expect, test, type BrowserContext, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { setTheme } from '../helpers/theme';

test.setTimeout(240_000);
const PATH = '/api/operator/attention/batches';
const PROJECT = 'release-control';
const NOW = '2026-11-28T11:00:00Z';
const REASON = 'The published measurements match the report.';
const PREVIEW_ID = 'a'.repeat(32);
const EXCEPTION_ID = 'b'.repeat(32);
const titles = ['Restore timing', 'Release manifest', 'Rollback evidence', 'Database restore', 'Smoke suite', 'Version lookup',
  'Review findings', 'Publication proof'];

const members = titles.map((title, index) => {
  const key = 'REL-' + (index + 1);
  return {
    occurrenceId: 'review-' + key, key, title, revision: 'evidence-' + key, cardRevision: '"revision-' + key + '"',
    reservation: index === 6 ? 'The reviewer reported an unresolved content concern.' : index === 7 ? 'The merged tree has no covering proof.' : null,
    proposedReason: REASON,
    evidence: [{ label: 'Timeline', href: `/api/tasks/${key}/timeline?project=${PROJECT}` }],
  };
});

const group = (id: string | null, items: typeof members, refusalSubtype: string, authorityPath: string, action: string) => ({
  id, group: { project: PROJECT, kind: 'human-review.ready', action, refusalSubtype, authorityPath }, members: items,
});
const ready = group(PREVIEW_ID, members.slice(0, 6), 'ready', 'routine', 'accept');
const concerns = group(null, [members[6]], 'review-concerns', 'individual', 'inspect');
const proof = group(null, [members[7]], 'integrated-unverified', 'individual', 'inspect');

async function fixtures(context: BrowserContext) {
  await context.route('**/hubs/v1/studio/negotiate**', route => route.fulfill({ json: {
    connectionId: 'decision-batch', connectionToken: 'decision-batch', negotiateVersion: 1,
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text'] }],
  } }));
  await context.routeWebSocket('**/hubs/v1/studio**', socket => socket.onMessage(message => {
    if (typeof message !== 'string') return;
    if (message.includes('"protocol":"json"')) socket.send('{}\u001e');
    if (message.includes('"type":6')) socket.send('{"type":6}\u001e');
  }));
  await context.route('**/api/operator/attention', route => route.fulfill({ json: {
    count: members.length,
    items: members.map(member => ({
      id: member.occurrenceId, type: 'human-review.ready', project: PROJECT, cardKey: member.key, cards: [member.key],
      title: member.title, reason: member.proposedReason, observedAt: NOW, suggestedOperations: [], isDecision: true,
    })),
  } }));
  await context.route('**/api/operator/attention/detail', route => route.fulfill({ json: null }));
  await context.route('**/api/workbenches', route => route.fulfill({ json: { items: [] } }));
  await context.route('**/api/operator/backups', route => route.fulfill({ json: {
    state: 'ok', stale: false, generatedAt: NOW, warnings: [], backups: [], offHost: {},
  } }));
  await context.route('**/api/v1/management/credential-inventory', route =>
    route.fulfill({ json: { generatedAt: NOW, items: [] } }));
}

async function open(page: Page, path = '/#/decision-desk') {
  await page.goto(path, { waitUntil: 'domcontentloaded', timeout: 120_000 });
  await expect(page.getByRole('heading', { name: 'Decision Desk' })).toBeVisible({ timeout: 30_000 });
}

async function capture(page: Page, state: string) {
  const dir = process.env.JOB_RESULTS_DIR;
  if (!dir) return;
  mkdirSync(dir, { recursive: true });
  for (const viewport of [{ width: 1440, height: 900 }, { width: 390, height: 844 }]) {
    await page.setViewportSize(viewport);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      const dialog = page.getByRole('dialog');
      await expect(dialog).toBeVisible();
      expect(await dialog.evaluate(el => el.scrollWidth <= el.clientWidth
        && document.documentElement.scrollWidth <= innerWidth)).toBe(true);
      await dialog.locator('.dialog__body').evaluate(el => { el.scrollTop = 0; });
      await page.screenshot({ path: join(dir, `decision-batch-${state}-${viewport.width}-${theme}.png`), animations: 'disabled' });
    }
  }
}

test('freezes six routine members, submits five, and reconnects to the partial outcome', async ({ context, page }) => {
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  await fixtures(context);
  let writes = 0;
  let changed = false;
  const edited = 'The rollback timing was cross-checked against the run log.';
  await context.route(`**${PATH}/preview`, route => {
    expect(route.request().postDataJSON().occurrenceIds).toHaveLength(8);
    return route.fulfill({ json: [ready, concerns, proof] });
  });
  const result = () => ({
    preview: ready, state: changed ? 'completed' : 'queued', jobId: 'batch-' + PREVIEW_ID,
    outcomes: ready.members.map((member, index) => ({
      occurrenceId: member.occurrenceId,
      state: index === 5 ? 'deselected' : !changed ? 'waiting' : index === 2 ? 'skipped' : 'applied',
      reason: index === 5 ? null : index === 0 ? edited : REASON,
      cause: changed && index === 2 ? 'Card changed since preview.' : null,
    })),
  });
  await context.route(`**${PATH}/${PREVIEW_ID}`, route => {
    if (route.request().method() === 'POST') {
      writes++;
      const submitted = route.request().postDataJSON().members;
      expect(submitted).toHaveLength(5);
      expect(submitted[0]).toEqual({
        occurrenceId: members[0].occurrenceId, key: members[0].key, revision: members[0].revision,
        cardRevision: members[0].cardRevision, reason: edited,
      });
    }
    return route.fulfill({ json: result() });
  });
  await open(page);
  await page.getByRole('button', { name: 'Preview acceptance groups' }).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.getByRole('radio', { name: /Ready to accept.*6/ })).toBeChecked();
  await expect(dialog.getByRole('radio', { name: /Review concerns.*1/ })).toBeVisible();
  await expect(dialog.getByRole('radio', { name: /Missing verification.*1/ })).toBeVisible();
  await expect(dialog.getByRole('checkbox')).toHaveCount(6);
  await dialog.getByRole('textbox', { name: 'Reason for REL-1' }).fill(edited);
  await dialog.getByRole('checkbox', { name: /REL-6/ }).uncheck();
  await capture(page, 'preview');
  await dialog.getByRole('button', { name: 'Accept 5 selected' }).click();
  await expect(dialog.getByText('0 applied · 0 skipped · 1 deselected · 5 waiting').first()).toBeVisible();
  changed = true;
  await expect(dialog.getByText('4 applied · 1 skipped · 1 deselected · 0 waiting').first()).toBeVisible();
  await expect(dialog.getByText('Card changed since preview.')).toBeVisible();
  await expect(dialog.getByText(edited)).toBeVisible();
  const url = await dialog.getByRole('link', { name: 'Link to batch result' }).getAttribute('href');
  expect(url).toBe(`?decisionBatch=${PREVIEW_ID}#/decision-desk`);
  await capture(page, 'result');
  await dialog.getByRole('button', { name: 'Close', exact: true }).last().click();
  await expect(page.getByTestId('decision-open-count')).toHaveText('Open 4');
  await open(page, '/' + url);
  await expect(page.getByRole('dialog').getByText('4 applied · 1 skipped · 1 deselected · 0 waiting').first()).toBeVisible();
  await expect(page.getByRole('dialog').getByText(edited)).toBeVisible();
  expect(writes).toBe(1);
  expect(errors).toEqual([]);
});

test('sends reasoned exceptions to the existing owner sheet', async ({ page, context }) => {
  await fixtures(context);
  const exceptional = group(EXCEPTION_ID, members.slice(0, 2).map(member => ({
    ...member, reservation: 'The current review omitted the content aspect.',
  })), 'no-content-verdict', 'owner-approval', 'accept-with-reason');
  const approvalId = 'opb_' + EXCEPTION_ID;
  await context.route(`**${PATH}/preview`, route => route.fulfill({ json: [exceptional, concerns] }));
  await context.route(`**${PATH}/${EXCEPTION_ID}`, route => route.fulfill({ json: {
    preview: exceptional, state: 'pending', approvalLink: '#/workspace/settings/access?batch=' + approvalId,
    outcomes: exceptional.members.map(member => ({ occurrenceId: member.occurrenceId, state: 'waiting', reason: REASON })),
  } }));
  await context.route('**/api/auth/iam', route => route.fulfill({ json: {
    users: [], groups: [], serviceAccounts: [], bindings: [], roles: [], permissions: [], invitations: [], iamVersion: 1,
  } }));
  for (const routePath of ['/api/auth/iam/operator-approvals', '/api/auth/iam/operator-agents', '/api/auth/audit/factors',
    '/api/auth/iam/standing-grants', '/api/auth/iam/break-glass/windows', '/api/auth/sessions',
    '/api/auth/runner-enrollments', '/api/auth/runners']) {
    await context.route('**' + routePath, route => route.fulfill({ json: [] }));
  }
  await context.route('**/api/auth/iam/operator-catalogue', route => route.fulfill({ json: {
    operations: [], defaultGrantDays: 7, maxGrantDays: 30, defaultRatePerHour: 10, maxRatePerHour: 60,
  } }));
  await context.route('**/api/auth/iam/session-limits', route => route.fulfill({ json: {
    defaultLifetimeHours: 168, ownerLifetimeHours: null, adminLifetimeHours: 168, idleHours: 24,
  } }));
  await context.route('**/api/auth/iam/operator-kill-switch', route => route.fulfill({ json: {
    kills: [], drills: [], nextDrillAt: null, drillIntervalHours: 24,
    operationsServerConfigured: false, outOfBandRequestPending: false,
  } }));
  const integrity = { state: 'not-run', checkedAt: null, verifiedThrough: 0, message: null, alert: false };
  await context.route(url => url.pathname === '/api/auth/audit/backups', route => route.fulfill({ json: { entries: [], integrity } }));
  await context.route(url => url.pathname === '/api/auth/audit/operator-activity', route => route.fulfill({ json: {
    operatorAgents: [], entries: [], integrity,
    forwarding: { configured: false, headSequence: 0, forwardedSequence: 0, pending: 0, alert: false },
  } }));
  await context.route('**/api/auth/iam/operator-batches', route => route.fulfill({ json: [{
    id: approvalId, actor: 'Operator session', class: 'cards.accept-override', instructionSource: 'owner-chat',
    state: 'pending', expiresAt: NOW, items: exceptional.members.map((member, index) => ({
      index, title: member.title, reservation: member.reservation, request: { card: member.key, reason: REASON, targetLane: '6-completed', project: PROJECT },
    })),
  }] }));

  await open(page);
  await page.getByRole('button', { name: 'Preview acceptance groups' }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByRole('textbox', { name: 'Reason for REL-1' }).fill('Another disposition for just one card.');
  await expect(dialog.getByRole('button', { name: 'Request approval for 2' })).toBeDisabled();
  await dialog.getByRole('textbox', { name: 'Reason for REL-1' }).fill(REASON);
  await dialog.getByRole('button', { name: 'Request approval for 2' }).click();
  await dialog.getByRole('link', { name: 'Open approval sheet' }).click();
  await expect(page).toHaveURL(new RegExp('batch=' + approvalId));
  await expect(page.getByTestId('operator-batch-sheet')).toBeVisible({ timeout: 45_000 });
  await expect(page.getByTestId('operator-batch-sheet').getByRole('button', { name: 'Confirm 2 items' })).toBeVisible();
});
