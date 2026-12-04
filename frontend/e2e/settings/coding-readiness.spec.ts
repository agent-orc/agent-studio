import type { Locator, Page, Route } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { dismissDevErrorDialog, setTheme } from '../helpers/theme';
import { test, expect as baseExpect } from '../fixtures/dev-backend';

/**
 * Coding readiness on the host screen (AGT-4399, slice H3 of the coding hosts Dossier AGT-4152).
 *
 * The Task Server capability registry and client projection are mocked with metadata only. The
 * scenarios prove what the readiness view renders for one shared machine (D2: separate coding
 * and review identities) and that:
 *   - the Owner sees the smallest missing Owner step as an action; an operator sees metadata only;
 *   - a review-only machine never opens coding and asks for a coding join;
 *   - a failed provider or repository proof keeps coding claims closed;
 *   - a fully proved coding role reports coding claims open.
 */

const SHOT_DIR = resolve(process.env.JOB_RESULTS_DIR ?? '../results', 'coding-readiness');
const MACHINE = 'machine-b';
const CODING = 'machine-b-coding';
const REVIEW = 'machine-b-review';
const expect = baseExpect.configure({ timeout: 60_000 });

type Viewer = 'owner' | 'operator';
interface Scenario {
  coding: boolean;
  providerSignedOut?: boolean;
  preflightFailed?: boolean;
}

function json(body: unknown) {
  return (route: Route) => route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) });
}

function authStatus(viewer: Viewer) {
  return viewer === 'owner'
    ? { profile: 'local', bootstrapRequired: false, authenticated: true, user: null }
    : { profile: 'networked', bootstrapRequired: false, authenticated: true, user: {
      id: 'u-operator', username: 'operator', displayName: 'Operator', role: 'operator', projects: ['*'],
      disabled: false, mustChangePassword: false, hasFactor: true, hasPasskey: false } };
}

async function stubApis(page: Page, viewer: Viewer, scenario: Scenario) {
  const now = Date.now();
  const observed = new Date(now - 5_000).toISOString();
  const freshUntil = new Date(now + 600_000).toISOString();
  const capability = (key: string, overrides: Record<string, unknown> = {}) => ({
    key, category: key.split(':')[0], advertisedStatus: 'ready', healthState: 'healthy', advertisedAt: observed,
    freshUntil, isFresh: true, consecutiveFailures: 0, affectedClaims: [], recoveryHistory: [], ...overrides,
  });
  const admission = { hostId: MACHINE, admissionState: 'open' };
  const snapshot = (runnerId: string, capabilities: unknown[]) => ({
    runnerId, name: runnerId, hostId: MACHINE, instanceId: `${runnerId}:1`, runnerVersion: '0.3.0',
    protocolVersion: 3, status: 'active', registeredAt: observed, lastSeenAt: observed, hostAdmission: admission,
    capabilities, roleMaxParallelism: 1, effectiveMaxParallelism: 1,
  });
  const review = snapshot(REVIEW, [
    capability('executor:review'), capability('provider-auth:codex'), capability('cli-execution:codex'),
    capability('model-acceptance:codex:gpt-5.5'),
  ]);
  const coding = snapshot(CODING, [
    capability('executor:coding'), capability('git:push'), capability('repository:credential-access'),
    capability('cli-execution:codex'),
    scenario.providerSignedOut
      ? capability('provider-auth:codex', { advertisedStatus: 'unavailable', healthState: 'unhealthy',
        signal: 'signed-out', consecutiveFailures: 3, detail: 'Not logged in.' })
      : capability('provider-auth:codex'),
    capability('model-acceptance:codex:gpt-5.5'),
  ]);
  const preflight = {
    projectId: 'PROJ-002', projectName: 'Agent Studio', registrationFingerprint: 'a'.repeat(64),
    repositoryUrl: 'https://example.invalid/agent-studio.git', fetchUrl: 'https://example.invalid/agent-studio.git',
    pushUrl: 'https://example.invalid/agent-studio.git', targetBranch: 'main',
    status: scenario.preflightFailed ? 'failed' : 'ready',
    detail: scenario.preflightFailed ? 'Temporary write to the registered origin was refused.' : 'Origin read and write proved.',
    checkedAt: observed,
  };
  const client = (id: string, extra: Record<string, unknown> = {}) => ({
    id, displayName: id, kind: 'service', registeredAt: observed, lastSeenAt: observed,
    runnerDaemonState: 'running', runnerActiveSlots: 0, runnerAvailableSlots: 1, ...extra,
  });

  await page.route('**/api/tasks', json([]));
  await page.route(/\/api\/v1\/studio\/board(?:\?|$)/, json({
    backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [], failedPickup: [],
    codeNotComplete: [], autoReview: [], humanReview: [], escalated: [], review: [], completed: [], archive: [],
    gitStateAt: null, stale: false,
  }));
  await page.route('**/api/v1/studio/auth/status', json(authStatus(viewer)));
  await page.route('**/api/auth/status', json(authStatus(viewer)));
  await page.route('**/api/crash-recovery/pending', json({ pending: [] }));
  await page.route('**/api/watch-paths', json([]));
  await page.route('**/api/v1/studio/runner/status', json({ projects: {} }));
  await page.route('**/api/runner/queue-starvation', json({
    active: false, waitingTaskCount: 0, availableSlots: 0, thresholdMinutes: 30,
    observedAt: new Date(now).toISOString(), oldestEnteredLaneAt: null, items: [],
  }));
  await page.route('**/api/cli/quota', json({ ttlMs: 600_000, snapshots: [] }));
  await page.route('**/api/clients', json([
    { id: 'local-default', displayName: 'operator-workstation', kind: 'human', registeredAt: observed, lastSeenAt: observed },
    client(REVIEW),
    ...(scenario.coding ? [client(CODING, { runnerGitStatus: 'ready', runnerGitCheckedAt: observed, runnerProjectPreflights: [preflight] })] : []),
  ]));
  await page.route('**/api/v1/management/remote-hosts', json(scenario.coding ? [coding, review] : [review]));
  await page.route('**/api/v1/management/links', json([]));
  await page.route('**/api/v1/management/host-releases', json({
    observedAt: observed, stable: { version: '0.3.0', commit: null, builtAt: null }, behindCount: 0, hosts: [],
  }));
  await page.route('**/api/v1/management/credential-view', json({ role: viewer, generatedAt: observed, accountNotices: [], rows: [] }));
  await page.route('**/api/v1/management/provider-refusals?days=14', json([]));
  await page.route('**/api/v1/management/runner-infrastructure-failures', json([]));
  await page.route('**/api/clients/*/telemetry?window=*', json({ clientId: CODING, window: '14d', points: [], findings: [] }));
  await page.route('**/api/dev-tools/flags', json({ updateStableEnabled: false, deleteE2EJobsEnabled: false }));
  await page.route('**/api/v1/workspaces*', json([]));
  await page.route('**/api/auth/sessions', json({ sessions: [] }));
}

async function openReadiness(page: Page, viewer: Viewer, scenario: Scenario): Promise<Locator> {
  await stubApis(page, viewer, scenario);
  const unauthorized: string[] = [];
  page.on('response', response => { if (response.status() === 401) unauthorized.push(response.url()); });
  await page.goto('/#/workspace/settings/environment');
  await dismissDevErrorDialog(page);
  // The list groups roles under their physical machine; the machine row comes first.
  const row = page.getByTestId('remote-host-primary-row').filter({ hasText: MACHINE }).first();
  await expect(row).toBeVisible().catch(error => {
    throw new Error(`${String(error)}\n401 responses: ${unauthorized.join(', ') || 'none'}`);
  });
  await row.click();
  const readiness = page.getByTestId('coding-readiness');
  await expect(readiness).toBeVisible();
  return readiness;
}

async function shoot(page: Page, target: Locator, name: string) {
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await target.scrollIntoViewIfNeeded();
    await target.screenshot({ path: join(SHOT_DIR, `${name}-${theme}--mocked.png`) });
  }
  await page.screenshot({ path: join(SHOT_DIR, `${name}-page-dark--mocked.png`) });
}

test.describe('Coding readiness on the host screen', () => {
  test.use({ serviceWorkers: 'block', actionTimeout: 60_000, navigationTimeout: 60_000 });
  test.describe.configure({ timeout: 480_000 });

  test.beforeEach(async ({ page }) => {
    mkdirSync(SHOT_DIR, { recursive: true });
    await page.setViewportSize({ width: 1600, height: 1400 });
    await page.addInitScript(() => { try { localStorage.setItem('atp.flag.vsCodeLayout', '0'); } catch { /* ignore */ } });
  });

  test('owner gets the coding-role device login as the next step while claims stay closed', async ({ page }) => {
    const readiness = await openReadiness(page, 'owner', { coding: true, providerSignedOut: true });
    await expect(readiness).toHaveAttribute('data-claims', 'closed');
    await expect(readiness.getByTestId('coding-proof-join')).toHaveAttribute('data-state', 'proved');
    await expect(readiness.getByTestId('coding-proof-join')).toContainText(CODING);
    await expect(readiness.getByTestId('coding-proof-provider')).toHaveAttribute('data-state', 'failed');
    // The review role's passed Codex login on the same machine does not count for coding.
    await expect(readiness.getByTestId('coding-proof-model')).toHaveAttribute('data-state', 'unknown');
    const next = readiness.getByTestId('coding-readiness-next-action');
    await expect(next).toHaveText('Sign in Codex on this coding role');
    await shoot(page, readiness, 'owner-provider-signed-out');

    await page.route('**/api/v1/management/device-logins', json({
      handle: 'device-login-mock', state: 'running', verificationUrl: 'https://example.invalid/device',
      userCode: 'ABCD-1234', sessionKey: 'session-mock', expiresAt: new Date(Date.now() + 900_000).toISOString(),
    }));
    await next.click();
    await expect(page.getByTestId('codex-sign-in-dialog')).toBeVisible();
  });

  test('operator sees the same proofs as metadata without Owner actions', async ({ page }) => {
    const readiness = await openReadiness(page, 'operator', { coding: true, providerSignedOut: true });
    await expect(readiness).toHaveAttribute('data-claims', 'closed');
    await expect(readiness.getByTestId('coding-proof-provider')).toHaveAttribute('data-state', 'failed');
    await expect(readiness.getByTestId('coding-readiness-waits-for-owner'))
      .toHaveText('Waits for the Owner: Sign in Codex on this coding role.');
    await expect(readiness.getByTestId('coding-readiness-next-action')).toHaveCount(0);
    await expect(readiness.locator('[data-testid^="coding-proof-action-"]')).toHaveCount(0);
    await expect(readiness.getByRole('button')).toHaveCount(0);
    await expect(readiness.getByRole('link')).toHaveCount(0);
    await shoot(page, readiness, 'operator-metadata-only');
  });

  test('a review-only machine never opens coding and asks the Owner for a coding join', async ({ page }) => {
    const readiness = await openReadiness(page, 'owner', { coding: false });
    await expect(readiness).toHaveAttribute('data-claims', 'closed');
    await expect(readiness.getByTestId('coding-proof-join')).toHaveAttribute('data-state', 'missing');
    await expect(readiness.getByTestId('coding-proof-join')).toContainText('review proofs never open coding');
    for (const key of ['executor', 'repository', 'provider', 'model']) {
      await expect(readiness.getByTestId(`coding-proof-${key}`)).toHaveAttribute('data-state', 'unknown');
    }
    await expect(readiness.getByTestId('coding-readiness-next-action')).toHaveAttribute('href', '#/workspace/settings/first-run');
    await shoot(page, readiness, 'owner-review-only-machine');
  });

  test('a failed repository proof keeps claims closed and links the project Git setup', async ({ page }) => {
    const readiness = await openReadiness(page, 'owner', { coding: true, preflightFailed: true });
    await expect(readiness).toHaveAttribute('data-claims', 'closed');
    await expect(readiness.getByTestId('coding-proof-repository')).toHaveAttribute('data-state', 'failed');
    await expect(readiness.getByTestId('coding-proof-repository')).toContainText('Temporary write to the registered origin was refused.');
    const next = readiness.getByTestId('coding-readiness-next-action');
    await expect(next).toHaveText('Open Agent Studio Git setup');
    await expect(next).toHaveAttribute('href', '#/projects/PROJ-002');
    await shoot(page, readiness, 'owner-repository-failed');
  });

  test('a fully proved coding role opens coding claims', async ({ page }) => {
    const readiness = await openReadiness(page, 'owner', { coding: true });
    await expect(readiness).toHaveAttribute('data-claims', 'open');
    for (const key of ['join', 'executor', 'repository', 'provider', 'model']) {
      await expect(readiness.getByTestId(`coding-proof-${key}`)).toHaveAttribute('data-state', 'proved');
    }
    await expect(readiness.getByTestId('coding-proof-model')).toContainText('Accepted: gpt-5.5.');
    await expect(readiness.getByTestId('coding-readiness-next')).toHaveCount(0);
    await shoot(page, readiness, 'owner-ready');
  });
});
