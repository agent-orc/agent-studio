import { checkStudioHint } from '../helpers/studio-hint';
import type { Locator, Page, Route } from '@playwright/test';
import { selectWorkspaceSettingsSection } from '../helpers/studio-nav';
import { spawnSync } from 'node:child_process';
import { mkdirSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { dismissDevErrorDialog, setSettledTheme, setTheme } from '../helpers/theme';
import { test, expect } from '../fixtures/dev-backend';
import { chooseFullStudio } from '../helpers/mobile-phone';

/**
 * Execution Hosts settings section (AGT-1921).
 *
 * The "Execution Hosts" section of the consolidated Workspace-settings home
 * lists every execution location - the operator's local machine and each remote
 * runner - in a sortable table with one compact row per host. Identity,
 * capabilities, connection, capacity, and deployment detail is disclosed below
 * the row and its open state survives reloads.
 *
 * Client lifecycle and activity come from the persisted Task Server API.
 *   - the rail exposes the "Execution Hosts" section and the overview card;
 *   - the section renders one primary row per host;
 *   - the header summary count reconciles to the visible rows (R3);
 *   - Drain and graceful Retire call the API, confirm impact, and preserve retired clients;
 *   - a #/workspace/settings/execution-hosts deep-link opens the section.
 */

const SHOT_DIR = process.env.JOB_RESULTS_DIR ?? process.env.OVERLAY_SHOT_DIR ?? '../results/remote-hosts';
const EVIDENCE_PHASE = process.env.EVIDENCE_PHASE ?? 'after';
const EVIDENCE_VIEWPORT_WIDTH = Number(process.env.EVIDENCE_VIEWPORT_WIDTH ?? 1600);

function settingsHome(page: Page) {
  return page.locator(
    '[data-testid="workspace-settings-inline"], [data-testid="workspace-settings-overlay"]',
  );
}

async function expandHost(host: Locator, summaryOnly = false) {
  await expect(host.getByTestId('remote-host-detail-row')).toBeVisible();
  if (!summaryOnly) {
    const sectionToggles = host.locator('[data-testid^="remote-host-detail-toggle-"]');
    for (let index = 0; index < await sectionToggles.count(); index++) {
      const section = sectionToggles.nth(index);
      if (await section.getAttribute('aria-expanded') !== 'true') await section.click();
    }
  }
}

async function stubBackgroundApis(page: Page) {
  const json = (body: unknown) => async (route: import('@playwright/test').Route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) });

  await page.route('**/api/tasks', json([]));
  await page.route(/\/api\/v1\/studio\/board(?:\?|$)/, json({
    backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [],
    failedPickup: [], codeNotComplete: [], autoReview: [], humanReview: [],
    escalated: [], review: [], completed: [], archive: [],
    gitStateAt: null, stale: false,
  }));
  await page.route('**/api/v1/studio/auth/status', json({ profile: 'local', bootstrapRequired: false, authenticated: true, user: null }));
  await page.route('**/api/auth/status', json({ profile: 'local', bootstrapRequired: false, authenticated: true, user: null }));
  await page.route('**/api/v1/management/credential-inventory', json({ generatedAt: new Date().toISOString(), items: [] }));
  await page.route('**/api/crash-recovery/pending', json({ pending: [] }));
  await page.route('**/api/watch-paths', json([{ name: 'agent-taskboard', path: 'C:/projects/agent-taskboard', rootPath: 'C:/projects' }]));
  await page.route('**/api/v1/studio/runner/status', json({ projects: {} }));
  await page.route('**/api/runner/queue-starvation', json({
    active: false,
    waitingTaskCount: 0,
    availableSlots: 0,
    thresholdMinutes: 30,
    observedAt: new Date().toISOString(),
    oldestEnteredLaneAt: null,
    items: [],
  }));
  await page.route('**/api/cli/quota', json({ ttlMs: 600_000, snapshots: [] }));
  const now = new Date().toISOString();
  await page.route('**/api/clients', json([
    { id: 'local-default', displayName: 'operator-workstation', kind: 'human', registeredAt: now, lastSeenAt: now },
    { id: 'agent-runner-01', displayName: 'agent-runner-01', kind: 'service', registeredAt: now, lastSeenAt: now,
      runnerGitStatus: 'ready', runnerGitCheckedAt: now, runnerDaemonState: 'running', runnerActiveSlots: 0, runnerAvailableSlots: 2 },
  ]));
  await page.route('**/api/host/filesystems', json({ host: 'studio-api', observedAt: now,
    level: 'warning', reason: 'Instance data at /data has 12.0 GiB free.',
    filesystems: [{ purpose: 'instance data', path: '/data', freeBytes: 12 * 1073741824,
      totalBytes: 100 * 1073741824, ownedBytes: { 'gate evidence': 5 * 1073741824 } }],
  }));
  await page.route('**/api/v1/management/remote-hosts', json([]));
  await page.route('**/api/v1/management/links', json([]));
  // AGT-2826: keep the release column deterministic; individual tests override
  // this route when they assert on drift.
  await page.route('**/api/v1/management/host-releases', json({
    observedAt: now, stable: { version: '0.3.0', commit: null, builtAt: null }, behindCount: 0, hosts: [],
  }));
  await page.route('**/api/v1/management/provider-refusals?days=14', json([{
    day: '2026-09-18',
    model: 'gpt-6-astra',
    count: 2,
    refusals: ['unsupported_parameter access_programs.cyber'],
  }]));
  await page.route('**/api/clients/*/telemetry?window=*', json({ clientId: 'mock', window: '14d', points: [{
    timestamp: now, cpuPercent: 7, load1: 0.1, load5: 0.1, load15: 0.1,
    memoryUsedBytes: 4_000_000_000, memoryTotalBytes: 16_000_000_000,
    swapInBytesPerSecond: 0, swapOutBytesPerSecond: 0, cpuStealPercent: 0, ioWaitPercent: 0,
    cpuCores: 4, activeSlots: 0,
  }], findings: [] }));
  await page.route('**/api/dev-tools/flags', json({ updateStableEnabled: false, deleteE2EJobsEnabled: false }));
  await page.route('**/api/v1/workspaces*', json([]));
}

async function stubOnlineJobsHub(page: Page) {
  await page.route('**/hubs/v1/studio/negotiate?*', route => route.fulfill({
    status: 200,
    contentType: 'application/json',
    body: JSON.stringify({
      negotiateVersion: 1,
      connectionId: 'execution-hosts-e2e',
      connectionToken: 'execution-hosts-e2e',
      availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }],
    }),
  }));
  await page.routeWebSocket('**/hubs/v1/studio*', socket => {
    socket.onMessage(message => {
      if (typeof message === 'string' && message.includes('"protocol":"json"')) socket.send(`{}\u001e`);
    });
  });
}

async function stubStandaloneJobsHub(page: Page) {
  let connection = 0;
  const polls = new Map<string, number>();
  await page.route('**/hubs/v1/studio/negotiate?*', route => {
    const id = `coding-handoff-${++connection}`;
    return route.fulfill({ json: {
      negotiateVersion: 1, connectionId: id, connectionToken: id,
      availableTransports: [{ transport: 'LongPolling', transferFormats: ['Text'] }],
    } });
  });
  await page.route(url => url.pathname === '/hubs/v1/studio', async route => {
    if (route.request().method() !== 'GET') return route.fulfill({ status: 200, body: '' });
    const id = new URL(route.request().url()).searchParams.get('id') ?? '';
    const poll = (polls.get(id) ?? 0) + 1;
    polls.set(id, poll);
    // LongPolling connects on the first poll and then reads the JSON handshake.
    if (poll > 2) await new Promise(resolve => setTimeout(resolve, 500));
    await route.fulfill({ status: 200, body: poll === 2 ? '{}\u001e' : '' });
  });
}

async function stubGroupedHostApis(page: Page, claimGate = false, oneShotRoute = false,
  postMerge?: { status: string; detail: string },
  expiredSignIn = false, sandboxChecks = false,
) {
  const now = new Date();
  const observed = now.toISOString();
  const codingObserved = new Date(now.getTime() - 1_000).toISOString();
  const releaseId = 'agt-2650b-20260812T064049Z-ca5cbd6ff';
  const retired = Array.from({ length: 4 }, (_, index) => ({
    id: `e2e-retired-${index + 1}`,
    displayName: `e2e-retired-${index + 1}`,
    kind: 'retired',
    registeredAt: observed,
    lastSeenAt: observed,
  }));
  const capability = (key: string) => ({
    key,
    category: 'executor',
    advertisedStatus: 'ready',
    healthState: 'healthy',
    advertisedAt: observed,
    freshUntil: new Date(now.getTime() + 180_000).toISOString(),
    isFresh: true,
    consecutiveFailures: 0,
    affectedClaims: [],
    recoveryHistory: [],
  });
  const admission = {
    hostId: 'agent-runner-01',
    admissionState: 'open',
    automaticDrainReason: null,
    automaticDrainAt: null,
    operatorDrainReason: null,
    operatorDrainAt: null,
  };

  await page.unroute('**/api/clients');
  await page.route('**/api/clients', route => route.fulfill({
    status: 200,
    contentType: 'application/json',
    body: JSON.stringify([
      {
        id: 'agent-runner-01', displayName: 'agent-runner-01', kind: 'service',
        registeredAt: observed, lastSeenAt: observed, runnerGitStatus: 'ready',
        runnerDaemonState: 'running', runnerActiveSlots: claimGate ? 7 : 0,
        runnerAvailableSlots: claimGate ? 3 : 2,
        runnerProjectPreflights: [{
          projectId: 'PROJ-016', projectName: 'Quality Studio',
          registrationFingerprint: 'a'.repeat(64), repositoryUrl: null,
          fetchUrl: null, pushUrl: null, targetBranch: 'develop', status: 'failed',
          detail: 'repositoryUrl is missing', checkedAt: observed,
        }],
      },
      {
        id: 'agent-runner-01-review', displayName: 'agent-runner-01-review', kind: 'service',
        registeredAt: observed, lastSeenAt: observed, runnerDaemonState: 'running',
        runnerActiveSlots: 0, runnerAvailableSlots: 6,
      },
      ...retired,
    ]),
  }));
  await page.unroute('**/api/clients/*/telemetry?window=*');
  await page.route('**/api/clients/*/telemetry?window=*', route => {
    const review = route.request().url().includes('agent-runner-01-review');
    const timestamp = review ? observed : codingObserved;
    return route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify({
        clientId: review ? 'agent-runner-01-review' : 'agent-runner-01',
        window: '14d',
        findings: [],
        points: [{
          timestamp,
          cpuPercent: review ? 37 : 61,
          load1: 3.7,
          load5: 3.5,
          load15: 3.1,
          memoryUsedBytes: 8_000_000_000,
          memoryTotalBytes: 16_000_000_000,
          swapInBytesPerSecond: 0,
          swapOutBytesPerSecond: 0,
          cpuStealPercent: 0,
          ioWaitPercent: 0,
          cpuCores: 8,
          activeSlots: claimGate && !review ? 7 : 0,
        }],
      }),
    });
  });
  await page.unroute('**/api/v1/management/remote-hosts');
  await page.route('**/api/v1/management/remote-hosts', route => route.fulfill({
    status: 200,
    contentType: 'application/json',
    body: JSON.stringify([
      {
        runnerId: 'agent-runner-01',
        name: 'agent-runner-01',
        hostId: 'agent-runner-01',
        instanceId: 'agent-runner-01:coding',
        runnerVersion: releaseId,
        protocolVersion: 3,
        status: 'active',
        registeredAt: observed,
        lastSeenAt: codingObserved,
        hostAdmission: admission,
        capabilities: [
          capability('executor:coding'),
          ...(sandboxChecks ? [{ ...capability('coding:codex-results-write'), category: 'coding', advertisedStatus: 'unavailable',
            detail: 'bwrap: No permissions to create a new namespace.' }] : []),
          ...(expiredSignIn ? [{
            ...capability('provider-auth:claude'), category: 'provider-auth', advertisedStatus: 'unavailable',
            signal: 'sign-in-expired', healthOutcome: 'credential_invalid', reason: 'Claude sign-in expired.',
          }] : []),
          ...(postMerge ? [{ ...capability('coding:post-merge'), advertisedStatus: postMerge.status, detail: postMerge.detail }] : []),
          ...Array.from({ length: 13 }, (_, index) => capability(`tool:${index + 1}`)),
        ],
        telemetry: {
          observedAt: codingObserved,
          cpuPercent: 61,
          memoryUsedBytes: 8_000_000_000,
          memoryTotalBytes: 16_000_000_000,
          cpuCores: 8,
          ...(claimGate ? { activeSlots: 7, claimLoadGate: {
            state: 'closed', loadPerCore: 5.51, threshold: 4,
            sustainedSeconds: 702, since: new Date(now.getTime() - 702_000).toISOString(), activeSlots: 7,
          } } : {}),
          ...(oneShotRoute ? { oneShotClaimRoute: {
            condition: 'claim-route-missing', statusCode: 404, backoffSeconds: 300,
            firstSeenAt: new Date(now.getTime() - 1_500_000).toISOString(), lastSeenAt: codingObserved,
            detail: 'POST /api/v1/one-shot-jobs/claim is not mapped on this server.',
          } } : {}),
        },
        roleMaxParallelism: claimGate ? 10 : 2,
        effectiveMaxParallelism: claimGate ? 10 : 2,
        installedClis: [
          {
            name: 'codex', version: '0.144.1', installPath: '/usr/local/bin/codex',
            checkedAt: codingObserved, targetVersion: '0.154.0', isBelowTarget: true,
          },
          {
            name: 'claude', version: '2.1.269', installPath: '/usr/local/bin/claude',
            checkedAt: codingObserved, targetVersion: '2.1.269', isBelowTarget: false,
          },
        ],
      },
      {
        runnerId: 'agent-runner-01-review',
        name: 'agent-runner-01-review',
        hostId: 'agent-runner-01',
        instanceId: 'agent-runner-01:review',
        runnerVersion: releaseId,
        protocolVersion: 3,
        status: 'active',
        registeredAt: observed,
        lastSeenAt: observed,
        hostAdmission: admission,
        capabilities: [capability('executor:review'),
          ...(sandboxChecks ? [{ ...capability('review:codex-checkout-read'), category: 'review' }] : [])],
        telemetry: {
          observedAt: observed,
          cpuPercent: 37,
          memoryUsedBytes: 8_000_000_000,
          memoryTotalBytes: 16_000_000_000,
          cpuCores: 8,
          reviewPlane: {
            observedAt: observed,
            cpuMax: '400000 100000',
            planeCpuCores: 4,
            cpuQuotaPercent: 400,
            hostCores: 12,
            workerEnvelopeCores: 2.4,
            workerEnvelopeCpuQuotaPercent: 480,
            currentCeiling: 2,
            rollingReviewDurationSeconds: 2453,
            throttledShare: 0.34,
            sustainedThrottling: true,
            alarmSuggestion: 'Raise the review role quota or lower the review ceiling.',
          },
        },
        roleMaxParallelism: 6,
        effectiveMaxParallelism: null,
        restartedAt: observed,
        reviewsLost: 6,
      },
    ]),
  }));
}

/** AGT-5680: three machines and the 1,640 cards another build graded, most of them accepted long ago. */
const GRADED_CARDS = 1_640;
const OPEN_GRADED_CARDS = 43;

async function stubThreeHostsAndGradedCards(page: Page, capabilityDelayMs = 0) {
  const observed = new Date().toISOString();
  const capability = (key: string, category: string, extra: Record<string, unknown> = {}) => ({
    key, category, advertisedStatus: 'ready', healthState: 'healthy', isFresh: true, advertisedAt: observed,
    freshUntil: new Date(Date.now() + 180_000).toISOString(), consecutiveFailures: 0, affectedClaims: [],
    recoveryHistory: [], ...extra,
  });
  const signIn = (identity: string, credentialHealth: string, signal: string) =>
    capability(`codex-sign-in:${identity}`, 'codex-sign-in', { identity, credentialHealth, signal });
  const hosts = [
    { runnerId: 'agent-runner-01', hostId: 'agent-runner-01', capabilities: [
      capability('executor:coding', 'executor'), signIn('1', 'valid', 'busy'), signIn('2', 'invalid', 'signed-out')] },
    { runnerId: 'agent-runner-02', hostId: 'agent-runner-02', capabilities: [capability('executor:coding', 'executor')] },
    // The client id of this machine differs from its host id; both open it.
    { runnerId: 'kori-coding-runner', hostId: 'kori-1', capabilities: [
      capability('executor:coding', 'executor'), signIn('1', 'valid', 'ok')] },
  ];
  await page.route('**/api/clients', route => route.fulfill({ json: hosts.map(host => ({
    id: host.runnerId, displayName: host.runnerId, kind: 'service', registeredAt: observed, lastSeenAt: observed,
    runnerGitStatus: 'ready', runnerDaemonState: 'running', runnerActiveSlots: 0, runnerAvailableSlots: 4,
  })) }));
  await page.route('**/api/v1/management/remote-hosts', async route => {
    await new Promise(done => setTimeout(done, capabilityDelayMs));
    await route.fulfill({ json: hosts.map(host => ({
      ...host, name: host.runnerId, instanceId: `${host.runnerId}:coding`, runnerVersion: '0.9.5', protocolVersion: 3,
      status: 'active', registeredAt: observed, lastSeenAt: observed, roleMaxParallelism: 4, effectiveMaxParallelism: 4,
      hostAdmission: { hostId: host.hostId, admissionState: 'open' },
    })) });
  });
  await page.route('**/api/v1/management/credential-view', route => route.fulfill({ json: {
    role: 'owner', generatedAt: observed, accountNotices: [], rows: [] } }));
  const openLanes = ['5-human-review', '5e-escalated', '3-progress'];
  const newest = Date.parse('2026-12-29T07:00:00Z');
  await page.route('**/api/v1/management/host-releases/off-stable-grades', route => route.fulfill({
    json: Array.from({ length: GRADED_CARDS }, (_, index) => {
      // Every fourth of the newest cards still waits; the rest were accepted.
      const open = index % 4 === 0 && index / 4 < OPEN_GRADED_CARDS;
      return {
        taskKey: `AGT-${5_600 - index}`, id: `AGT-${5_600 - index}`, projectName: 'agent-taskboard',
        title: open ? `Card that still waits for a decision ${index / 4 + 1}` : `Card accepted earlier ${index + 1}`,
        lane: open ? openLanes[(index / 4) % 3] : '6-completed', attemptId: `review_${index}`,
        gradedAt: new Date(newest - index * 1_800_000).toISOString(),
        workerReleaseId: '20261105T1059Z-review-b9a3a90d6895',
        notice: 'graded by release 20261105T1059Z-review-b9a3a90d6895 (commit b9a3a90), which differs from Stable 0.9.5 (38b28d1)',
      };
    }),
  }));
}

test.describe('Execution Hosts settings section', () => {
  test.use({ serviceWorkers: 'block' });
  // The dev-backend fixture may compile the API from a cold worktree.
  test.describe.configure({ timeout: 480_000 });

  test.beforeEach(async ({ page }, testInfo) => {
    const renewalCase = testInfo.title.includes('API-key renewal pending');
    if (renewalCase) {
      testInfo.setTimeout(600_000);
      page.setDefaultTimeout(60_000);
    }
    mkdirSync(SHOT_DIR, { recursive: true });
    await page.setViewportSize({ width: 1600, height: 950 });
    await stubBackgroundApis(page);
    await stubOnlineJobsHub(page);
    if (renewalCase) await page.goto('/', { waitUntil: 'commit', timeout: 60_000 });
    else {
      await page.goto('/');
      await page.waitForLoadState('domcontentloaded');
    }
    await page.waitForTimeout(400);
    await dismissDevErrorDialog(page);
  });

  test('shows the Codex sandbox checks on the host', async ({ page }) => {
    const errors: string[] = [];
    await page.emulateMedia({ reducedMotion: 'reduce' });
    await page.route('**/api/projects/agent-taskboard/deploy/lanes', route => route.fulfill({ json: [] }));
    await page.route('**/api/v1/management/credential-view', route => route.fulfill({ json: {
      role: 'owner', generatedAt: new Date().toISOString(), accountNotices: [], rows: [],
    } }));
    page.on('pageerror', error => errors.push(error.message));
    page.on('console', message => {
      if (message.type() === 'error') errors.push(message.location().url + ' ' + message.text());
    });
    await chooseFullStudio(page);
    await stubGroupedHostApis(page, false, false, undefined, false, true);
    await page.goto('/#/workspace/settings/execution-hosts');
    const panel = page.getByTestId('remote-hosts-panel');
    await panel.getByRole('button', { name: /^Coding · agent-runner-01 / }).click();
    const detail = panel.getByTestId('remote-host-detail-row');
    const toggle = detail.getByTestId('remote-host-detail-toggle-capabilities');
    await expect(toggle).toContainText('Codex research: Cannot write results');
    await toggle.click();
    const section = detail.getByTestId('remote-host-detail-section-capabilities');
    await expect(section).toContainText('Allow the Codex sandbox on this host');
    await expect(section).toContainText('bwrap: No permissions to create a new namespace.');
    await expect(section).toContainText('Codex review: Can read checkout');
    await expect(section.getByTestId('remote-host-detail-toggle-capabilities')).toBeVisible();
    for (const width of [1600, 390]) {
      await page.setViewportSize({ width, height: width === 390 ? 844 : 950 });
      for (const theme of ['light', 'dark'] as const) {
        await setSettledTheme(page, theme);
        const checks = section.locator('app-host-sandbox-checks');
        await checks.evaluate(element => element.scrollIntoView({ block: 'center', behavior: 'instant' }));
        const status = await checks.getByText('Codex research: Cannot write results').boundingBox();
        const error = await checks.getByText('bwrap:', { exact: false }).boundingBox();
        if (!status || !error) throw new Error('Missing sandbox verdict or diagnostic');
        if (width === 390) expect(error.y).toBeGreaterThanOrEqual(status.y + status.height);
        const bounds = await section.evaluate(element => ({
          section: element.scrollWidth - element.clientWidth,
          page: document.documentElement.scrollWidth - window.innerWidth,
          left: element.getBoundingClientRect().left,
          right: element.getBoundingClientRect().right,
        }));
        const cli = await section.getByTestId('remote-host-cli-versions').boundingBox();
        if (!cli) throw new Error('Missing CLI versions below sandbox checks');
        const top = await section.evaluate(element => element.getBoundingClientRect().top);
        const clip = { x: bounds.left, y: top, width: bounds.right - bounds.left, height: cli.y - top };
        await page.screenshot({ clip, path: join(SHOT_DIR, `host-${EVIDENCE_PHASE}-${width}-${theme}.png`) });
        expect.soft(bounds.section).toBeLessThanOrEqual(1);
        expect.soft(bounds.page).toBeLessThanOrEqual(1);
        expect.soft(bounds.left).toBeGreaterThanOrEqual(-1);
        expect.soft(bounds.right).toBeLessThanOrEqual(width + 1);
      }
    }
    expect(errors).toEqual([]);
  });

  test('shows Claude sign-in expired on the host and in Needs you', async ({ page }) => {
    await stubGroupedHostApis(page, false, false, undefined, true);
    await page.route('**/api/v1/management/credential-inventory', route => route.fulfill({
      json: {
        generatedAt: new Date().toISOString(),
        items: [{
          id: 'provider-login:agent-runner-01:claude', category: 'provider', hostId: 'agent-runner-01',
          kind: 'claude_native_login', label: 'claude sign-in expired on agent-runner-01',
          state: 'missing', detail: 'Claude sign-in expired. Renew the host credential.',
        }],
      },
    }));
    await page.goto('/#/workspace/settings/execution-hosts');
    const panel = page.getByTestId('remote-hosts-panel');
    await panel.getByRole('button', { name: /^Coding · agent-runner-01 / }).click();
    const detail = panel.getByTestId('remote-host-detail-row');
    await detail.getByTestId('remote-host-detail-toggle-capabilities').click();
    const auth = detail.getByTestId('remote-host-provider-auth-claude');
    await expect(auth).toContainText('Claude: sign-in expired');
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await detail.getByTestId('remote-host-detail-section-capabilities').screenshot({
        path: join(SHOT_DIR, `claude-sign-in-expired-${theme}.png`),
      });
    }

    await page.goto('/');
    await page.getByTestId('studio-attention-trigger').click();
    const notices = page.getByRole('region', { name: 'Notices' });
    await notices.getByRole('button', { name: /^Notices / }).click();
    await expect(notices.getByText('claude sign-in expired on agent-runner-01', { exact: true })).toBeVisible();
    await notices.screenshot({ path: join(SHOT_DIR, 'claude-sign-in-expired-needs-you.png') });
  });

  test('networked profile shows the measured API host without seeded phantom runners', async ({ page }) => {
    const networkedAuth = {
      profile: 'networked', bootstrapRequired: false, authenticated: true,
      user: { id: 'operator', username: 'operator', displayName: 'Operator', role: 'owner',
        projects: ['agent-taskboard'], disabled: false, mustChangePassword: false },
    };
    const respond = (route: Route) => route.fulfill({
      status: 200, contentType: 'application/json',
      body: JSON.stringify(networkedAuth),
    });
    await page.route('**/api/auth/sessions', route => route.fulfill({
      status: 200, contentType: 'application/json', body: JSON.stringify({ sessions: [] }),
    }));
    await page.route('**/api/auth/status', respond);
    await page.route('**/api/v1/studio/auth/status', respond);
    await page.reload();
    await page.goto('/#/workspace/settings/execution-hosts');
    await dismissDevErrorDialog(page);
    await expect(page.getByTestId('remote-hosts-panel')).toBeVisible();
    await expect(page.getByTestId('remote-host-card')).toHaveCount(1);
    await expect(page.getByText('Local machine')).toHaveCount(0);
    await expect(page.getByText('agent-runner-01')).toHaveCount(0);
    const api = page.getByTestId('remote-host-card').filter({ hasText: 'studio-api' });
    await expandHost(api);
    const filesystems = api.getByTestId('remote-host-filesystems');
    await expect(filesystems).toContainText('/data');
    await expect(filesystems).toContainText('gate evidence');
    await filesystems.scrollIntoViewIfNeeded();
    await page.screenshot({ path: join(SHOT_DIR, 'networked-hosts-no-phantoms.png'), fullPage: false });
  });

  test('fresh local profile has no invented remote machine', async ({ page }) => {
    await page.unroute('**/api/clients');
    await page.route('**/api/clients', route => route.fulfill({
      status: 200, contentType: 'application/json', body: '[]',
    }));
    await page.reload();
    await page.goto('/#/workspace/settings/execution-hosts');
    const panel = page.getByTestId('remote-hosts-panel');
    await expect(panel).toBeVisible();
    await expect(panel.getByTestId('remote-host-primary-row')).toHaveCount(1);
    await expect(panel.getByText('agent-runner-01')).toHaveCount(0);
    const output = process.env.JOB_RESULTS_DIR ?? SHOT_DIR;
    mkdirSync(output, { recursive: true });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await panel.screenshot({ path: join(output, `fresh-environment--${theme}.png`) });
    }
    await page.setViewportSize({ width: 390, height: 844 });
    await panel.screenshot({ path: join(output, 'fresh-environment--390px.png') });
  });

  for (const { status, label, capabilityDetail, reason } of [
    { status: 'unavailable', label: 'Excluded', capabilityDetail: 'Worker resource envelope unavailable.',
      reason: 'Worker resource envelope unavailable.' },
    { status: 'ready', label: 'Enabled', capabilityDetail: 'test-envelope=worker',
      reason: 'worker envelope' },
    { status: 'ready', label: 'Enabled', capabilityDetail: 'test-envelope=unavailable; container memory.max=8589934592 bytes, plan requires 17179869184 bytes',
      reason: 'container memory.max=8589934592 bytes, plan requires 17179869184 bytes' },
    { status: 'ready', label: 'Enabled', capabilityDetail: 'test-envelope=container; PROJ-002 grant renewal (409): Window grant expired.',
      reason: 'PROJ-002 grant renewal (409): Window grant expired.' },
  ]) {
    test(`shows after-merge capacity for ${capabilityDetail}`, async ({ page }) => {
      await page.route('**/api/v1/management/credential-view', route => route.fulfill({
        json: { role: 'owner', generatedAt: new Date().toISOString(), accountNotices: [], rows: [] },
      }));
      const errors: string[] = [];
      page.on('pageerror', error => errors.push(error.message));
      page.on('console', entry => {
        if (entry.type() === 'error') errors.push(entry.location().url + ' ' + entry.text());
      });
      await stubGroupedHostApis(page, false, false, { status, detail: capabilityDetail });
      await page.goto('/#/workspace/settings/environment');
      const panel = page.getByTestId('remote-hosts-panel');
      const coding = panel.getByRole('button', { name: /^Coding · agent-runner-01 / });
      await expect(coding).toBeVisible({ timeout: 60_000 });
      await coding.click();
      const detail = panel.getByTestId('remote-host-detail-row');
      await expect(detail.getByTestId('remote-host-post-merge')).toHaveText(label);
      await detail.getByTestId('remote-host-detail-toggle-capacity').click();
      const capacity = detail.getByTestId('remote-host-detail-section-capacity');
      await expect(capacity.getByTestId('remote-host-post-merge-refusal')).toContainText(reason);
      await expect(capacity.getByTestId('remote-host-post-merge-refusal')).not.toContainText('test-envelope=');
      if (!capabilityDetail.includes('container')) {
        expect(errors).toEqual([]);
        return;
      }
      const sizing = capabilityDetail.startsWith('test-envelope=unavailable');
      if (!sizing) await expect(capacity.getByTestId('remote-host-post-merge-refusal')).toContainText('container envelope');
      const phase = sizing ? 'limit' : 'after';
      const output = process.env.JOB_RESULTS_DIR ?? SHOT_DIR;
      mkdirSync(output, { recursive: true });
      for (const width of [1440, 390]) {
        await page.setViewportSize({ width, height: 900 });
        for (const theme of ['light', 'dark'] as const) {
          await setTheme(page, theme);
          const bounds = await capacity.evaluate((element) => ({
            overflow: element.scrollWidth - element.clientWidth,
            pageOverflow: document.documentElement.scrollWidth - window.innerWidth,
          }));
          expect(bounds.overflow).toBeLessThanOrEqual(1);
          expect(bounds.pageOverflow).toBeLessThanOrEqual(1);
          await capacity.screenshot({ path: join(output, `host-${phase}-${width}-${theme}.png`) });
        }
      }
      expect(errors).toEqual([]);
    });
  }

  test('hosts, topology, installation and history render at readable sizes in both themes', async ({ page }) => {
    await stubGroupedHostApis(page);
    await page.setViewportSize({ width: 1600, height: 900 });
    await page.getByTestId('studio-nav-settings').click();
    await selectWorkspaceSettingsSection(page, 'security', 'remote-hosts');
    const panel = page.getByTestId('remote-hosts-panel');
    const output = process.env.JOB_RESULTS_DIR ?? SHOT_DIR;
    mkdirSync(output, { recursive: true });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      for (const [view, toggle] of [
        ['hosts', 'environment-list-toggle'],
        ['topology', 'environment-map-toggle'],
        ['installation', 'environment-installation-toggle'],
        ['history', 'environment-history-toggle'],
      ] as const) {
        await panel.getByTestId(toggle).click();
        if (view === 'hosts') {
          await expect(panel.getByTestId('remote-host-primary-row').first()).toBeVisible();
          await expect(panel.getByTestId('remote-host-detail-row')).toBeVisible();
          const first = await panel.getByTestId('remote-host-primary-row').first().boundingBox();
          expect(first?.y ?? 900).toBeLessThan(900);
        }
        const small = await panel.locator('*').evaluateAll(elements => elements.filter(element => {
          const style = getComputedStyle(element);
          const box = element.getBoundingClientRect();
          return box.width > 0 && box.height > 0 && Number.parseFloat(style.fontSize) < 12;
        }).slice(0, 8).map(element => `${element.tagName}.${element.className}: ${getComputedStyle(element).fontSize}`));
        expect(small, `${theme} ${view} has small text`).toEqual([]);
        await panel.screenshot({ path: join(output, `environment-${view}-${theme}.png`) });
      }
    }
    await panel.getByTestId('environment-map-toggle').click();
    await panel.getByTestId('environment-topology-point').filter({ hasText: 'agent-runner-01' }).first().click();
    await expect(panel.getByTestId('environment-list-toggle')).toHaveAttribute('aria-pressed', 'true');
    await expect(panel.getByTestId('remote-host-detail-row')).toBeVisible();
    await page.emulateMedia({ reducedMotion: 'reduce' });
    for (const width of [900, 390]) {
      await page.setViewportSize({ width, height: 900 });
      await expect.poll(() => page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
    }
    await panel.getByRole('button', { name: 'Back to hosts' }).click();
    await expect(panel.getByTestId('remote-hosts-table')).toBeVisible();
    await panel.getByTestId('remote-host-primary-row').first().click();
    await expect(panel.getByTestId('remote-host-detail-row')).toBeVisible();
  });

  test('five matching role failures become one cause while list rows stay equal height', async ({ page }) => {
    const now = new Date().toISOString();
    const reason = 'HTTP 524: Task Server route unavailable. '.repeat(8);
    const runners = Array.from({ length: 5 }, (_, index) => ({
      runnerId: `role-${index}`, name: `role-${index}`, hostId: `machine-${index}`,
      instanceId: `role-${index}:coding`, runnerVersion: '1.0', protocolVersion: 3,
      status: 'active', registeredAt: now, lastSeenAt: now,
      hostAdmission: { hostId: `machine-${index}`, admissionState: 'open' },
      capabilities: [], roleMaxParallelism: 2,
      telemetry: { observedAt: now, taskServerConnectionStatus: 'unreachable',
        taskServerConnectionObservedAt: now, taskServerConnectionFailureStartedAt: now,
        taskServerConnectionConsecutiveFailures: 2, taskServerConnectionLastError: reason },
    }));
    await page.unroute('**/api/v1/management/remote-hosts');
    await page.route('**/api/v1/management/remote-hosts', route => route.fulfill({
      status: 200, contentType: 'application/json', body: JSON.stringify(runners),
    }));
    await page.unroute('**/api/clients');
    await page.route('**/api/clients', route => route.fulfill({
      status: 200, contentType: 'application/json', body: JSON.stringify(runners.map(runner => ({
        id: runner.runnerId, displayName: runner.name, kind: 'service', registeredAt: now, lastSeenAt: now,
      }))),
    }));
    await page.goto('/#/workspace/settings/execution-hosts');
    const attention = page.getByTestId('environment-attention');
    await attention.getByRole('button').first().click();
    const matching = attention.getByTestId('environment-attention-cause').filter({ hasText: 'HTTP 524' });
    await expect(matching).toHaveCount(1);
    await expect(matching).toContainText('5');
    const heights = await page.getByTestId('remote-hosts-table').locator('[data-host-row]').evaluateAll(rows =>
      rows.map(row => row.getBoundingClientRect().height));
    expect(new Set(heights).size).toBe(1);
  });

  test('Security and T2 exposes the Execution Hosts section', async ({ page }) => {
    await page.getByTestId('studio-nav-settings').click();
    await expect(settingsHome(page)).toBeVisible();
    await page.getByTestId('workspace-settings-group-security').click();
    await expect(page.getByTestId('workspace-settings-rail-remote-hosts')).toBeVisible();
    await expect(page.getByTestId('workspace-settings-rail-remote-hosts')).toContainText('Environment');
  });

  test('responsive Environment geometry, status bar and local credential route at 1280 and 390', async ({ page }) => {
    await stubGroupedHostApis(page);
    let inventoryRequests = 0;
    await page.route('**/api/v1/management/credential-inventory', route => {
      inventoryRequests++;
      return route.fulfill({ status: 404 });
    });
    const output = process.env.JOB_RESULTS_DIR ?? SHOT_DIR;
    mkdirSync(output, { recursive: true });
    for (const width of [1280, 390]) {
      await page.setViewportSize({ width, height: 800 });
      await page.goto('/#/workspace/settings/execution-hosts');
      const panel = page.getByTestId('remote-hosts-panel');
      await expect(panel).toBeVisible();
      if (width === 1280) await expect(page.getByTestId('studio-sidebar')).toBeVisible();
      else await expect(page.getByTestId('studio-sidebar')).toBeHidden();
      const header = panel.locator('app-environment-header');
      await header.scrollIntoViewIfNeeded();
      await expect(header).toBeInViewport();
      const geometry = await header.evaluate(element => {
        const head = element.querySelector('header')!;
        const intro = head.children[0].getBoundingClientRect();
        const actions = head.children[1].getBoundingClientRect();
        const content = element.getBoundingClientRect();
        return { wraps: actions.top >= intro.bottom - 1, width: content.width,
          right: actions.right, contentRight: content.right };
      });
      if (geometry.width <= 760) expect(geometry.wraps).toBe(true);
      expect(geometry.right).toBeLessThanOrEqual(geometry.contentRight + 1);
      await expect(panel.getByTestId('remote-host-primary-row').first()).toBeVisible();
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
      const bar = page.getByTestId('status-bar');
      // The phone has no status bar (AGT-5489).
      if (width === 390) await expect(bar).toBeHidden();
      else {
        const usage = bar.getByTestId('footer-usage-cost');
        await usage.scrollIntoViewIfNeeded();
        await expect(usage).toBeInViewport();
        const fits = await usage.evaluate(el => {
          const item = el.getBoundingClientRect();
          const bar = el.closest('[data-testid="status-bar"]')!.getBoundingClientRect();
          return { whiteSpace: getComputedStyle(el).whiteSpace, height: item.height,
            top: item.top, bottom: item.bottom, barTop: bar.top, barBottom: bar.bottom };
        });
        expect(fits.whiteSpace).toBe('nowrap');
        expect(fits.top).toBeGreaterThanOrEqual(fits.barTop - 1);
        expect(fits.bottom).toBeLessThanOrEqual(fits.barBottom + 1);
        for (const id of ['status-bar-running', 'footer-usage-cost']) {
          const item = bar.getByTestId(id);
          await expect(item).toHaveCSS('white-space', 'nowrap');
        }
      }
      if (width === 1280) await expect(page.getByTestId('studio-nav-settings')).toBeVisible();
      else await expect(page.getByTestId('studio-nav-menu')).toBeVisible();
      await page.screenshot({ path: join(output, `environment-responsive-${width}-light.png`), animations: 'disabled' });
      await setTheme(page, 'dark');
      await page.screenshot({ path: join(output, `environment-responsive-${width}-dark.png`), animations: 'disabled' });
      await setTheme(page, 'light');
      await page.goto('/#/workspace/settings/credentials');
      await expect(page.getByTestId('credential-inventory')).toContainText('Credential inventory unavailable.');
      expect(inventoryRequests).toBeGreaterThan(0);
    }
  });

  test('Environment map shows configured machines, connections, details, and narrow fallback', async ({ page }) => {
    const errors: string[] = [];
    page.on('pageerror', error => errors.push(error.message));
    await page.route('**/api/v1/management/credential-inventory', route => route.fulfill({
      contentType: 'application/json', body: JSON.stringify({ generatedAt: new Date().toISOString(), items: [
        { id: 'write', category: 'repository', hostId: 'agent-runner-01', kind: 'github_deploy_key',
          label: 'Coding key', scopes: ['coding:execution'], repository: 'github.com/team/repo', permission: 'write',
          expiresAt: null, lastUseAt: null, state: 'ok', required: true, detail: '', affectedCards: [] },
      ] }),
    }));
    await page.unroute('**/api/v1/management/remote-hosts');
    await page.route('**/api/v1/management/remote-hosts', route => route.fulfill({
      contentType: 'application/json', body: JSON.stringify([{
        runnerId: 'agent-runner-01', name: 'agent-runner-01', hostId: 'agent-runner-01',
        instanceId: 'agent-runner-01:coding', runnerVersion: '0.3.0', protocolVersion: 3,
        status: 'active', registeredAt: new Date().toISOString(), lastSeenAt: new Date().toISOString(),
        hostAdmission: { hostId: 'agent-runner-01', admissionState: 'open' }, capabilities: [],
      }]),
    }));
    await page.route('**/api/v1/management/environment', route => route.fulfill({
      contentType: 'application/json', body: JSON.stringify({
        controlHost: 'TUFI2', installationId: 'studio', mode: 'reverse-ssh-transition',
        routes: [{ runnerId: 'agent-runner-01', route: 'reverse-ssh' }],
        machines: [
          { id: 'control', name: 'TUFI2', components: [
            { id: 'studio', name: 'Studio', role: 'control', kind: 'service' },
          ] },
          { id: 'agent-runner-01', name: 'agent-runner-01', components: [
            { id: 'integrator', name: 'Integrator', role: 'integration', kind: 'service' },
            { id: 'engine', name: 'Engine', role: 'control', kind: 'container' },
            { id: 'link', name: 'Tunnel service', role: 'link', kind: 'service' },
          ] },
          { id: 'kori', name: 'KORI', components: [1, 2, 3].map(index => ({
            id: `review-${index}`, name: `Review container ${index}`, role: 'review', kind: 'container',
          })) },
          { id: 'website-vm', name: 'website-vm', components: [
            { id: 'website', name: 'Website service', role: 'control', kind: 'service' },
          ] },
        ],
        gateHost: 'KORI', gateSlots: { busy: 1, total: 3 },
        taskServer: { version: '0.3.0', commit: null },
        engine: { state: 'ready', lastContact: new Date().toISOString(), engineId: 'engine-1' },
      }),
    }));
    // Reload so the replacement inventory and host fixtures are fetched.
    await page.reload();
    await page.goto('/#/workspace/settings/environment');
    await dismissDevErrorDialog(page);
    await page.getByTestId('environment-map-toggle').click();
    const map = page.getByTestId('environment-map');
    await expect(map).toBeVisible();
    await expect(map.getByTestId('environment-topology-point').filter({ hasText: 'TUFI2' })).toBeVisible();
    await expect(map.getByTestId('environment-topology-point').filter({ hasText: 'KORI' })).toContainText('Unknown · gate');
    await expect(map.getByTestId('environment-topology-point').filter({ hasText: 'website-vm' })).toBeVisible();
    await expect(map.getByTestId('environment-connection').filter({ hasText: 'reverse tunnel' })).toBeVisible();
    await expect(map.getByTestId('environment-connection').filter({ hasText: 'SSH gate transport' })).toBeVisible();
    for (const width of [1280, 1920]) {
      await page.setViewportSize({ width, height: 950 });
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await expect(map).toBeVisible();
        await page.screenshot({ path: join(SHOT_DIR, `environment-map-${width}-${theme}--mocked.png`), animations: 'disabled' });
      }
    }
    await page.reload();
    await expect(page.getByTestId('environment-map')).toBeVisible();
    await map.getByRole('button', { name: 'Open agent-runner-01 in Hosts' }).click();
    await expect(page.getByTestId('remote-host-detail-row')).toBeVisible();
    await expect(page.getByTestId('environment-repository-access')).toContainText('writes');
    await page.setViewportSize({ width: 900, height: 800 });
    await page.getByTestId('environment-map-toggle').evaluate((button: HTMLElement) => button.click());
    await expect(map).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
    await map.getByRole('button', { name: 'Open agent-runner-01 in Hosts' }).click();
    await expect(map).toBeHidden();
    await expect(page.getByRole('button', { name: 'Back to hosts' })).toBeVisible();
    await page.getByRole('button', { name: 'Back to hosts' }).click();
    await expect(page.getByTestId('remote-hosts-table')).toBeVisible();
    expect(errors).toEqual([]);
  });

  test('shows open operational stalls in Execution Hosts', async ({ page }) => {
    await page.route('**/api/watcher/stalls', route => route.fulfill({
      status: 200, contentType: 'application/json', body: JSON.stringify({ count: 2, cases: [
        { id: 'WCH-1', project: '_workspace', subject: 'host:agent-runner-01', severity: 'critical', affectedCards: ['AGT-1'], blockedCount: 1,
          lastSummary: 'Host exceeds its CPU target.', suggestedAction: 'Reduce admission or move work.', sinceUtc: '2026-10-16T19:00:00Z' },
        { id: 'WCH-2', project: '_workspace', subject: 'container:engine-host:engine', severity: 'critical', affectedCards: [],
          lastSummary: 'Engine image differs from the release.', suggestedAction: 'Reconcile the running image.' },
      ] }),
    }));
    await page.route('**/api/watcher/interventions?limit=50', route => route.fulfill({
      status: 200, contentType: 'application/json', body: JSON.stringify({ count: 1, interventions: [{
        receipt: {
          id: 'si-overload-1', subject: 'host:agent-runner-01', action: 'lower-admission',
          autonomy: 'A1', status: 'applied',
          observed: 'runner-01 load was 46 on 12 cores with 8 admitted runs.',
          done: 'I lowered admission from 8 to 6; running work continues.',
          why: 'New work waits until the host has capacity.', before: '8 admitted runs', after: '6 admitted runs',
          undo: 'Undo restores 8 in Environment > Capacity.', chain: [], undoable: true,
        }, kind: 'host-overload', host: 'agent-runner-01', project: '_workspace', decidedBy: 'engine',
        decidedAtUtc: '2026-10-16T19:51:00Z', affectedCards: ['AGT-1'], headline: 'Admission lowered',
      }] }),
    }));
    await page.reload();
    await page.goto('/#/workspace/settings/execution-hosts');
    const attention = page.getByTestId('environment-attention');
    await expect(attention).toBeVisible();
    await attention.getByRole('button').first().click();
    await expect(attention).toContainText('Host exceeds its CPU target.');
    await expect(attention).toContainText('Engine image differs from the release.');
    await page.getByTestId('environment-history-toggle').click();
    await expect(page.getByTestId('stall-interventions')).toContainText('46 on 12 cores');
    await expect(page.getByTestId('stall-intervention-undo')).toBeVisible();
    const directory = process.env.JOB_RESULTS_DIR ?? SHOT_DIR;
    mkdirSync(directory, { recursive: true });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.screenshot({ path: join(directory, `operational-stalls-${theme}.png`), animations: 'disabled' });
    }
  });

  test('gate capacity edit shows current use and saves without a restart', async ({ page }) => {
    await stubGroupedHostApis(page);
    await page.route('**/api/system/execution-infrastructure', route => route.fulfill({
      status: 200, contentType: 'application/json', body: JSON.stringify({
        gate: { host: 'kori-gate', transport: 'ssh', busy: 2, total: 5,
          reachability: 'reachable', lastReachedAt: null, lastFailureAt: null,
          capacity: { slots: 5, processorsPerGate: 6, hostCores: 30,
            allowOversubscription: false }, capacitySource: 'configuration', workers: [] },
        taskServer: 'local monolith', workstation: 'operator-workstation',
        engine: { state: 'not-required', required: false, lastContact: null, lastEngineId: null },
      }),
    }));
    let saved: Record<string, unknown> | null = null;
    await page.route('**/api/system/gate-capacity', async route => {
      saved = route.request().postDataJSON() as Record<string, unknown>;
      await route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ capacity: saved }) });
    });
    await page.goto('/#/workspace/settings/execution-hosts');
    const panel = page.getByTestId('remote-hosts-panel');
    await panel.getByTestId('environment-installation-toggle').click();
    const form = page.getByTestId('gate-capacity-settings');
    await expect(form).toContainText('2 of 5 reported host slots in use');
    await form.locator('input[name="slots"]').fill('4');
    await expect(form).toContainText('2 of 5 reported host slots in use');
    await form.getByRole('button', { name: 'Save gate capacity' }).click();
    await expect(form).toContainText('Saved');
    await expect(form).toContainText('2 of 5 reported host slots in use');
    await expect(page.getByTestId('remote-gate-host')).toContainText('2 / 5 slots');
    expect(saved).toMatchObject({ slots: 4, processorsPerGate: 6, hostCores: 30,
      allowOversubscription: false });
    const directory = process.env.JOB_RESULTS_DIR ?? SHOT_DIR;
    mkdirSync(directory, { recursive: true });
    for (const width of [768, 1280]) {
      await page.setViewportSize({ width, height: 900 });
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await expect(form).toBeVisible();
        await form.screenshot({ path: join(directory, `gate-capacity-${width}-${theme}--mocked.png`),
          animations: 'disabled' });
      }
    }
  });

  test('local profile avoids Task Server checkpoints and shows gate capacity at three widths in both themes', async ({ page }) => {
    const liveInfrastructure = await page.request.get('/api/system/execution-infrastructure');
    expect(liveInfrastructure.ok()).toBe(true);
    expect((await liveInfrastructure.json()).gate.total).toBeGreaterThan(0);
    await stubGroupedHostApis(page);
    await page.route('**/api/crash-recovery/pending', route => route.fulfill({
      status: 200, contentType: 'application/json', body: JSON.stringify({ pending: Array.from({ length: 5 }, (_, index) => ({
        id: `recovery-${index}`, projectName: 'fixture', jobId: `AGT-${index}`,
        reason: 'Changes found after restart', repoRoot: '/tmp/fixture', message: 'Recovery',
        files: ['src/example.ts'], createdAt: '2026-10-16T08:00:00Z', classification: 'review',
      })) }),
    }));
    await page.route('**/api/system/execution-infrastructure', route => route.fulfill({
      status: 200, contentType: 'application/json', body: JSON.stringify({
        gate: { host: 'kori-gate', transport: 'pull', busy: 1, total: 3, reachability: 'reachable',
          lastReachedAt: '2026-10-16T08:00:00Z', lastFailureAt: null,
          workers: [{ id: 'gate-1', name: 'kori-gate', slots: 3, busy: 1,
            lastHeartbeat: '2026-10-16T08:00:00Z', currentRun: 'gate-run-1' }] },
        taskServer: 'local monolith', engine: { state: 'not-required', required: false, lastContact: null, lastEngineId: null },
        workstation: 'operator-workstation',
      }),
    }));
    const checkpointRequests: string[] = [];
    page.on('request', request => {
      if (/\/api\/v1\/(installation|projects\/[^/]+\/(repository|placement)|management\/backups\/full)/.test(request.url()))
        checkpointRequests.push(request.url());
    });
    const screenshotDir = process.env.JOB_RESULTS_DIR ?? SHOT_DIR;
    mkdirSync(screenshotDir, { recursive: true });
    for (const width of [1280, 1440, 1920]) {
      await page.setViewportSize({ width, height: width === 1920 ? 1080 : 900 });
      await page.goto('/#/workspace/settings/execution-hosts');
      await page.reload();
      const panel = page.getByTestId('remote-hosts-panel');
      await expect(panel).toBeVisible();
      await panel.getByTestId('environment-installation-toggle').click();
      await expect(page.getByTestId('remote-gate-host')).toContainText('kori-gate');
      await expect(page.getByTestId('remote-gate-host')).toContainText('1 / 3 slots');
      await expect(page.getByTestId('remote-gate-host')).toContainText('outbound pull worker');
      await expect(page.getByTestId('pull-gate-worker')).toContainText('current run gate-run-1');
      await expect(page.getByTestId('deployment-identity')).toContainText('not applicable in the local profile');
      await expect(page.getByTestId('deployment-recovery')).toContainText('not applicable in the local profile');
      const statusBar = page.getByTestId('status-bar');
      const recovery = statusBar.getByTestId('crash-recovery-entry');
      await expect(recovery).toContainText('Recovery pending');
      const barBox = await statusBar.boundingBox();
      const recoveryBox = await recovery.boundingBox();
      expect(recoveryBox && barBox && recoveryBox.y >= barBox.y && recoveryBox.y + recoveryBox.height <= barBox.y + barBox.height).toBe(true);
      await panel.getByTestId('environment-list-toggle').click();
      const rowHeights = await panel.getByTestId('remote-host-primary-row').first().evaluate(row => row.getBoundingClientRect().height);
      expect(rowHeights).toBe(38);
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await page.screenshot({ path: join(screenshotDir, `execution-hosts-${width}-${theme}.png`),
          fullPage: true, animations: 'disabled' });
        await page.getByTestId('remote-host-role-row').last().scrollIntoViewIfNeeded();
        await page.screenshot({ path: join(screenshotDir, `execution-hosts-rows-${width}-${theme}.png`),
          animations: 'disabled' });
        await panel.getByTestId('environment-installation-toggle').click();
        await page.getByTestId('deployment-identity').scrollIntoViewIfNeeded();
        await panel.getByTestId('environment-list-toggle').click();
      }
    }
    expect(checkpointRequests).toEqual([]);
    await page.getByTestId('studio-nav-taskboard').click();
    await page.getByTestId('crash-recovery-entry').click();
    await expect(page.getByTestId('crash-recovery-prompt')).toBeVisible();
  });

  const localInfrastructure = (route: Route) => route.fulfill({
    status: 200, contentType: 'application/json', body: JSON.stringify({
      gate: { host: null, busy: 0, total: 0, reachability: 'not-configured', workers: [],
        capacity: { slots: 1, processorsPerGate: 1, hostCores: null, allowOversubscription: false },
        capacitySource: 'configuration' },
      taskServer: 'local monolith', workstation: 'local',
      engine: { state: 'not-required', required: false, lastContact: null, lastEngineId: null },
    }),
  });

  test('local monolith without a runner report shows no one shot route status', async ({ page }) => {
    await stubGroupedHostApis(page);
    await page.route('**/api/system/execution-infrastructure', localInfrastructure);
    await page.goto('/#/workspace/settings/execution-hosts');
    await page.getByTestId('remote-hosts-panel').getByTestId('environment-installation-toggle').click();
    await expect(page.getByTestId('execution-infrastructure')).toContainText('local monolith');
    await expect(page.getByTestId('one-shot-route-status')).toHaveCount(0);
  });

  test('reported one shot claim route condition is shown once with host, time and action', async ({ page }) => {
    await stubGroupedHostApis(page, false, true);
    await page.route('**/api/system/execution-infrastructure', localInfrastructure);
    await page.goto('/#/workspace/settings/execution-hosts');
    await page.getByTestId('remote-hosts-panel').getByTestId('environment-installation-toggle').click();
    const status = page.getByTestId('one-shot-route-status');
    await expect(status).toHaveCount(1);
    await expect(status).toContainText('agent-runner-01 reports the claim route answers 404 since');
    await expect(status).toContainText('retrying every 5 min');
    await expect(status).toContainText('connect them to a standalone Task Server');
    const surface = page.getByTestId('execution-infrastructure-status');
    const directory = process.env.JOB_RESULTS_DIR ?? SHOT_DIR;
    mkdirSync(directory, { recursive: true });
    for (const width of [1280, 390]) {
      await page.setViewportSize({ width, height: 900 });
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await expect(status).toBeVisible();
        await surface.scrollIntoViewIfNeeded();
        await surface.screenshot({ path: join(directory, `one-shot-route-${width}-${theme}.png`),
          animations: 'disabled' });
      }
    }
  });

  test('shows a paused host with its reason, end and failed cards, and resumes it', async ({ page }) => {
    await stubGroupedHostApis(page);
    // The page opens a few minutes into the pause; the resume action ends it.
    const now = Date.now();
    const minutes = (value: number) => new Date(now + value * 60_000).toISOString();
    const error = "fatal: Unable to create '/srv/agent-studio/worktrees/index.lock': No space left on device";
    let paused = true;
    let testCard: string | null = null;
    const pageErrors: string[] = [];
    page.on('pageerror', failure => pageErrors.push(failure.message));
    await page.route('**/api/clients', async route => {
      const clients = [
        { id: 'agent-runner-01', displayName: 'agent-runner-01', kind: 'service', registeredAt: minutes(-600),
          lastSeenAt: minutes(0), runnerGitStatus: 'ready', runnerDaemonState: 'running', runnerActiveSlots: 1,
          runnerAvailableSlots: 1, codingPause: paused ? { host: 'agent-runner-01', state: testCard ? 'tests-card' : 'paused', testCard,
            reason: `3 different cards failed in the environment preparation on agent-runner-01 within 30 minutes; last error: ${error}.`,
            startedAt: minutes(testCard ? -11 : -3), endsAt: minutes(testCard ? -1 : 6.9), durationMinutes: 10,
            cards: ['AGT-5386', 'AGT-5391', 'AGT-5402'].map((taskKey, index) => ({ taskKey, failedAt: minutes(-12 + index * 4), reason: error })),
          } : null },
        { id: 'agent-runner-01-review', displayName: 'agent-runner-01-review', kind: 'service', registeredAt: minutes(-600),
          lastSeenAt: minutes(0), runnerDaemonState: 'running', runnerActiveSlots: 0, runnerAvailableSlots: 6 },
      ];
      await route.fulfill({ json: clients });
    });
    await page.route('**/api/clients/agent-runner-01/resume', async route => {
      expect(route.request().method()).toBe('POST');
      paused = false;
      await route.fulfill({ json: { id: 'agent-runner-01' } });
    });
    await page.goto('/#/workspace/settings/environment?host=agent-runner-01');
    await page.reload();
    const panel = page.getByTestId('remote-hosts-panel');
    const pause = panel.getByTestId('remote-host-coding-pause');
    for (const [width, height] of [[1440, 900], [390, 844]]) {
      await page.setViewportSize({ width, height });
      await expect(pause.getByTestId('remote-host-coding-pause-state')).toContainText('Paused for new coding work for');
      await expect(pause).toContainText('3 different cards failed in the environment preparation on agent-runner-01');
      await expect(pause.getByTestId('remote-host-coding-pause-end')).toHaveAttribute('datetime', minutes(6.9));
      await expect(pause.getByTestId('remote-host-coding-pause-card')).toHaveCount(3);
      expect(await pause.evaluate(element => element.scrollWidth <= element.clientWidth), `${width} wide`).toBe(true);
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `page ${width} wide`).toBe(true);
      await pause.scrollIntoViewIfNeeded();
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await page.screenshot({ path: join(SHOT_DIR, `host-coding-pause-${width}x${height}-${theme}--mocked.png`),
          animations: 'disabled' });
      }
    }
    await page.setViewportSize({ width: 1440, height: 900 });
    await expect(panel.getByTestId('environment-attention')).toContainText('agent-runner-01 is paused for new coding work');
    await expect(panel.getByTestId('remote-host-coding-paused')).toBeVisible();
    testCard = 'AGT-5410';
    await panel.getByRole('button', { name: 'Reload' }).click();
    await expect(pause.getByTestId('remote-host-coding-pause-state')).toContainText('Testing one card: AGT-5410');
    await expect(pause).toContainText('Ended');
    await setTheme(page, 'light');
    await page.screenshot({ path: join(SHOT_DIR, 'host-coding-pause-test-card-1440x900-light--mocked.png'), animations: 'disabled' });
    await pause.getByTestId('remote-host-action-resume').click();
    await expect(pause).toHaveCount(0);
    await expect(panel.getByTestId('remote-host-coding-paused')).toHaveCount(0);
    await page.screenshot({ path: join(SHOT_DIR, 'host-coding-pause-resumed-1440x900-light--mocked.png'), animations: 'disabled' });
    expect(pageErrors).toEqual([]);
  });

  test('pinned installation checkpoints show observed facts and honest recovery limits in both themes', async ({ page }) => {
    const json = (body: unknown) => (route: Route) => route.fulfill({
      status: 200, contentType: 'application/json', body: JSON.stringify(body),
    });
    const pageErrors: string[] = [];
    page.on('pageerror', error => pageErrors.push(error.message));
    await page.route(/\/api\/v1\/studio\/board(?:\?|$)/, json({
      backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [],
      failedPickup: [], codeNotComplete: [], autoReview: [], humanReview: [],
      escalated: [], review: [], completed: [], archive: [], gitStateAt: null, stale: false,
    }));
    await page.route('**/api/v1/installation', json({
      installationId: 'ins_demo_01', ownerBootstrapped: true, ownerBootstrapArmed: false,
    }));
    await page.route('**/api/v1/projects', json([{
      id: 'demo-app', workspaceId: 'demo', displayName: 'Demo App', shortCode: 'DEM', archived: false,
    }]));
    await page.route('**/api/v1/projects/demo-app/repository', json({
      registration: { projectId: 'demo-app', repositoryUrl: 'https://example.invalid/demo-app.git',
        integrationRef: 'develop', releaseRef: 'main', deliveryPolicy: 'reviewed-publication' },
      probes: [],
    }));
    await page.route('**/api/v1/projects/demo-app/placement', json({
      requiredCapabilities: ['platform:linux'], pinnedRunnerId: null, maxParallelism: 1,
    }));
    await page.route('**/api/v1/management/backups/full', json({ backups: [] }));
    await page.route('**/api/v1/management/environment', json({
      controlHost: 'studio', installationId: 'ins_demo_01', mode: 'networked',
      routes: [], machines: [], gateHost: null, gateSlots: null,
      taskServer: { version: null, commit: null }, engine: null,
    }));
    await page.route('**/api/auth/sessions', json({ sessions: [] }));
    const networkedAuth = {
      profile: 'networked', bootstrapRequired: false, authenticated: true,
      user: { id: 'demo-operator', username: 'demo-operator', displayName: 'Demo Operator',
        role: 'operator', projects: ['demo-app'], disabled: false, mustChangePassword: false },
    };
    await page.route('**/api/auth/status', json(networkedAuth));
    await page.route('**/api/v1/studio/auth/status', json(networkedAuth));
    await page.reload();
    await page.goto('/#/workspace/settings/execution-hosts');
    await dismissDevErrorDialog(page);
    await page.getByTestId('environment-installation-toggle').click();
    const checkpoints = page.getByTestId('deployment-checkpoints');
    await expect(checkpoints).toBeVisible();
    await expect(page.getByTestId('deployment-identity')).toContainText('ins_demo_01');
    await expect(page.getByTestId('deployment-project-demo-app')).toContainText('No host proof');
    await expect(page.getByTestId('deployment-recovery')).toContainText('No full set is listed');
    await page.getByTestId('environment-list-toggle').click();
    await expect(page.getByTestId('remote-hosts-empty')).toBeVisible();
    await page.getByTestId('environment-installation-toggle').click();
    await expect(page.getByTestId('error-dialog-overlay')).toBeHidden();
    expect(pageErrors).toEqual([]);
    const assetDir = process.env.JOB_RESULTS_DIR ?? SHOT_DIR;
    mkdirSync(assetDir, { recursive: true });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await expect(checkpoints).toBeVisible();
      await page.screenshot({
        path: join(assetDir, `execution-hosts-installation-checkpoints-${theme}--pinned.png`),
        fullPage: false, animations: 'disabled',
      });
    }
  });

  test('Hosts keeps equal-height machine rows, a selected detail, and reconciled totals', async ({ page }) => {
    await page.goto('/#/workspace/settings/execution-hosts');
    const panel = page.getByTestId('remote-hosts-panel');
    const rows = panel.getByTestId('remote-host-primary-row');
    await expect(rows.first()).toBeVisible();
    await expect(panel.getByTestId('remote-host-detail-row')).toBeVisible();
    const heights = await rows.evaluateAll(items => items.map(item => item.getBoundingClientRect().height));
    expect(new Set(heights).size).toBe(1);
    expect(heights[0]).toBeGreaterThanOrEqual(34);
    await expect(panel.getByTestId('remote-hosts-summary')).toContainText(`${await rows.count()} machines`);
    await panel.getByTestId('remote-host-primary-row').filter({ hasText: 'agent-runner-01' }).click();
    await expect(panel.getByTestId('remote-host-detail-row')).toContainText('agent-runner-01');
    await expect(panel.getByTestId('remote-host-action-drain')).toBeVisible();
    await expect(panel.getByTestId('remote-host-action-retire')).toBeVisible();
  });

  test('selection follows list keyboard navigation and view preference survives reload', async ({ page }) => {
    await page.goto('/#/workspace/settings/execution-hosts');
    const list = page.getByTestId('remote-hosts-table');
    const first = list.getByTestId('remote-host-primary-row').first();
    await first.focus();
    await first.press('ArrowDown');
    await expect(list.locator('[aria-current="true"]')).toBeVisible();
    await page.getByTestId('environment-map-toggle').click();
    await page.reload();
    await expect(page.getByTestId('environment-map')).toBeVisible();
    await page.getByTestId('environment-list-toggle').click();
  });

  test('captures the compact host table in light and dark themes', async ({ page, devBackend: _devBackend }) => {
    void _devBackend;
    await stubGroupedHostApis(page);
    await page.setViewportSize({ width: EVIDENCE_VIEWPORT_WIDTH, height: 950 });
    await page.goto('/#/workspace/settings/execution-hosts');
    await expect(page.getByTestId('remote-hosts-table')).toBeVisible();
    await setTheme(page, 'light');
    await page.screenshot({ path: join(SHOT_DIR, `execution-hosts-${EVIDENCE_PHASE}-light--mocked.png`), fullPage: false });
    await setTheme(page, 'dark');
    await page.screenshot({ path: join(SHOT_DIR, `execution-hosts-${EVIDENCE_PHASE}-dark--mocked.png`), fullPage: false });
  });

  test('surfaces a closed claim gate in the footer, attention list, slots and History at desktop and mobile widths', async ({ page, devBackend: _devBackend }) => {
    void _devBackend;
    await stubGroupedHostApis(page, true);
    const progress = Array.from({ length: 7 }, (_, index) => ({
      id: `AGT-90${index}`, taskKey: `demo::AGT-90${index}`, title: `Running card ${index + 1}`,
      state: '3-progress', order: index, agent: 'codex',
      createdAt: new Date().toISOString(), lastActivity: new Date().toISOString(),
      watchPath: '/workspace', projectName: 'Demo', folderPath: `/workspace/3-progress/AGT-90${index}`,
      sessionName: null, model: null, cliType: 'codex', useOwnSession: null,
      lastUsage: null, execution: null, commit: null,
      executionLocation: { state: 'remote-running', executionKind: 'remote',
        runnerId: 'agent-runner-01', connectionState: 'connected', leaseState: 'active' },
    }));
    await page.route(/\/api\/v1\/studio\/board(?:\?|$)/, route => route.fulfill({ json: {
      backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress,
      failedPickup: [], codeNotComplete: [], autoReview: [], humanReview: [],
      escalated: [], review: [], completed: [], archive: [], gitStateAt: null, stale: false,
    } }));
    const now = Date.now();
    await page.route('**/api/v1/management/claim-gate-events?days=14', route => route.fulfill({ json: [
      { sequence: 3, occurredAt: new Date(now - 702_000).toISOString(), runnerId: 'agent-runner-01',
        hostId: 'agent-runner-01', event: 'claim-stopped', loadPerCore: 5.51, threshold: 4,
        durationSeconds: 702, activeSlots: 7 },
      { sequence: 2, occurredAt: new Date(now - 3_600_000).toISOString(), runnerId: 'agent-runner-01',
        hostId: 'agent-runner-01', event: 'claim-resumed', loadPerCore: 3.2, threshold: 4,
        durationSeconds: 1380, activeSlots: 4 },
    ] }));
    mkdirSync(SHOT_DIR, { recursive: true });
    for (const width of [1280, 390]) {
      await page.setViewportSize({ width, height: 900 });
      await page.goto('/#/board');
      // A hash change keeps the app instance; reload so the footer reads the stubbed hosts now.
      await page.reload();
      const footer = page.getByTestId('status-bar-running');
      if (await footer.isVisible()) {
        await expect(footer).toContainText('1 host not claiming');
        await footer.click();
        await expect.poll(() => new URL(page.url()).hash).toContain('/workspace/settings/environment?host=agent-runner-01');
      } else {
        await page.goto('/#/workspace/settings/environment?host=agent-runner-01');
      }
      const panel = page.getByTestId('remote-hosts-panel');
      const attention = panel.getByTestId('environment-attention');
      await expect(attention).toContainText('agent-runner-01: Not claiming: load 5.5 per core above 4.0 for 12 min');
      const rows = panel.getByTestId('remote-host-primary-row');
      await expect(panel.getByTestId('remote-hosts-summary-machines')).toHaveText(`${await rows.count()} machines`);
      if (width === 1280) {
        // At narrow widths the selected detail replaces the list.
        const row = panel.locator('[data-testid="remote-host-primary-row"][data-host-row="agent-runner-01"]');
        await expect(row.getByTestId('remote-host-not-claiming')).toBeVisible();
        await expect(row.getByTestId('remote-host-machine-slots')).toHaveText('7 / 12');
      }
      const detail = panel.getByTestId('remote-host-detail-row');
      await expect(detail).toContainText('agent-runner-01');
      const gate = detail.getByTestId('remote-host-claim-load-gate');
      await expect(detail.getByTestId('remote-host-machine-slots')).toContainText('7 / 12');
      await expect(detail.getByTestId('remote-host-detail-toggle-work')).toContainText('7 active');
      await expect(gate).toContainText('Not claiming: load 5.5 per core above 4.0 for 12 min');
      await gate.scrollIntoViewIfNeeded();
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await page.screenshot({ path: join(SHOT_DIR, `claim-load-gate-hosts-${width}-${theme}.png`),
          animations: 'disabled' });
      }
      await page.getByTestId('environment-history-toggle').click();
      const history = page.getByTestId('claim-gate-history');
      await expect(history.getByTestId('claim-gate-event')).toHaveCount(2);
      await expect(history.getByTestId('claim-gate-event').first()).toContainText('Claim stopped');
      await expect(history.getByTestId('claim-gate-event').first()).toContainText('Load 5.5 per core above 4.0 for 12 min');
      await expect(history.getByTestId('claim-gate-event').nth(1)).toContainText('Not claiming for 23 min');
      await history.scrollIntoViewIfNeeded();
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await page.screenshot({ path: join(SHOT_DIR, `claim-gate-history-${width}-${theme}.png`),
          animations: 'disabled' });
      }
      await page.getByTestId('environment-list-toggle').click();
    }
    await page.setViewportSize({ width: 1280, height: 900 });
    await page.goto('/#/board');
    await page.reload();
    const footer = page.getByTestId('status-bar-running');
    await expect(footer).toContainText('1 host not claiming');
    await footer.scrollIntoViewIfNeeded();
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.getByTestId('status-bar').screenshot({ path: join(SHOT_DIR, `claim-load-gate-footer-${theme}.png`),
        animations: 'disabled' });
    }
  });

  test('groups roles by physical machine, preserves role capacity, release, and retired filtering', async ({ page, devBackend: _devBackend }) => {
    void _devBackend;
    await stubGroupedHostApis(page);
    await page.goto('/#/workspace/settings/execution-hosts');

    await expect(page.getByTestId('remote-host-role-row').filter({ hasText: 'Review' })).toBeVisible();
    const machineRow = page.locator('[data-testid="remote-host-primary-row"][data-host-row="agent-runner-01"]');
    await expect(machineRow).toContainText('37%');
    const roles = page.getByTestId('remote-host-role-row');
    await expect(roles.filter({ hasText: 'Coding' }).getByTestId('remote-host-slots-summary')).toHaveText(/0 \/ 2/);
    await expect(roles.filter({ hasText: 'Review' }).getByTestId('remote-host-slots-summary')).toHaveText(/0 \/ 2/);
    await roles.filter({ hasText: 'Review' }).click();
    await expect(page.getByTestId('remote-host-role-restart')).toContainText('6 reviews lost');
    await machineRow.click();
    await expect(page.getByTestId('remote-host-release')).toContainText('agt-2650b-20260812T064049Z-ca5cbd6ff');
    const retiredRows = roles.filter({ hasText: 'e2e-retired-' });
    await expect(retiredRows).toHaveCount(0);
    await expect(page.getByTestId('remote-hosts-retired-filter')).toContainText('4');
    await page.getByTestId('remote-hosts-retired-filter').click();
    await expect(retiredRows).toHaveCount(4);
    await page.getByTestId('remote-host-primary-row').filter({ hasText: 'Local machine' }).click();
    await expect(page.getByTestId('remote-host-release')).toBeVisible();
  });

  /**
   * AGT-2826: on 15.09.2026 a runner host silently served work on a three-week-old
   * agent-host release while Stable ran v0.3.0, and nothing in Studio said so.
   * The release column now names the Stable version and marks each lagging role
   * with its age.
   */
  test('names the Stable release and marks a role whose release lags it', async ({ page }) => {
    // All host and release responses are mocked; no backend lifecycle is needed.
    await stubGroupedHostApis(page);
    const observedAt = new Date().toISOString();
    const oldRelease = {
      releaseId: 'agt-host-20260823T060000Z-bbbbbbb',
      version: '0.2.7',
      commit: 'bbbbbbb2222',
      builtAt: '2026-08-23T06:00:00Z',
    };
    await page.unroute('**/api/v1/management/host-releases');
    await page.route('**/api/v1/management/host-releases', route => route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify({
        observedAt,
        stable: { version: '0.3.0', commit: 'aaaaaaa1111', builtAt: '2026-09-11T08:00:00Z' },
        behindCount: 2,
        hosts: ['agent-runner-01', 'agent-runner-01-review'].map(runnerId => ({
          runnerId,
          name: runnerId,
          hostId: 'agent-runner-01',
          role: runnerId.endsWith('review') ? 'review' : 'coding',
          release: oldRelease,
          state: 'behind',
          behindByHours: 458,
          behindForHours: 458,
          alarmDue: true,
          reason: 'The host build is 19d 2h older than the Stable build.',
          lastSeenAt: observedAt,
          heartbeatStale: false,
        })),
      }),
    }));
    await page.goto('/#/workspace/settings/execution-hosts');
    await dismissDevErrorDialog(page);

    await expect(page.getByTestId('remote-hosts-stable-release')).toHaveText('Stable 0.3.0 · aaaaaaa');
    await expect(page.getByTestId('remote-hosts-release-behind')).toContainText('1 behind Stable');

    await page.getByTestId('remote-host-primary-row').filter({ hasText: 'agent-runner-01' }).first().click();
    const machine = page.locator('[data-testid="remote-host-card"][data-host="agent-runner-01"]');
    await expect(machine.getByTestId('remote-host-release-drift')).toHaveText('19d behind');
    await expect(machine.getByTestId('remote-host-release-id')).toHaveText(oldRelease.releaseId);
    const commit = machine.getByTestId('remote-host-release-commit');
    await expect(commit).toHaveText('bbbbbbb');
    await page.evaluate(() => {
      Object.defineProperty(navigator.clipboard, 'writeText', {
        configurable: true,
        value: async (value: string) => { (window as unknown as { copiedCommit: string }).copiedCommit = value; },
      });
    });
    await dismissDevErrorDialog(page);
    await commit.click();
    expect(await page.evaluate(() => (window as unknown as { copiedCommit: string }).copiedCommit))
      .toBe(oldRelease.commit);
    await expect(commit).toHaveText('bbbbbbb');

    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await expect(machine.getByTestId('remote-host-release-id')).toBeVisible();
      await page.screenshot({ path: join(SHOT_DIR, `execution-hosts-release-drift-${theme}--mocked.png`) });
    }
  });

  /**
   * AGT-3648 S4-F12 (9.11.2026): a review host built from develop of 5
   * November (f947f2b) served a server built on 9 November (3d61e8b). VERSION
   * was 0.9.5 on both and the host read "current". Equal versions with another
   * commit now read "differs from Stable <sha>" on the row and the header, the
   * header names Stable's commit, and the review role shows its running image
   * next to the one the server expects.
   */
  test('marks a host on the Stable version but another commit and guides its review host update', async ({ page }) => {
    // All host and release responses are mocked; no backend lifecycle is needed.
    await stubGroupedHostApis(page);
    const observedAt = new Date().toISOString();
    const stableCommit = '3d61e8b0c4ab' + '0'.repeat(28);
    const running = `registry.example/agent-review@sha256:${'5f0e1d2c'.repeat(8)}`;
    const expected = `registry.example/agent-review@sha256:${'9a8b7c6d'.repeat(8)}`;
    const entry = (runnerId: string, review: boolean) => ({
      runnerId,
      name: runnerId,
      hostId: 'agent-runner-01',
      role: review ? 'review' : 'coding',
      release: review
        ? { releaseId: '20261105T090000Z-review-f947f2b1c3d4', version: '0.9.5', commit: 'f947f2b1c3d4',
            builtAt: '2026-11-05T09:00:00Z', imageRef: running }
        : { releaseId: '20261109T101203Z-v0.9.5-3d61e8b0c4ab', version: '0.9.5', commit: stableCommit,
            builtAt: '2026-11-09T10:12:03Z' },
      state: review ? 'differs' : 'current',
      behindByHours: null,
      behindForHours: review ? 2 : null,
      alarmDue: false,
      reason: review
        ? 'The host runs commit f947f2b while Stable runs 3d61e8b, both as version 0.9.5.'
        : 'The host runs the same commit as Stable.',
      lastSeenAt: observedAt,
      heartbeatStale: false,
      expectedImageRef: review ? expected : null,
    });
    await page.unroute('**/api/v1/management/host-releases');
    await page.route('**/api/v1/management/host-releases', route => route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify({
        observedAt,
        stable: { version: '0.9.5', commit: stableCommit, builtAt: null },
        behindCount: 0,
        differsCount: 1,
        hosts: [entry('agent-runner-01', false), entry('agent-runner-01-review', true)],
      }),
    }));
    // The mocked server keeps the drain and the recorded switch start, so a
    // reload resumes at the same step (AGT-3852).
    let statusReads = 0;
    let drainRequestedAt: string | null = null;
    let switchStartedAt: string | null = null;
    const drainStatus = () => {
      const busy = statusReads === 1;
      return { draining: !!drainRequestedAt, drained: !!drainRequestedAt && !busy, drainRequestedAt, switchStartedAt,
        running: busy ? [{ kind: 'review', attemptId: 'review-active', taskKey: 'AGT-3648' }] : [] };
    };
    await page.route('**/api/clients/agent-runner-01-review/drain', route => {
      drainRequestedAt ??= new Date().toISOString();
      return route.fulfill({ status: 200, contentType: 'application/json', body: '{}' });
    });
    await page.route('**/api/clients/agent-runner-01-review/resume', route => {
      drainRequestedAt = null;
      switchStartedAt = null;
      return route.fulfill({ status: 200, contentType: 'application/json', body: '{}' });
    });
    await page.route('**/api/clients/agent-runner-01-review/drain-status', route => {
      if (drainRequestedAt) statusReads++;
      return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(drainStatus()) });
    });
    await page.route('**/api/clients/agent-runner-01-review/deploy-switch', route => {
      switchStartedAt ??= new Date().toISOString();
      return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(drainStatus()) });
    });

    await page.goto('/#/workspace/settings/execution-hosts');
    await dismissDevErrorDialog(page);

    await expect(page.getByTestId('remote-hosts-stable-release')).toHaveText('Stable 0.9.5 · 3d61e8b');
    await expect(page.getByTestId('remote-hosts-release-differs')).toHaveText('1 differs from Stable 3d61e8b');
    await expect(page.getByTestId('remote-hosts-release-behind')).toHaveCount(0);
    const machineRow = page.getByTestId('remote-host-primary-row').filter({ hasText: 'agent-runner-01' }).first();
    await expect(machineRow.getByTestId('remote-host-release-differs')).toHaveText('differs from Stable 3d61e8b');

    await machineRow.click();
    const machine = page.locator('[data-testid="remote-host-card"][data-host="agent-runner-01"]');
    const image = machine.getByTestId('remote-host-review-image');
    await expect(image).toBeVisible();

    // The review role's own detail carries the marker and the old commit.
    await page.getByTestId('remote-host-role-row').filter({ hasText: 'Review' }).first().click();
    const release = page.getByTestId('remote-host-release');
    await expect(release.getByTestId('remote-host-release-drift')).toHaveText('differs from Stable 3d61e8b');
    await expect(release.getByTestId('remote-host-release-commit')).toHaveText('f947f2b');
    await page.screenshot({ path: join(SHOT_DIR, 'execution-hosts-release-differs-review-role--mocked.png'), animations: 'disabled' });
    await machineRow.click();
    await expect(image.getByTestId('remote-host-review-image-running')).toHaveText('sha256:5f0e1d2c5f0e');
    await expect(image.getByTestId('remote-host-review-image-expected')).toHaveText('sha256:9a8b7c6d9a8b');
    await expect(image.getByTestId('remote-host-review-image-state')).toContainText('Differs from expected');
    const update = machine.getByTestId('review-host-update');
    await expect(update.getByTestId('review-host-expected-digest')).toContainText(expected);
    await expect(update.getByTestId('review-host-deploy-procedure'))
      .toHaveAttribute('href', /docs\/operations\/deploy-drain-procedure\.md$/);

    for (const width of [1280, 390]) {
      await page.setViewportSize({ width, height: 900 });
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await dismissDevErrorDialog(page);
        await image.scrollIntoViewIfNeeded();
        await expect(image).toBeVisible();
        await expect(update.getByTestId('review-host-update-start')).toBeVisible();
        await page.screenshot({
          path: join(SHOT_DIR, `execution-hosts-release-differs-${theme}-${width}--mocked.png`),
          animations: 'disabled',
        });
        await update.scrollIntoViewIfNeeded();
        await page.screenshot({
          path: join(SHOT_DIR, `execution-hosts-review-update-${theme}-${width}--mocked.png`),
          animations: 'disabled',
        });
      }
    }

    await update.getByTestId('review-host-update-start').click();
    await expect(update).toHaveAttribute('data-stage', 'blocked');
    await expect(update.getByTestId('review-host-update-message')).toContainText('Review AGT-3648 is still active');
    await expect(update.getByTestId('review-host-update-switch')).toHaveCount(0);
    await update.getByRole('button', { name: 'Check quiet point' }).click();
    await expect(update).toHaveAttribute('data-stage', 'quiet');

    // A reload at the quiet point keeps the drain and the cancel path.
    await page.reload();
    await dismissDevErrorDialog(page);
    await machineRow.click();
    await expect(update).toHaveAttribute('data-stage', 'quiet');
    await expect(update.getByTestId('review-host-drained-since')).toBeVisible();
    await expect(update.getByRole('button', { name: 'Cancel and resume' })).toBeVisible();
    await update.getByTestId('review-host-update-switch').click();
    await expect(update).toHaveAttribute('data-stage', 'switching');

    // A reload after the switch started resumes at verification.
    await page.reload();
    await dismissDevErrorDialog(page);
    await machineRow.click();
    await expect(update).toHaveAttribute('data-stage', 'switching');
    await expect(update.getByTestId('review-host-switch-started')).toBeVisible();
    await expect(update.getByTestId('review-host-update-verify')).toBeVisible();
    await update.scrollIntoViewIfNeeded();
    await page.screenshot({ path: join(SHOT_DIR, 'execution-hosts-review-update-reloaded--mocked.png'),
      animations: 'disabled' });

    await page.unroute('**/api/v1/management/host-releases');
    let releaseReads = 0;
    await page.route('**/api/v1/management/host-releases', route => {
      releaseReads++;
      const next = entry('agent-runner-01-review', true);
      return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({
        observedAt: new Date().toISOString(),
        stable: { version: '0.9.5', commit: stableCommit }, behindCount: 0,
        hosts: [{ ...next, lastSeenAt: releaseReads === 1 ? observedAt : new Date().toISOString(),
          release: releaseReads === 1 ? next.release : { ...next.release, commit: stableCommit, imageRef: expected } }],
      }) });
    });
    await update.getByTestId('review-host-update-verify').click();
    await expect(update).toHaveAttribute('data-stage', 'switching');
    await page.waitForTimeout(10);
    await update.getByTestId('review-host-update-verify').click();
    await expect(update).toHaveAttribute('data-stage', 'verified');
    await update.getByTestId('review-host-update-resume').click();
    await expect(update).toHaveAttribute('data-stage', 'complete');
  });

  test('shows review host update for a stale image on the current commit', async ({ page }) => {
    await stubGroupedHostApis(page);
    const observedAt = new Date().toISOString();
    const commit = '3d61e8b0c4ab' + '0'.repeat(28);
    const running = `registry.example/agent-review@sha256:${'5f0e1d2c'.repeat(8)}`;
    const expected = `registry.example/agent-review@sha256:${'9a8b7c6d'.repeat(8)}`;
    await page.unroute('**/api/v1/management/host-releases');
    await page.route('**/api/v1/management/host-releases', route => route.fulfill({
      status: 200, contentType: 'application/json', body: JSON.stringify({
        observedAt, stable: { version: '0.9.5', commit }, behindCount: 0, differsCount: 0,
        hosts: [{ runnerId: 'agent-runner-01-review', name: 'agent-runner-01-review',
          hostId: 'agent-runner-01', role: 'review',
          release: { releaseId: 'review-old-image', version: '0.9.5', commit, imageRef: running },
          state: 'current', behindByHours: null, behindForHours: null, alarmDue: false,
          reason: 'The host runs the same commit as Stable.', lastSeenAt: observedAt,
          heartbeatStale: false, expectedImageRef: expected }],
      }),
    }));
    await page.route('**/api/clients/agent-runner-01-review/drain-status', route => route.fulfill({
      status: 200, contentType: 'application/json', body: JSON.stringify({ draining: false, drained: false, running: [] }),
    }));
    await page.goto('/#/workspace/settings/execution-hosts');
    await dismissDevErrorDialog(page);
    await page.getByTestId('remote-host-primary-row').filter({ hasText: 'agent-runner-01' }).first().click();
    const update = page.getByTestId('review-host-update');
    await expect(update.getByTestId('review-host-expected-digest')).toContainText(expected);
    await expect(update.getByTestId('review-host-update-start')).toBeVisible();
    for (const width of [1280, 390]) {
      await page.setViewportSize({ width, height: 900 });
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await update.scrollIntoViewIfNeeded();
        await expect(update).toBeVisible();
        await page.screenshot({ path: join(SHOT_DIR, `execution-hosts-stale-review-image-${theme}-${width}--mocked.png`),
          animations: 'disabled' });
      }
    }
    await page.route('**/api/clients/agent-runner-01-review/drain-status', route => route.fulfill({
      status: 404, contentType: 'application/json', body: '{"error":"client-not-found"}',
    }));
    await page.reload();
    await dismissDevErrorDialog(page);
    await page.getByTestId('remote-host-primary-row').filter({ hasText: 'agent-runner-01' }).first().click();
    const unavailable = page.getByTestId('review-host-update');
    await expect(unavailable).toHaveAttribute('data-stage', 'unavailable');
    await expect(unavailable.getByTestId('review-host-update-start')).toHaveCount(0);
    await expect(unavailable.getByTestId('review-host-update-message')).toContainText('no registered client identity');
    await expect(unavailable.getByTestId('review-host-update-alternative')).toBeVisible();
    await unavailable.screenshot({ path: join(SHOT_DIR, 'execution-hosts-missing-review-identity-390-dark.png'),
      animations: 'disabled' });
  });

  for (const order of ['drift-first', 'capability-first'] as const) {
    for (const releaseCase of ['new', 'same', 'missing'] as const) {
      test(`${releaseCase === 'same' ? 'keeps drift for the same release' : 'does not mark a newer host release behind'} when ${order} resolves first (${releaseCase})`, async ({ page }) => {
        await stubGroupedHostApis(page);
        const newer = new Date().toISOString();
        const older = new Date(Date.parse(newer) - 60_000).toISOString();
        const oldRelease = { releaseId: 'old-build', version: '0.2.7', commit: 'old-commit' };
        const release = releaseCase === 'missing' ? null : releaseCase === 'same'
          ? oldRelease : { releaseId: 'new-build', version: '0.3.0', commit: 'new-commit' };
        let firstDone!: () => void;
        const firstResponse = new Promise<void>(resolve => { firstDone = resolve; });
        const fulfill = async (route: Route, body: unknown, first: boolean) => {
          if (!first) await firstResponse;
          await route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) });
          if (first) firstDone();
        };

        await page.unroute('**/api/v1/management/remote-hosts');
        await page.route('**/api/v1/management/remote-hosts', route => fulfill(route, [{
          runnerId: 'agent-runner-01', name: 'agent-runner-01', hostId: 'agent-runner-01',
          instanceId: 'agent-runner-01:coding', runnerVersion: release?.version ?? '0.3.0', protocolVersion: 3,
          status: 'active', registeredAt: older, lastSeenAt: newer,
          hostAdmission: { hostId: 'agent-runner-01', admissionState: 'open' },
          capabilities: [], release,
        }], order === 'capability-first'));
        await page.unroute('**/api/v1/management/host-releases');
        await page.route('**/api/v1/management/host-releases', route => fulfill(route, {
          observedAt: newer, stable: { version: '0.3.0' }, behindCount: 1,
          hosts: [{ runnerId: 'agent-runner-01', name: 'agent-runner-01', hostId: 'agent-runner-01',
            role: 'coding', release: oldRelease, state: 'behind', behindByHours: 100,
            behindForHours: 100, alarmDue: true, reason: 'Old build', lastSeenAt: newer,
            heartbeatStale: false }],
        }, order === 'drift-first'));

        await page.goto('/#/workspace/settings/execution-hosts');
        await page.getByTestId('remote-host-primary-row').filter({ hasText: 'agent-runner-01' }).first().click();
        const machine = page.locator('[data-testid="remote-host-card"][data-host="agent-runner-01"]');
        await expect(machine.getByTestId('remote-host-release')).toContainText(release?.version ?? '0.3.0');
        await expect(machine.getByTestId('remote-host-release-drift')).toHaveCount(releaseCase === 'same' ? 1 : 0);
        await expect(page.getByTestId('remote-hosts-release-behind')).toHaveCount(releaseCase === 'same' ? 1 : 0);
        if (releaseCase === 'missing') {
          await expect(machine.getByTestId('remote-host-release-id')).toHaveCount(0);
        }
        if (order === 'drift-first' && releaseCase !== 'same') {
          await machine.screenshot({ path: join(SHOT_DIR, `execution-hosts-${releaseCase}-release-no-stale-drift.png`) });
        }
      });
    }
  }

  test.describe('host row focus', () => {
    test.use({ hasTouch: true });
    test.beforeEach(({ page }) => chooseFullStudio(page));
    for (const mode of ['light', 'dark'] as const) {
      for (const width of [390, 1680]) {
        test(`host row focus at ${width}px in ${mode}`, async ({ page }) => {
          await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
          await stubGroupedHostApis(page);
          await page.goto('/#/workspace/settings/execution-hosts');
          await setTheme(page, mode);
          const list = page.getByTestId('remote-hosts-table');
          const rows = list.getByRole('button');
          const review = list.getByTestId('remote-host-role-row').filter({ hasText: 'Review' });
          const detail = page.getByTestId('remote-host-detail-row');
          const back = page.getByRole('button', { name: 'Back to hosts' });
          await expect(review).toBeVisible();
          await page.getByTestId('remote-hosts-retired-filter').getByRole('checkbox').focus();
          await page.keyboard.press('Tab');
          await expect(list).toBeFocused();
          await page.keyboard.press('ArrowDown');
          await expect(rows.first()).toBeFocused();
          for (let i = 1; i < await rows.count() && !await review.evaluate(row => row.matches(':focus')); i++) {
            await page.keyboard.press('ArrowDown');
          }
          await expect(review).toBeFocused();
          if (width === 390) {
            await expect(detail).toBeHidden();
            await page.keyboard.press('Enter');
            await expect(detail.getByRole('heading', { name: 'agent-runner-01-review', exact: true })).toBeVisible();
            await expect(back).toBeFocused();
            await expect(back).toBeInViewport({ ratio: 1 });
            await expect(back).toHaveCSS('outline-style', 'solid');
            await page.screenshot({ path: join(SHOT_DIR, `host-detail-focus-${mode}.png`) });
            await page.keyboard.press('Enter');
            await expect(detail).toBeHidden();
          } else {
            await expect(detail.getByRole('heading', { name: 'agent-runner-01-review', exact: true })).toBeVisible();
          }
          await expect(review).toBeFocused();
          await expect(review).toHaveAttribute('aria-current', 'true');
          await expect(review).toBeInViewport({ ratio: 1 });
          expect(await review.evaluate(row => row.matches(':focus-visible') && parseFloat(getComputedStyle(row).outlineWidth) >= 2)).toBe(true);
          await page.screenshot({ path: join(SHOT_DIR, `host-row-focus-${width}-${mode}.png`) });
          if (width === 390) {
            const coding = list.getByTestId('remote-host-role-row').filter({ hasText: 'Coding' });
            await coding.tap();
            await expect(detail.getByRole('heading', { name: 'agent-runner-01', exact: true })).toBeVisible();
            await expect(list).toBeHidden();
            await back.tap();
            await expect(coding).toBeFocused();
            await expect(detail).toBeHidden();
          }
        });
      }
    }
  });

  test('narrow Hosts selection opens detail with Back and complete actions', async ({ page }) => {
    await page.setViewportSize({ width: 900, height: 820 });
    await stubGroupedHostApis(page);
    await page.goto('/#/workspace/settings/execution-hosts');
    await page.getByTestId('remote-host-role-row').filter({ hasText: 'Coding' }).click();
    await expect(page.getByTestId('remote-host-detail-row')).toBeVisible();
    await expect(page.getByTestId('remote-host-action-drain')).toBeVisible();
    await expect(page.getByTestId('remote-host-action-retire')).toBeVisible();
    await page.getByRole('button', { name: 'Back to hosts' }).click();
    await expect(page.getByTestId('remote-host-role-row').first()).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
  });

  test('local settings keep the host list and detail within the viewport', async ({ page }) => {
    await stubGroupedHostApis(page);
    for (const width of [1606, 1834]) {
      await page.setViewportSize({ width, height: 1100 });
      await page.goto('/#/workspace/settings/execution-hosts');
      await expect(page.getByTestId('remote-hosts-table')).toBeVisible();
      await expect(page.getByTestId('remote-host-detail-row')).toBeVisible();
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
    }
  });

  test('shows the review plane quota, adopted ceiling, throttling, and remediation alarm', async ({ page, devBackend: _devBackend }) => {
    void _devBackend;
    await stubGroupedHostApis(page);
    await page.goto('/#/workspace/settings/execution-hosts');

    await page.getByTestId('remote-host-role-row').filter({ hasText: 'Review' }).click();
    const detail = page.getByTestId('remote-host-detail-row');
    await expect(detail.getByTestId('remote-host-review-plane'))
      .toContainText('CPU quota 4 cores · 2 slot ceiling · throttled 34%');
    await expect(detail.getByTestId('remote-host-review-plane-alarm'))
      .toContainText('Raise the review role quota or lower the review ceiling.');

    await setTheme(page, 'light');
    await page.screenshot({ path: join(SHOT_DIR, 'execution-hosts-review-plane-light--mocked.png'), fullPage: false });
    await setTheme(page, 'dark');
    await page.screenshot({ path: join(SHOT_DIR, 'execution-hosts-review-plane-dark--mocked.png'), fullPage: false });
  });

  test('expanded machine starts with compact section summaries and reveals one section at a time', async ({ page, devBackend: _devBackend }) => {
    void _devBackend;
    await stubGroupedHostApis(page);
    await page.goto('/#/workspace/settings/execution-hosts');

    await page.getByTestId('remote-host-primary-row').filter({ hasText: 'agent-runner-01' }).first().click();
    const machine = page.locator('[data-testid="remote-host-card"][data-host="agent-runner-01"]');
    await expandHost(machine, true);
    const summaries = machine.locator('[data-testid^="remote-host-detail-toggle-"]');
    await expect(summaries).toHaveCount(8);
    await expect(machine.getByTestId('remote-host-detail-toggle-capabilities'))
      .toContainText('1 CLI update due');
    await expect(machine.getByTestId('remote-host-detail-toggle-projects'))
      .toContainText('1 project block');
    await expect(machine.locator('[aria-label="Capabilities"]')).toHaveCount(0);

    await machine.getByTestId('remote-host-detail-toggle-projects').click();
    const projectBlock = machine.getByTestId('remote-host-project-preflight-failures');
    await expect(projectBlock).toContainText('Quality Studio');
    await expect(projectBlock).toContainText('repositoryUrl is missing');
    await expect(projectBlock.getByRole('link', { name: 'Open project' }))
      .toHaveAttribute('href', '#/projects/PROJ-016');
    await expect(machine.locator('[aria-label="Capabilities"]')).toHaveCount(0);

    await setTheme(page, 'light');
    await machine.screenshot({ path: join(SHOT_DIR, 'execution-hosts-expanded-summary-light--mocked.png') });
    await setTheme(page, 'dark');
    await machine.screenshot({ path: join(SHOT_DIR, 'execution-hosts-expanded-summary-dark--mocked.png') });
  });

  test('shows installed versions, check age, drift, and the host-owned update action', async ({ page, devBackend: _devBackend }) => {
    void _devBackend;
    await stubGroupedHostApis(page);
    await page.route('**/api/v1/management/remote-hosts/agent-runner-01/cli-update', async route => {
      expect(route.request().method()).toBe('POST');
      await route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({
        hostId: 'agent-runner-01', state: 'draining', codexTargetVersion: '0.154.0',
        claudeTargetVersion: '2.1.269', requestedAt: new Date().toISOString(), updatedAt: new Date().toISOString(),
        activeSlots: 2, canCancel: true, detail: 'Waiting for active host slots to reach zero.',
      }) });
    });
    await page.goto('/#/workspace/settings/execution-hosts');
    await page.getByTestId('remote-host-primary-row').filter({ hasText: 'agent-runner-01' }).first().click();
    const machine = page.locator('[data-testid="remote-host-card"][data-host="agent-runner-01"]');
    await expandHost(machine, true);
    await machine.getByTestId('remote-host-detail-toggle-capabilities').click();

    const versions = machine.getByTestId('remote-host-cli-versions');
    await expect(versions).toContainText('codex 0.144.1');
    await expect(versions).toContainText('/usr/local/bin/codex');
    await expect(versions).toContainText('Checked');
    await expect(machine.getByTestId('remote-host-cli-drift')).toContainText('target 0.154.0');
    await machine.getByTestId('remote-host-action-update-clis').click();
    await expect(machine.getByTestId('remote-host-cli-update-status')).toContainText('2 active');
    await expect(machine.getByTestId('remote-host-action-cancel-cli-update')).toBeVisible();

    await setTheme(page, 'light');
    await versions.scrollIntoViewIfNeeded();
    await page.screenshot({ path: join(SHOT_DIR, 'execution-hosts-cli-drift-light--mocked.png'), fullPage: false });
    await setTheme(page, 'dark');
    await page.screenshot({ path: join(SHOT_DIR, 'execution-hosts-cli-drift-dark--mocked.png'), fullPage: false });
  });

  test('shows a corrupt identity with its restore path in both themes', async ({ page }) => {
    await page.unroute('**/api/clients');
    await page.route('**/api/clients', route => route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify([
        {
          id: 'local-default', displayName: 'operator-workstation', kind: 'human',
          registeredAt: new Date().toISOString(), lastSeenAt: new Date().toISOString(),
        },
        {
          id: 'agent-runner-01',
          displayName: 'agent-runner-01',
          kind: 'service',
          registeredAt: '2026-08-05T14:35:00Z',
          lastSeenAt: null,
          identityFileError: 'identity file corrupt: agent-runner-01.json',
          identityFileName: 'agent-runner-01.json',
          identityFileModifiedAt: '2026-08-05T14:35:00Z',
          identityFileSizeBytes: 4481,
          identityRestoreHint: 'Restore this file from a known-good backup or Git revision, or re-register the original displayName with POST /api/clients/register.',
        },
      ]),
    }));
    await page.goto('/#/workspace/settings/remote-hosts');

    const diagnostic = page.getByTestId('environment-attention');
    await diagnostic.getByRole('button').first().click();
    await expect(diagnostic).toBeVisible();
    await expect(diagnostic).toContainText('identity file corrupt: agent-runner-01.json');
    await expect(diagnostic).toContainText('POST /api/clients/register');
    await page.getByTestId('remote-host-primary-row').filter({ hasText: 'agent-runner-01' }).first().click();
    const remote = page.getByTestId('remote-host-card').filter({ hasText: 'agent-runner-01' });
    await expect(remote.getByTestId('remote-host-status')).toContainText('Offline');

    await setTheme(page, 'light');
    await page.screenshot({ path: join(SHOT_DIR, 'remote-host-identity-corrupt-light--mocked.png'), fullPage: false });
    await setTheme(page, 'dark');
    await page.screenshot({ path: join(SHOT_DIR, 'remote-host-identity-corrupt-dark--mocked.png'), fullPage: false });
  });

  test('first mount waits for live status and then paints the daemon without reload', async ({ page }) => {
    let releaseResponse!: () => void;
    const responseGate = new Promise<void>(resolve => { releaseResponse = resolve; });
    const now = new Date().toISOString();
    await page.unroute('**/api/clients');
    await page.unroute('**/api/clients/*/telemetry?window=*');
    await page.route('**/api/clients', async route => {
      await responseGate;
      await route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify([{
        id: 'agent-runner-01', displayName: 'agent-runner-01', kind: 'service',
        registeredAt: now, lastSeenAt: now, runnerGitStatus: 'ready',
        runnerDaemonState: 'running', runnerActiveSlots: 1, runnerAvailableSlots: 19,
      }]) });
    });
    await page.route('**/api/clients/agent-runner-01/telemetry?window=*', route => route.fulfill({
      status: 200, contentType: 'application/json', body: JSON.stringify({
        clientId: 'agent-runner-01', window: '14d', findings: [], points: [{
          timestamp: now, cpuPercent: 53, load1: 7.7, load5: 7.1, load15: 6.8,
          memoryUsedBytes: 34_000_000_000, memoryTotalBytes: 64_000_000_000,
          swapInBytesPerSecond: 0, swapOutBytesPerSecond: 0, cpuStealPercent: 0,
          ioWaitPercent: 2.1, cpuCores: 12, activeSlots: 1,
        }],
      }),
    }));

    await page.goto('/#/workspace/settings/remote-hosts');
    await page.getByTestId('remote-host-primary-row').filter({ hasText: 'agent-runner-01' }).first().click();
    const remote = page.getByTestId('remote-host-card').filter({ hasText: 'agent-runner-01' });
    await expect(remote.getByTestId('remote-host-status')).toContainText('Loading live status');
    await expect(remote).not.toContainText('Daemonstopped');

    releaseResponse();

    await expect(remote.getByTestId('remote-host-status')).toContainText('Online');
    await expandHost(remote);
    await expect(remote.getByTestId('remote-host-activity')).toContainText('Daemonrunning');
    await expect(remote.getByTestId('remote-host-run-pool')).toContainText('1 active');
    await expect(remote.getByTestId('remote-host-gate-pool')).toHaveCount(0);
    await expect(remote.getByTestId('remote-host-vitals')).toContainText('53%');
    await expect(remote.getByTestId('remote-host-slots-context')).toContainText('1 RUN active · host load 7.7 of 12 cores');
    await remote.scrollIntoViewIfNeeded();
    await setTheme(page, 'light');
    await page.screenshot({ path: join(SHOT_DIR, 'remote-host-live-first-mount-light--mocked.png'), fullPage: false });
    await setTheme(page, 'dark');
    await page.screenshot({ path: join(SHOT_DIR, 'remote-host-live-first-mount-dark--mocked.png'), fullPage: false });
  });

  test('shows and centrally updates the host runtime capacity', async ({ page }) => {
    const now = new Date().toISOString();
    let capacityBody: Record<string, unknown> | null = null;
    let projectPolicyBody: Record<string, unknown> | null = null;
    await page.unroute('**/api/v1/management/remote-hosts');
    await page.route('**/api/v1/management/remote-hosts', route => route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify([{
        runnerId: 'agent-runner-01',
        name: 'agent-runner-01',
        hostId: 'runner-host-a',
        instanceId: 'runner-host-a:1',
        runnerVersion: '1.0.0',
        protocolVersion: 3,
        status: 'active',
        registeredAt: now,
        lastSeenAt: now,
        hostAdmission: {
          hostId: 'runner-host-a',
          admissionState: 'open',
          automaticDrainReason: null,
          automaticDrainAt: null,
          operatorDrainReason: null,
          operatorDrainAt: null,
        },
        capabilities: [],
        telemetry: null,
        runtimeCapacity: {
          hostId: 'runner-host-a',
          maxParallelism: 4,
          targetLoadPercent: 80,
          rampStrategy: 'balanced',
          version: 1,
          updatedAt: now,
        },
        effectiveMaxParallelism: 4,
        runtimeCapacityAppliedAt: now,
        runtimeCapacityAppliedVersion: 1,
        projectPolicy: {
          hostId: 'runner-host-a',
          allowAllProjects: true,
          allowedProjectIds: [],
          version: 1,
          updatedAt: now,
        },
      }]),
    }));
    await page.route('**/api/v1/hosts/runner-host-a/runtime-capacity', async route => {
      capacityBody = route.request().postDataJSON();
      await route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify({
          hostId: 'runner-host-a',
          maxParallelism: 6,
          targetLoadPercent: 85,
          rampStrategy: 'aggressive',
          version: 2,
          updatedAt: now,
        }),
      });
    });
    await page.route('**/api/v1/hosts/runner-host-a/project-policy', async route => {
      projectPolicyBody = route.request().postDataJSON();
      await route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify({
          hostId: 'runner-host-a',
          allowAllProjects: false,
          allowedProjectIds: ['PROJ-001', 'PROJ-002'],
          version: 2,
          updatedAt: now,
        }),
      });
    });

    await page.goto('/#/workspace/settings/execution-hosts');
    const capacityHost = page.locator('[data-testid="remote-host-primary-row"][data-host-row="runner-host-a"]');
    await expect(capacityHost).toBeVisible();
    await capacityHost.click();
    const remote = page.locator('[data-testid="remote-host-card"][data-host="agent-runner-01"]');
    await expandHost(remote);
    await expect(remote.getByTestId('remote-host-release')).toHaveText('1.0.0');
    await expect(remote.getByTestId('remote-host-slots')).toContainText('0 active / 4 free / 4 total');
    await remote.getByTestId('remote-host-capacity-input').fill('6');
    await remote.getByTestId('remote-host-target-load-input').fill('85');
    await remote.getByTestId('remote-host-ramp-select').selectOption('aggressive');
    await remote.getByTestId('remote-host-capacity-save').click();

    await expect.poll(() => capacityBody).toEqual({
      maxParallelism: 6,
      targetLoadPercent: 85,
      rampStrategy: 'aggressive',
      expectedVersion: 1,
    });
    await expect(remote.getByTestId('remote-host-slots')).toContainText('0 active / 6 free / 6 total');
    await expect(remote.getByTestId('remote-host-capacity-awaiting-adoption')).toBeVisible();
    await remote.getByTestId('remote-host-project-policy-mode').selectOption('selected');
    await remote.getByTestId('remote-host-project-policy-ids').fill('PROJ-001, PROJ-002');
    await remote.getByTestId('remote-host-project-policy-save').click();
    await expect.poll(() => projectPolicyBody).toEqual({
      allowAllProjects: false,
      allowedProjectIds: ['PROJ-001', 'PROJ-002'],
      expectedVersion: 1,
    });
    await expect(remote.getByTestId('remote-host-project-policy'))
      .toContainText('Allowed projects: PROJ-001, PROJ-002');
    await expect(remote.getByTestId('remote-host-project-policy-save')).toBeEnabled();
    await setTheme(page, 'dark');
    await remote.screenshot({ path: join(SHOT_DIR, 'runtime-capacity-dark--mocked.png') });
    await setTheme(page, 'light');
    await remote.screenshot({ path: join(SHOT_DIR, 'runtime-capacity-light--mocked.png') });
  });

  test('Drain and graceful Retire require confirmation and keep a revivable retired client', async ({ page }) => {
    let kind = 'service';
    let draining = false;
    const now = new Date().toISOString();
    await page.unroute('**/api/clients');
    await page.route('**/api/clients/*/drain', async route => { draining = true; await route.fulfill({ status: 200, contentType: 'application/json', body: '{}' }); });
    await page.route('**/api/clients/*/retire', async route => { draining = true; kind = 'retired'; await route.fulfill({ status: 200, contentType: 'application/json', body: '{}' }); });
    await page.route('**/api/clients/*/revive', async route => { draining = false; kind = 'service'; await route.fulfill({ status: 200, contentType: 'application/json', body: '{}' }); });
    await page.route('**/api/clients', async route => {
      await route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify([{
        id: 'agent-runner-01', displayName: 'agent-runner-01', kind, registeredAt: now, lastSeenAt: now,
        drainRequestedAt: draining ? now : null, retireRequestedAt: draining ? now : null,
        runnerGitStatus: 'ready', runnerDaemonState: kind === 'retired' ? 'stopped' : 'running', runnerActiveSlots: 0, runnerAvailableSlots: 2,
      }]) });
    });
    await page.goto('/#/workspace/settings/remote-hosts');
    await expect(page.getByTestId('remote-hosts-panel')).toBeVisible();

    await page.getByTestId('remote-host-primary-row').filter({ hasText: 'agent-runner-01' }).first().click();
    let card = page.getByTestId('remote-host-card').filter({ hasText: 'agent-runner-01' });
    await checkStudioHint(card.getByTestId('remote-host-action-drain'), 'Stop new leases. Running work continues until it finishes.', 'remote-hosts');
    await card.getByTestId('remote-host-action-drain').click();
    await expect(card.getByTestId('remote-host-status')).toContainText('Draining');

    await card.getByTestId('remote-host-action-retire').click();
    await expect(page.getByTestId('remote-host-confirm')).toContainText('No new leases');
    await expect(page.getByTestId('remote-host-confirm')).toContainText('remains visible and can be revived');
    await page.screenshot({ path: join(SHOT_DIR, 'remote-host-retire-confirm-dark.png'), fullPage: false });
    await page.getByTestId('remote-host-confirm-submit').click();
    card = page.getByTestId('remote-host-card').filter({ hasText: 'agent-runner-01' });
    await expect(card).toHaveCount(0);
    await page.getByTestId('remote-hosts-retired-filter').click();
    card = page.getByTestId('remote-host-card').filter({ hasText: 'agent-runner-01' });
    await expect(card).toHaveAttribute('data-retired', 'true');
    await expect(card.getByTestId('remote-host-status')).toContainText('Retired');
    await card.scrollIntoViewIfNeeded();
    await page.screenshot({ path: join(SHOT_DIR, 'remote-host-retired-revive-dark.png'), fullPage: false });
    await card.getByTestId('remote-host-action-revive').click();
    await expect(page.getByTestId('remote-hosts-active').getByTestId('remote-host-card').filter({ hasText: 'agent-runner-01' })).toBeVisible();
  });

  test('configures one host and starts setup on the durable CLI task substrate', async ({ page }) => {
    let createBody: Record<string, unknown> | null = null;
    const providerSecret = ['sk', 'ant', 'oat01', 'playwright-provider-secret'].join('-');
    await page.unroute('**/api/tasks');
    await page.route('**/api/tasks', async route => {
      if (route.request().method() !== 'POST') {
        await route.fulfill({ status: 200, contentType: 'application/json', body: '[]' });
        return;
      }
      createBody = route.request().postDataJSON();
      await route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ id: 'onboard-runner-02' }) });
    });
    const taskDetailNotMounted = (route: Route) => route.fulfill({
      status: 404,
      contentType: 'application/json',
      body: JSON.stringify({ error: 'mocked-task-detail-not-mounted' }),
    });
    await page.route('**/api/tasks/onboard-runner-02**', taskDetailNotMounted);
    await page.route('**/api/v1/projects/*/tasks/onboard-runner-02**', taskDetailNotMounted);
    await page.route('**/api/v1/management/remote-hosts/provider-auth', route => route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify({
        provider: 'claude', environmentVariable: 'CLAUDE_CODE_OAUTH_TOKEN',
        host: 'agent-runner', state: 'installed-awaiting-runner',
        detail: 'The protected EnvironmentFile was installed.', requestedAt: new Date().toISOString(),
        restartedServices: [], processEnvironmentVerified: false,
      }),
    }));

    await page.goto('/#/workspace/settings/remote-hosts');
    await page.getByTestId('remote-host-primary-row').filter({ hasText: 'agent-runner-01' }).first().click();
    const remote = page.getByTestId('remote-host-card').filter({ hasText: 'agent-runner-01' });
    await expandHost(remote);
    await remote.getByTestId('remote-host-action-setup').click();

    await expect(page.getByTestId('runner-setup-dialog')).toBeVisible();
    await expect(page.getByTestId('runner-setup-loopback-block')).toContainText('Loopback is not remotely reachable');
    await expect(page.getByTestId('visible-cli-task-card')).toBeHidden();

    await page.getByTestId('runner-setup-ssh').fill('agent-runner');
    await page.getByTestId('runner-setup-git-remote').fill('https://github.com/example/agent-studio.git');
    await page.getByTestId('runner-setup-git-push-remote').fill('git@github.com:example/agent-studio.git');
    await page.getByTestId('runner-setup-connection-mode').selectOption('tunnel');
    await page.getByTestId('runner-setup-provider-auth-secret').fill(providerSecret);
    await page.getByTestId('runner-setup-provider-auth-provision').click();
    await expect(page.getByTestId('runner-setup-provider-auth-secret')).toHaveValue('');
    await expect(page.getByTestId('runner-setup-provider-auth-status')).toHaveAttribute('data-state', 'waiting');

    await expect(page.getByTestId('visible-cli-task-card')).toBeVisible();
    await expect(page.getByTestId('visible-cli-task-prompt')).toContainText('Reachability gate (must run first)');
    await expect(page.getByTestId('visible-cli-task-prompt')).toContainText('/etc/agent-runner/provider-auth.env');
    await expect(page.getByTestId('visible-cli-task-prompt')).not.toContainText(providerSecret);
    await expect(page.getByTestId('visible-cli-task-duration')).toContainText('10 to 20 minutes');
    await page.screenshot({ path: join(SHOT_DIR, 'remote-host-runner-setup--mocked.png'), fullPage: false });
    await page.getByTestId('visible-cli-task-start').click();

    await expect.poll(() => createBody).not.toBeNull();
    expect(createBody).toMatchObject({
      title: 'Set up agent host on agent-runner-01',
      agent: 'codex',
      targetState: '2-ready',
      watchPath: 'C:/projects/agent-taskboard',
    });
    expect(String(createBody?.['promptMarkdown'])).toContain('## CLI input');
    expect(String(createBody?.['promptMarkdown'])).toContain('bash scripts/remote-runner-onboard.sh');
    expect(String(createBody?.['promptMarkdown'])).toContain("--host 'agent-runner'");
    expect(String(createBody?.['promptMarkdown'])).toContain('X-Client-Id: agent-runner-01');
    expect(String(createBody?.['promptMarkdown'])).toContain('Provider credentials were already delivered by Studio through SSH stdin');
    expect(String(createBody?.['promptMarkdown'])).not.toContain(providerSecret);
  });

  test('shows provider auth retrying, limited, expiring, signed-out, and unknown states', async ({ page }) => {
    const now = Date.now();
    const capability = (key: string, advertisedStatus: string, detail?: string) => ({
      key, category: key.split(':')[0], advertisedStatus, healthState: 'healthy',
      reason: null, advertisedAt: new Date(now - 30_000).toISOString(),
      freshUntil: new Date(now + 120_000).toISOString(), isFresh: true,
      firstFailureAt: null, lastFailureAt: null, cooldownUntil: null,
      canaryClaimId: null, consecutiveFailures: 0, version: null,
      identity: key.split(':')[1], detail, affectedClaims: [], recoveryHistory: [],
    });
    const claude = {
      ...capability('provider-auth:claude', 'unavailable', 'Not logged in'),
      signal: 'signed-out',
      recoveryHistory: [{
        occurredAt: new Date(now - 30_000).toISOString(), fromState: 'ready',
        toState: 'unavailable', reason: 'Provider probe changed.',
      }],
    };
    const codex = {
      ...capability('provider-auth:codex', 'ready', 'Transient auth error, retrying after a token refresh race.'),
      signal: 'transient-auth-error',
    };
    const copilot = {
      ...capability('provider-auth:copilot', 'limited', 'Rate-limited until the provider reset.'),
      signal: 'rate-limited', limitedUntil: new Date(now + 15 * 60_000).toISOString(),
    };
    const antigravity = {
      ...capability('provider-auth:antigravity', 'ready', 'Active session confirmed; credentials expire soon.'),
      signal: 'credentials-expiring',
      expiresAt: new Date(now + 10 * 24 * 60 * 60_000).toISOString(),
    };
    await page.unroute('**/api/v1/management/remote-hosts');
    await page.route('**/api/v1/management/remote-hosts', route => route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify([{
        runnerId: 'agent-runner-01', name: 'agent-runner-01', hostId: 'host-berlin',
        instanceId: 'coding', runnerVersion: '1.2.0', protocolVersion: 2, status: 'active',
        registeredAt: new Date(now - 86_400_000).toISOString(), lastSeenAt: new Date(now).toISOString(),
        hostAdmission: { hostId: 'host-berlin', admissionState: 'open' },
        capabilities: [
          capability('cli-execution:claude', 'ready'), claude,
          capability('model-acceptance:claude:claude-opus-5-5', 'ready'),
          capability('cli-execution:codex', 'ready'), codex,
          copilot, antigravity,
          capability('cli-execution:gemini', 'ready'),
        ],
        telemetry: null,
      }]),
    }));

    await page.goto('/#/workspace/settings/remote-hosts');
    const providerHost = page.getByTestId('remote-host-role-row').filter({ hasText: 'agent-runner-01' });
    await expect(providerHost).toBeVisible();
    await providerHost.click();
    const remote = page.locator('[data-testid="remote-host-card"][data-host="agent-runner-01"]');
    await expandHost(remote);
    await expect(remote.getByTestId('remote-host-provider-auth-claude')).toHaveAttribute('data-state', 'unavailable');
    await expect(remote.getByTestId('remote-host-models-claude')).toContainText('claude-opus-5-5');
    await expect(remote.getByTestId('remote-host-provider-auth-codex')).toHaveAttribute('data-state', 'retrying');
    await expect(remote.getByTestId('remote-host-provider-auth-copilot')).toHaveAttribute('data-state', 'limited');
    await expect(remote.getByTestId('remote-host-provider-auth-copilot')).toContainText('rate limited');
    await expect(remote.getByTestId('remote-host-provider-auth-antigravity')).toHaveAttribute('data-state', 'expiring');
    await expect(remote.getByTestId('remote-host-provider-auth-gemini')).toHaveAttribute('data-state', 'unknown');
    await expect(remote.getByTestId('remote-host-provider-auth-expiry-antigravity')).toContainText('Expires in 10 days');
    await expect(remote.getByTestId('remote-host-provider-auth-history-claude')).toContainText('ready → unavailable');
    await remote.getByTestId('remote-host-provider-auth-claude').hover();
    await expect(page.getByRole('tooltip')).toContainText('Not logged in');

    await setTheme(page, 'dark');
    await remote.screenshot({ path: join(SHOT_DIR, 'provider-auth-states-dark--mocked.png') });
    await setTheme(page, 'light');
    await remote.screenshot({ path: join(SHOT_DIR, 'provider-auth-states-light--mocked.png') });
  });

  test('completes host-owned Codex device sign-in and waits for the fresh provider probe', async ({ page, devBackend }) => {
    void devBackend;
    const code = `${'A'.repeat(4)}-${'B'.repeat(4)}`;
    const now = Date.now();
    let allowCompletion = false;
    let signInCompleted = false;
    let requestedBody: Record<string, unknown> | null = null;
    const authCapability = (ready: boolean) => ({
      key: 'provider-auth:codex', category: 'provider-auth',
      advertisedStatus: ready ? 'ready' : 'unavailable', healthState: 'healthy',
      signal: ready ? 'ok' : 'signed-out',
      reason: null, detail: ready ? 'Active session confirmed.' : 'Not logged in',
      advertisedAt: new Date(now + (ready ? 30_000 : 0)).toISOString(),
      freshUntil: new Date(now + 180_000).toISOString(), isFresh: true,
      firstFailureAt: null, lastFailureAt: null, cooldownUntil: null, canaryClaimId: null,
      consecutiveFailures: 2, version: null, identity: 'codex', affectedClaims: [], recoveryHistory: [],
    });
    const snapshot = () => [{
      runnerId: 'agent-runner-01', name: 'agent-runner-01', hostId: 'agent-runner-01',
      instanceId: 'coding', runnerVersion: '1.2.0', protocolVersion: 2, status: 'active',
      registeredAt: new Date(now - 86_400_000).toISOString(), lastSeenAt: new Date().toISOString(),
      hostAdmission: { hostId: 'agent-runner-01', admissionState: 'open' },
      capabilities: [{
        key: 'cli-execution:codex', category: 'cli-execution', advertisedStatus: 'ready',
        healthState: 'healthy', advertisedAt: new Date(now).toISOString(),
        freshUntil: new Date(now + 180_000).toISOString(), isFresh: true,
        consecutiveFailures: 0, affectedClaims: [], recoveryHistory: [],
      }, authCapability(signInCompleted)], telemetry: null,
    }];

    await page.unroute('**/api/v1/management/remote-hosts');
    await page.route('**/api/v1/management/remote-hosts', route => route.fulfill({
      status: 200, contentType: 'application/json', body: JSON.stringify(snapshot()),
    }));
    await page.route('**/api/v1/management/device-logins', async route => {
      requestedBody = route.request().postDataJSON() as Record<string, unknown>;
      await route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify({
          handle: 'codex_fake_session', state: 'queued', sessionKey: 'browser-session',
          verificationUrl: null,
          userCode: null, expiresAt: new Date(now + 900_000).toISOString(),
        }),
      });
    });
    await page.route('**/api/v1/management/device-logins/*', route => {
      signInCompleted = allowCompletion;
      return route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify({
          handle: 'codex_fake_session', state: allowCompletion ? 'completed' : 'running',
          detail: allowCompletion ? 'Codex sign-in completed.' : 'Waiting for browser sign-in.',
          verificationUrl: allowCompletion ? null : 'https://auth.openai.com/codex/device',
          userCode: allowCompletion ? null : code,
          expiresAt: new Date(now + 900_000).toISOString(),
        }),
      });
    });

    await page.goto('/#/workspace/settings/remote-hosts');
    await page.getByTestId('remote-host-primary-row').filter({ hasText: 'agent-runner-01' }).first().click();
    const remote = page.getByTestId('remote-host-card').filter({ hasText: 'agent-runner-01' });
    const evidenceDir = resolve(process.env.JOB_RESULTS_DIR ?? '../results', 'codex-sign-in');
    mkdirSync(evidenceDir, { recursive: true });
    await expandHost(remote);
    await expect(remote.getByTestId('remote-host-provider-auth-codex')).toHaveAttribute('data-state', 'unavailable');
    await setTheme(page, 'dark');
    await remote.getByTestId('remote-host-provider-auth').screenshot({
      path: join(evidenceDir, 'codex-sign-in-action-dark--mocked.png'),
    });
    await setTheme(page, 'light');
    await remote.getByTestId('remote-host-provider-auth').screenshot({
      path: join(evidenceDir, 'codex-sign-in-action-light--mocked.png'),
    });
    await remote.getByTestId('remote-host-codex-sign-in').click();
    const dialog = page.getByTestId('codex-sign-in-dialog');
    await expect(dialog).toBeVisible();
    await expect(dialog.getByTestId('codex-sign-in-url')).toHaveAttribute('href', 'https://auth.openai.com/codex/device');
    await expect(dialog.getByTestId('codex-sign-in-code')).toContainText(code);
    await expect.poll(() => requestedBody).not.toBeNull();
    expect(requestedBody).toEqual({ hostId: 'agent-runner-01', provider: 'codex', targetRunnerId: 'agent-runner-01' });

    await setTheme(page, 'dark');
    await dialog.screenshot({ path: join(evidenceDir, 'codex-device-sign-in-dark--mocked.png') });
    await setTheme(page, 'light');
    await dialog.screenshot({ path: join(evidenceDir, 'codex-device-sign-in-light--mocked.png') });

    allowCompletion = true;
    await expect(dialog).toBeHidden({ timeout: 10_000 });
    await expect(remote.getByTestId('remote-host-provider-auth-codex')).toHaveAttribute('data-state', 'ok');
  });

  test('completes host-owned Claude sign-in and waits for the fresh provider probe', async ({ page, devBackend }) => {
    void devBackend;
    const now = Date.now();
    let allowCompletion = false;
    let signInCompleted = false;
    let requestedBody: Record<string, unknown> | null = null;
    const authCapability = (ready: boolean) => ({
      key: 'provider-auth:claude', category: 'provider-auth',
      advertisedStatus: ready ? 'ready' : 'unavailable', healthState: 'healthy',
      signal: ready ? 'ok' : 'signed-out',
      reason: null, detail: ready ? 'Active session confirmed.' : 'Not logged in',
      advertisedAt: new Date(now + (ready ? 30_000 : 0)).toISOString(),
      freshUntil: new Date(now + 180_000).toISOString(), isFresh: true,
      firstFailureAt: null, lastFailureAt: null, cooldownUntil: null, canaryClaimId: null,
      consecutiveFailures: 2, version: null, identity: 'claude', affectedClaims: [], recoveryHistory: [],
    });
    const snapshot = () => [{
      runnerId: 'agent-runner-01', name: 'agent-runner-01', hostId: 'agent-runner-01',
      instanceId: 'coding', runnerVersion: '1.2.0', protocolVersion: 2, status: 'active',
      registeredAt: new Date(now - 86_400_000).toISOString(), lastSeenAt: new Date().toISOString(),
      hostAdmission: { hostId: 'agent-runner-01', admissionState: 'open' },
      capabilities: [{
        key: 'cli-execution:claude', category: 'cli-execution', advertisedStatus: 'ready',
        healthState: 'healthy', advertisedAt: new Date(now).toISOString(),
        freshUntil: new Date(now + 180_000).toISOString(), isFresh: true,
        consecutiveFailures: 0, affectedClaims: [], recoveryHistory: [],
      }, authCapability(signInCompleted)], telemetry: null,
    }];

    await page.unroute('**/api/v1/management/remote-hosts');
    await page.route('**/api/v1/management/remote-hosts', route => route.fulfill({
      status: 200, contentType: 'application/json', body: JSON.stringify(snapshot()),
    }));
    await page.route('**/api/v1/management/remote-hosts/*/claude-sign-in', async route => {
      requestedBody = route.request().postDataJSON() as Record<string, unknown>;
      await route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify({
          handle: 'claude_fake_session', state: 'pending',
          verificationUrl: 'https://claude.ai/setup-token/mock',
          expiresAt: new Date(now + 900_000).toISOString(),
        }),
      });
    });
    await page.route('**/api/v1/management/remote-hosts/*/claude-sign-in/*', route => {
      signInCompleted = allowCompletion;
      return route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify({
          handle: 'claude_fake_session', state: allowCompletion ? 'completed' : 'pending',
          detail: allowCompletion ? 'Claude sign-in completed.' : 'Waiting for browser sign-in.',
          requestedAt: new Date(now).toISOString(), expiresAt: new Date(now + 900_000).toISOString(),
          completedAt: allowCompletion ? new Date().toISOString() : null,
        }),
      });
    });

    await page.goto('/#/workspace/settings/remote-hosts');
    await page.getByTestId('remote-host-primary-row').filter({ hasText: 'agent-runner-01' }).first().click();
    const remote = page.getByTestId('remote-host-card').filter({ hasText: 'agent-runner-01' });
    const evidenceDir = resolve(process.env.JOB_RESULTS_DIR ?? '../results', 'claude-sign-in');
    mkdirSync(evidenceDir, { recursive: true });
    await expandHost(remote);
    await expect(remote.getByTestId('remote-host-provider-auth-claude')).toHaveAttribute('data-state', 'unavailable');
    await remote.getByTestId('remote-host-claude-sign-in').click();
    const dialog = page.getByTestId('claude-sign-in-dialog');
    await expect(dialog).toBeVisible();
    await expect(dialog.getByTestId('claude-sign-in-url')).toHaveAttribute('href', 'https://claude.ai/setup-token/mock');
    await expect.poll(() => requestedBody).not.toBeNull();
    expect(requestedBody).toEqual({ sshTarget: 'agent-runner',
      idempotencyKey: expect.stringMatching(/^signin-[0-9a-f-]{36}$/), mode: 'environment' });

    await setTheme(page, 'dark');
    await dialog.screenshot({ path: join(evidenceDir, 'claude-device-sign-in-dark--mocked.png') });
    await setTheme(page, 'light');
    await dialog.screenshot({ path: join(evidenceDir, 'claude-device-sign-in-light--mocked.png') });

    allowCompletion = true;
    await expect(dialog).toBeHidden({ timeout: 10_000 });
    await expect(remote.getByTestId('remote-host-provider-auth-claude')).toHaveAttribute('data-state', 'ok');
  });

  test('surfaces a failed startup push probe as a read-only host', async ({ page }) => {
    await page.unroute('**/api/clients');
    await page.route('**/api/clients', route => route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify([{
        id: 'agent-runner-01', displayName: 'agent-runner-01', kind: 'service',
        registeredAt: '2026-07-11T19:00:00Z', lastSeenAt: new Date().toISOString(),
        runnerGitStatus: 'read-only', runnerGitDetail: 'push-dry-run failed (128): permission denied',
      }]),
    }));

    await page.goto('/#/workspace/settings/remote-hosts');
    await page.getByTestId('remote-host-primary-row').filter({ hasText: 'agent-runner-01' }).first().click();
    const remote = page.getByTestId('remote-host-card').filter({ hasText: 'agent-runner-01' });
    await expandHost(remote);
    const badge = remote.getByTestId('remote-host-git-status');
    await expect(badge).toBeVisible();
    await expect(badge).toContainText('Fallback repo: blocked');
    await badge.hover();
    await expect(page.getByRole('tooltip')).toContainText('permission denied');
    await page.screenshot({ path: join(SHOT_DIR, 'remote-host-read-only--mocked.png'), fullPage: false });
  });

  test('shows missing workflow permission with a concrete token fix and keeps inflow open', async ({ page }) => {
    await page.unroute('**/api/clients');
    await page.route('**/api/clients', route => route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify([{
        id: 'agent-runner-01', displayName: 'agent-runner-01', kind: 'service',
        registeredAt: '2026-07-26T09:00:00Z', lastSeenAt: new Date().toISOString(),
        runnerGitStatus: 'ready-no-workflow-scope',
        runnerGitDetail: 'contents ready; GitHub workflow scope missing',
      }]),
    }));

    await page.goto('/#/workspace/settings/remote-hosts');
    await page.getByTestId('remote-host-primary-row').filter({ hasText: 'agent-runner-01' }).first().click();
    const remote = page.getByTestId('remote-host-card').filter({ hasText: 'agent-runner-01' });
    await expandHost(remote);
    await expect(remote.getByTestId('remote-host-git-status')).toContainText('Fallback repo: ok');
    await expect(remote.getByTestId('remote-host-workflow-status'))
      .toContainText('Fallback workflow: permission missing');
    const fix = remote.getByTestId('remote-host-token-scope-fix');
    await expect(fix).toContainText('update both credential URL forms');
    await expect(fix.getByRole('link', { name: 'Open token requirements' }))
      .toHaveAttribute(
        'href',
        'https://github.com/agent-orc/agent-studio/blob/main/docs/operations/setup/linux-runner-host.md#token-requirements',
      );
    await expect(remote.getByTestId('remote-host-activity')).toContainText('Task inflowopen');
    await setTheme(page, 'light');
    await page.screenshot({
      path: join(SHOT_DIR, 'remote-host-workflow-scope--light--mocked.png'),
      fullPage: false,
    });
    await setTheme(page, 'dark');
    await page.screenshot({
      path: join(SHOT_DIR, 'remote-host-workflow-scope--dark--mocked.png'),
      fullPage: false,
    });
  });

  test('shows a stale Task Server route as a visible host outage in both themes', async ({ page }) => {
    const now = Date.now();
    const failureStartedAt = new Date(now - 6 * 60_000).toISOString();
    await page.unroute('**/api/v1/management/remote-hosts');
    await page.route('**/api/v1/management/remote-hosts', route => route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify([{
        runnerId: 'agent-runner-01', name: 'agent-runner-01', hostId: 'host-berlin',
        instanceId: 'review', runnerVersion: '1.2.0', protocolVersion: 2,
        status: 'active', registeredAt: new Date(now - 86_400_000).toISOString(),
        lastSeenAt: failureStartedAt,
        hostAdmission: {
          hostId: 'host-berlin', admissionState: 'open', automaticDrainReason: null,
          automaticDrainAt: null, operatorDrainReason: null, operatorDrainAt: null,
        },
        capabilities: [{
          key: 'task-server:connectivity', category: 'foundation', advertisedStatus: 'ready',
          healthState: 'healthy', reason: null, advertisedAt: failureStartedAt,
          freshUntil: new Date(now - 3 * 60_000).toISOString(), isFresh: false,
          firstFailureAt: null, lastFailureAt: null, cooldownUntil: null,
          canaryClaimId: null, consecutiveFailures: 0, version: null,
          identity: '127.0.0.1:15031', detail: 'Task Server route reachable before the outage.',
          affectedClaims: [], recoveryHistory: [],
        }],
        telemetry: {
          observedAt: failureStartedAt, cpuPercent: 7, memoryUsedBytes: 4_000_000_000,
          memoryTotalBytes: 16_000_000_000, cpuCores: 6,
          taskServerConnectionStatus: 'unreachable',
          taskServerConnectionObservedAt: failureStartedAt,
          taskServerConnectionFailureStartedAt: failureStartedAt,
          taskServerConnectionConsecutiveFailures: 61,
          taskServerConnectionEscalatedAt: new Date(now - 60_000).toISOString(),
          taskServerConnectionLastError: 'connection refused',
        },
      }]),
    }));

    await page.goto('/#/workspace/settings/remote-hosts');
    await expect(page.getByTestId('environment-attention')).toBeVisible();
    const outageHost = page.locator('[data-testid="remote-host-primary-row"][data-host-row="host-berlin"]');
    await expect(outageHost).toBeVisible();
    await outageHost.click();
    const remote = page.locator('[data-testid="remote-host-card"][data-host="agent-runner-01"]');
    await expandHost(remote);
    await expect(remote.getByTestId('remote-host-task-server-route')).toContainText('unreachable');
    const route = remote.getByTestId('remote-host-task-server-route-state');
    await expect(route).toContainText('Task Server route unreachable');
    await expect(route).toContainText('No connectivity advertisement has arrived');
    await expect(route).toContainText('Check the tunnel');

    await setTheme(page, 'dark');
    await remote.screenshot({ path: join(SHOT_DIR, 'task-server-route-outage-dark--mocked.png') });
    await setTheme(page, 'light');
    await remote.screenshot({ path: join(SHOT_DIR, 'task-server-route-outage-light--mocked.png') });
  });

  test('shows selective capability drain, canary context, affected claims, and recovery history without freshening stale metrics', async ({ page }) => {
    const now = Date.now();
    await page.unroute('**/api/v1/management/remote-hosts');
    await page.route('**/api/v1/management/remote-hosts', route => route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify([{
        runnerId: 'agent-runner-01',
        name: 'agent-runner-01',
        hostId: 'host-berlin',
        instanceId: 'coding-codex',
        runnerVersion: '1.2.0',
        protocolVersion: 2,
        status: 'active',
        registeredAt: new Date(now - 86_400_000).toISOString(),
        lastSeenAt: new Date(now - 15_000).toISOString(),
        hostAdmission: {
          hostId: 'host-berlin',
          admissionState: 'open',
          automaticDrainReason: null,
          automaticDrainAt: null,
          operatorDrainReason: null,
          operatorDrainAt: null,
        },
        capabilities: [{
          key: 'provider-auth:codex',
          category: 'provider-auth',
          advertisedStatus: 'ready',
          healthState: 'draining',
          reason: 'ProviderUnauthorized: Codex returned 401',
          advertisedAt: new Date(now - 30_000).toISOString(),
          freshUntil: new Date(now + 120_000).toISOString(),
          isFresh: true,
          firstFailureAt: new Date(now - 90_000).toISOString(),
          lastFailureAt: new Date(now - 30_000).toISOString(),
          cooldownUntil: new Date(now + 90_000).toISOString(),
          canaryClaimId: 'run_canary',
          consecutiveFailures: 2,
          version: 'available',
          identity: 'codex',
          affectedClaims: ['run:run_active', 'review:review_active'],
          recoveryHistory: [{
            occurredAt: new Date(now - 30_000).toISOString(),
            fromState: 'suspect',
            toState: 'draining',
            reason: 'Codex returned 401',
            claimId: 'run_active',
          }],
        }],
        telemetry: {
          observedAt: new Date(now - 10 * 60_000).toISOString(),
          cpuPercent: 99,
          memoryUsedBytes: 15_000_000_000,
          memoryTotalBytes: 16_000_000_000,
          cpuCores: 4,
          diskFreeBytes: 1,
          diskTotalBytes: 100,
        },
      }]),
    }));

    await page.goto('/#/workspace/settings/remote-hosts');
    const capabilityHost = page.locator('[data-testid="remote-host-primary-row"][data-host-row="host-berlin"]');
    await expect(capabilityHost).toBeVisible();
    await capabilityHost.click();
    const card = page.locator('[data-testid="remote-host-card"][data-host="agent-runner-01"]');
    await expandHost(card);
    const capability = card.getByTestId('remote-host-capability-provider-auth:codex');
    await expect(capability).toContainText('draining');
    await expect(capability).toContainText('Codex returned 401');
    await expect(capability).toContainText('run_canary');
    await expect(capability).toContainText('run:run_active, review:review_active');
    await capability.getByText('Recovery history · 1').click();
    await expect(capability).toContainText('suspect → draining');
    await expect(card.getByTestId('remote-host-vitals')).not.toContainText('99%');
    await page.screenshot({ path: join(SHOT_DIR, 'remote-host-capability-drain--mocked.png'), fullPage: false });
  });

  test('labels automatic whole-host drain separately from operator-requested drain', async ({ page }) => {
    const now = new Date().toISOString();
    await page.unroute('**/api/v1/management/remote-hosts');
    await page.route('**/api/v1/management/remote-hosts', route => route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify([{
        runnerId: 'agent-runner-01', name: 'agent-runner-01', hostId: 'host-berlin',
        instanceId: 'coding', runnerVersion: '1.2.0', protocolVersion: 2,
        status: 'active', registeredAt: now, lastSeenAt: now,
        hostAdmission: {
          hostId: 'host-berlin', admissionState: 'automatic-draining',
          automaticDrainReason: 'host:disk: DiskFull', automaticDrainAt: now,
          operatorDrainReason: 'planned maintenance', operatorDrainAt: now,
        },
        capabilities: [],
        telemetry: null,
      }]),
    }));
    await page.goto('/#/workspace/settings/remote-hosts');
    const drainedHost = page.locator('[data-testid="remote-host-primary-row"][data-host-row="host-berlin"]');
    await expect(drainedHost).toBeVisible();
    await drainedHost.click();
    const card = page.locator('[data-testid="remote-host-card"][data-host="agent-runner-01"]');
    await expandHost(card);
    const admission = card.getByTestId('remote-host-admission');
    await expect(admission).toContainText('Automatic whole-host drain');
    await expect(admission).toContainText('host:disk');
    await expect(admission).not.toContainText('Operator-requested');
    const operatorAdmission = card.getByTestId('remote-host-operator-admission');
    await expect(operatorAdmission).toContainText('Operator-requested host drain');
    await expect(operatorAdmission).toContainText('planned maintenance');
    await expect(operatorAdmission).not.toContainText('Automatic');
  });

  test('shows the missing repository URL claim refusal in Remote Hosts', async ({ page }) => {
    await page.unroute('**/api/clients');
    await page.route('**/api/clients', route => route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify([{
        id: 'agent-runner-01', displayName: 'agent-runner-01', kind: 'service',
        registeredAt: '2026-07-22T10:00:00Z', lastSeenAt: new Date().toISOString(),
        runnerGitStatus: 'ready',
        runnerProjectPreflights: [{
          projectId: 'PROJ-042', projectName: 'Payments', registrationFingerprint: 'a'.repeat(64),
          repositoryUrl: null, fetchUrl: null, pushUrl: null, status: 'failed',
          detail: 'Remote execution is not claimable: repositoryUrl is missing; repository URL is not configured.',
          checkedAt: '2026-08-08T10:01:00Z',
        }],
      }]),
    }));

    await page.goto('/#/workspace/settings/remote-hosts');
    await page.getByTestId('remote-host-primary-row').filter({ hasText: 'agent-runner-01' }).first().click();
    const remote = page.getByTestId('remote-host-card').filter({ hasText: 'agent-runner-01' });
    await expandHost(remote);
    const failure = remote.getByTestId('remote-host-project-preflight-failures');
    await expect(failure).toContainText('Payments');
    await expect(failure).toContainText('repositoryUrl is missing');
    for (const theme of ['dark', 'light'] as const) {
      await setTheme(page, theme);
      await remote.screenshot({
        path: join(SHOT_DIR, `remote-host-repository-warning-${theme}--mocked.png`),
      });
    }
  });

  test('shows persisted performance history, slot context, and a throttling finding', async ({ page }) => {
    await page.unroute('**/api/clients');
    await page.route('**/api/clients', route => route.fulfill({
      status: 200, contentType: 'application/json', body: JSON.stringify([{
        id: 'agent-runner-01', displayName: 'agent-runner-01', kind: 'service',
        registeredAt: '2026-07-11T18:00:00Z', lastSeenAt: new Date().toISOString(),
      }]),
    }));
    const now = Date.now();
    const points = Array.from({ length: 8 }, (_, index) => ({
      timestamp: new Date(now - (7 - index) * 30_000).toISOString(),
      cpuPercent: 44 + index * 3, load1: 5.7 + index * 0.1, load5: 5.4, load15: 5.1,
      memoryUsedBytes: 36_000_000_000 + index * 300_000_000, memoryTotalBytes: 64_000_000_000,
      swapInBytesPerSecond: 0, swapOutBytesPerSecond: 0, cpuStealPercent: 6.2, ioWaitPercent: 2.1,
      cpuCores: 12, activeSlots: index < 4 ? 5 : 6,
    }));
    await page.route('**/api/clients/agent-runner-01/telemetry?window=*', route => route.fulfill({
      status: 200, contentType: 'application/json', body: JSON.stringify({
        clientId: 'agent-runner-01', window: '14d', points,
        findings: [
          { kind: 'vm-throttled', label: 'VM throttled', since: points[0].timestamp,
            until: points.at(-1)?.timestamp, occurrences: 1, isActive: true },
          { kind: 'oversubscribed', label: 'Oversubscribed', since: points[1].timestamp,
            until: points.at(-1)?.timestamp, occurrences: 1, isActive: true },
          { kind: 'memory-pressure', label: 'Memory pressure', since: points[0].timestamp,
            until: points[2].timestamp, occurrences: 3, isActive: false },
          { kind: 'oversubscribed', label: 'Oversubscribed', since: points[0].timestamp,
            until: points[1].timestamp, occurrences: 2, isActive: false },
          { kind: 'vm-throttled', label: 'VM throttled', since: points[0].timestamp,
            until: points[1].timestamp, occurrences: 4, isActive: false },
        ],
      }),
    }));

    await page.goto('/#/workspace/settings/remote-hosts');
    await page.getByTestId('remote-host-primary-row').filter({ hasText: 'agent-runner-01' }).first().click();
    const remote = page.getByTestId('remote-host-card').filter({ hasText: 'agent-runner-01' });
    await expandHost(remote);
    await expect(remote.getByTestId('remote-host-telemetry')).toBeVisible();
    await expect(remote.getByTestId('remote-host-slots-context')).toContainText('6 RUN active · host load 6.4 of 12 cores');
    await expect(remote.getByTestId('remote-host-findings')).toContainText('VM throttled');
    await expect(remote.getByTestId('remote-host-finding')).toHaveCount(3);
    await expect(remote.getByTestId('remote-host-findings')).toContainText('3× in window');
    await expect(remote.getByTestId('remote-host-findings-more')).toHaveText('+2 more');
    const findingsBox = await remote.getByTestId('remote-host-findings').boundingBox();
    const cardBox = await remote.boundingBox();
    expect(findingsBox).not.toBeNull();
    expect(cardBox).not.toBeNull();
    expect(findingsBox!.x + findingsBox!.width).toBeLessThanOrEqual(cardBox!.x + cardBox!.width);
    await expect(remote.locator('[data-chart]')).toHaveCount(4);

    const inspectedIndex = 4;
    const plots = remote.getByTestId('remote-host-telemetry-plots');
    await plots.scrollIntoViewIfNeeded();
    const bounds = await plots.boundingBox();
    expect(bounds).not.toBeNull();
    await plots.hover({ position: {
      x: bounds!.width * inspectedIndex / (points.length - 1),
      y: bounds!.height / 2,
    } });
    const tooltip = remote.getByTestId('remote-host-telemetry-tooltip');
    await expect(tooltip).toBeVisible();
    await expect(tooltip).toHaveAttribute('data-point-timestamp', points[inspectedIndex].timestamp);
    await expect(tooltip.locator('[data-metric="cpu"]')).toHaveText('56%');
    await expect(tooltip.locator('[data-metric="memory"]')).toHaveText('37.2 GB');
    await expect(tooltip.locator('[data-metric="load"]')).toHaveText('6.1 load');
    await expect(tooltip.locator('[data-metric="slots"]')).toHaveText('6 slots');
    await page.screenshot({ path: join(SHOT_DIR, 'remote-host-telemetry-tooltip--mocked.png'), fullPage: false });
    await setTheme(page, 'light');
    await expect(tooltip).toBeVisible();
    await page.screenshot({ path: join(SHOT_DIR, 'remote-host-telemetry-tooltip-light--mocked.png'), fullPage: false });
    await setTheme(page, 'dark');

    await remote.getByTestId('remote-host-window-1h').click();
    await expect(remote.getByTestId('remote-host-window-1h')).toHaveAttribute('aria-pressed', 'true');
    await page.screenshot({ path: join(SHOT_DIR, 'remote-host-telemetry--mocked.png'), fullPage: false });
  });

  for (const [topology, origin] of [['central', 'https://tasks.example.test'], ['lan', 'https://tasks.lan:5443']] as const) {
    test(`stages a ${topology} coding handoff and lists it only after registration`, async ({ page }, testInfo) => {
      let registered = false;
      await stubStandaloneJobsHub(page);
      const owner = {
        userId: 'owner', username: 'owner', displayName: 'Owner', role: 'owner',
        projectIds: [], disabled: false, mustChangePassword: false, hasFactor: true,
      };
      await page.route('**/api/auth/status', route => route.fulfill({ status: 404 }));
      await page.route('**/api/v1/studio/auth/status', route => route.fulfill({
        json: { authenticated: true, bootstrapRequired: false, user: owner },
      }));
      await page.route('**/api/v1/studio/auth/step-up', route => route.fulfill({ status: 204 }));
      await page.route('**/api/v1/projects', route => route.fulfill({
        json: [{ projectId: 'SETUP', name: 'Controller project', workspaceId: 'test', createdAt: new Date().toISOString() }],
      }));
      const snapshot = (runnerId: string, hostId: string, role: string) => {
        const now = new Date();
        return {
          runnerId, hostId, name: runnerId, instanceId: `${role}-instance`, runnerVersion: '1.2.0',
          protocolVersion: 3, status: 'active', registeredAt: now.toISOString(), lastSeenAt: now.toISOString(),
          hostAdmission: { hostId, admissionState: 'open' },
          capabilities: [{ key: `executor:${role}`, category: 'executor', advertisedStatus: 'ready',
            healthState: 'healthy', advertisedAt: now.toISOString(), isFresh: true,
            freshUntil: new Date(now.getTime() + 120_000).toISOString() }],
        };
      };
      await page.route('**/api/v1/management/remote-hosts', route => route.fulfill({
        json: [{
          ...snapshot('review-a', 'review-container', 'review'),
          runtimeCapacity: { hostId: 'review-container', physicalHostId: 'physical-a',
            maxParallelism: 1, targetLoadPercent: 80, rampStrategy: 'balanced', version: 1 },
        }, ...(registered ? [snapshot('physical-a-coding', 'physical-a', 'coding')] : [])],
      }));
      const fingerprint = 'a'.repeat(64);
      await page.route('**/api/v1/management/coding-role-handoffs', route => {
        const request = route.request().postDataJSON();
        expect(request).toMatchObject({
          serverUrl: origin, runnerName: 'physical-a',
          attachment: { observedRunnerId: 'review-a', machineFingerprint: fingerprint },
        });
        return request.sshTarget === 'runner@physical-a'
          ? route.fulfill({ status: 201, json: {
            runnerId: 'physical-a-coding', enrolmentId: 'enl_fixture',
            expiresAt: new Date(Date.now() + 900_000).toISOString(),
          } })
          : route.fulfill({ status: 502, json: { message: 'SSH delivery could not be confirmed.' } });
      });

      await page.goto('/?coding-handoff=1#/workspace/settings/remote-hosts');
      await page.getByTestId('remote-hosts-add').click();
      await page.getByTestId('add-host-observed-runner').selectOption('review-a');
      await page.getByTestId('add-host-attach-coding').click();
      const dialog = page.getByTestId('runner-setup-dialog');
      await dialog.getByTestId('runner-setup-connection-mode').selectOption(topology);
      await dialog.getByTestId('runner-setup-task-server-url').fill(origin);
      await dialog.getByTestId('runner-setup-fingerprint').fill(fingerprint);
      const verify = async (target: string) => {
        await dialog.getByTestId('runner-setup-ssh').fill(target);
        await dialog.getByTestId('runner-setup-owner-code').fill('123456');
        await dialog.getByRole('button', { name: 'Verify and stage handoff' }).click();
      };
      await verify('runner@wrong');
      await expect(dialog.getByTestId('runner-setup-handoff-error')).toContainText('SSH delivery');
      await expect(dialog.getByTestId('visible-cli-task-card')).toHaveCount(0);

      await verify('runner@physical-a');
      await expect(dialog.getByTestId('runner-setup-handoff-staged')).toContainText('physical-a-coding');
      await expect(dialog.getByTestId('runner-setup-provider-auth-secret')).toHaveCount(0);
      await page.screenshot({ path: join(SHOT_DIR, `coding-handoff-${topology}.png`) });
      const invocation = await dialog.getByTestId('visible-cli-task-card').getByRole('code').textContent();
      expect(invocation).toContain("--runner-id 'physical-a-coding'");
      expect(invocation).not.toMatch(/aosj2|--auth-token|provider-auth|--git-(push-)?remote/);

      const bin = testInfo.outputPath('handoff-bin');
      mkdirSync(bin, { recursive: true });
      const executable = (name: string, script: string) =>
        writeFileSync(join(bin, name), '#!/usr/bin/env bash\nset -eu\n' + script, { mode: 0o700 });
      executable('ssh', `while [[ "$1" != -- ]]; do shift; done
shift
[[ "$1" == runner@physical-a ]] || exit 255
exec bash -c "$2"`);
      executable('curl', '[[ "${@: -1}" == "$TEST_ORIGIN/healthz" ]]');
      executable('sudo', `[[ "$1" == -n ]]
shift
if [[ "$1" == test ]]; then
  [[ "$*" == "test -s /etc/agent-host/coding-handoffs/physical-a-coding.join" ]]
  exit
fi
exec "$@"`);
      executable('agent-studio-setup', `[[ "$*" == "--join --unattended --join-token-file /etc/agent-host/coding-handoffs/physical-a-coding.join --runner-name physical-a --server-url $TEST_ORIGIN --agent-cli codex" ]]
case "$TEST_PHASE" in
  expired) echo "The unused coding handoff expired." >&2; exit 1 ;;
  interrupted) echo "Agent Host did not register." >&2; exit 1 ;;
  registered) echo "Agent Host registered as physical-a-coding." ;;
  *) exit 2 ;;
esac`);
      const run = (phase: string, command = invocation!) => spawnSync('bash', ['-c', command], {
        cwd: resolve('..'), encoding: 'utf8', windowsHide: true, timeout: 15_000,
        env: { ...process.env, PATH: `${bin}:${process.env.PATH}`, TEST_ORIGIN: origin, TEST_PHASE: phase },
      });

      const wrongHost = run('registered', invocation!.replace('runner@physical-a', 'runner@wrong'));
      expect(wrongHost.status).toBe(2);
      const expired = run('expired');
      expect(expired.status).toBe(2);
      expect(expired.stderr).toContain('handoff expired');
      const interrupted = run('interrupted');
      expect(interrupted.status).toBe(2);
      expect(interrupted.stderr).toContain('rerun the same command');

      await page.route('**/api/v1/studio/tasks', route => {
        expect(route.request().postDataJSON()).toMatchObject({
          projectId: 'SETUP', targetState: '2-ready', promptMarkdown: expect.stringContaining(invocation!),
        });
        return route.fulfill({ status: 201, json: { id: 'setup-task' } });
      });
      const queued = page.waitForResponse('**/api/v1/studio/tasks');
      await dialog.getByTestId('visible-cli-task-start').click();
      expect((await queued).status()).toBe(201);
      await page.goto('/?coding-handoff=2#/workspace/settings/remote-hosts');
      await page.getByTestId('remote-hosts-refresh').click();
      await expect(page.getByTestId('remote-hosts-refresh')).toBeEnabled();
      await expect(page.getByTestId('remote-host-role-row').filter({ hasText: 'physical-a-coding' })).toHaveCount(0);

      const completed = run('registered');
      expect(completed.status, completed.stderr).toBe(0);
      registered = true;
      await page.getByTestId('remote-hosts-refresh').click();
      const role = page.getByTestId('remote-host-role-row').filter({ hasText: 'physical-a-coding' });
      await expect(role).toHaveAttribute('data-status', 'online');
    });
  }

  test('refreshes the registry through the guided five-step setup including deploy key', async ({ page }) => {
    let providerInstalled = false;
    let registered = true;
    await page.unroute('**/api/v1/management/remote-hosts');
    await page.route('**/api/v1/management/remote-hosts/provider-auth', route => {
      providerInstalled = true;
      return route.fulfill({
        status: 200, contentType: 'application/json', body: JSON.stringify({
          provider: 'claude', environmentVariable: 'CLAUDE_CODE_OAUTH_TOKEN',
          host: 'runner@host.example.com', state: 'awaiting-probe',
          detail: 'Daemon environment verified.', requestedAt: new Date().toISOString(),
          restartedServices: ['agent-host.service'], processEnvironmentVerified: true,
        }),
      });
    });
    await page.route('**/api/v1/management/remote-hosts', route => {
      const now = new Date();
      return route.fulfill({
        status: 200, contentType: 'application/json', body: JSON.stringify(providerInstalled && registered ? [{
          runnerId: 'agent-runner-02', name: 'agent-runner-02', hostId: 'agent-runner-02',
          instanceId: 'coding', runnerVersion: '1.2.0', protocolVersion: 2, status: 'active',
          registeredAt: now.toISOString(), lastSeenAt: now.toISOString(),
          hostAdmission: { hostId: 'agent-runner-02', admissionState: 'open' },
          capabilities: [{
            key: 'provider-auth:claude', category: 'provider-auth', advertisedStatus: 'ready',
            healthState: 'healthy', reason: null, advertisedAt: now.toISOString(),
            freshUntil: new Date(now.getTime() + 120_000).toISOString(), isFresh: true,
            firstFailureAt: null, lastFailureAt: null, cooldownUntil: null, canaryClaimId: null,
            consecutiveFailures: 0, version: null, identity: 'claude', detail: 'Active session confirmed',
            affectedClaims: [], recoveryHistory: [],
          }], telemetry: null,
        }] : []),
      });
    });
    await page.goto('/#/workspace/settings/remote-hosts');
    await expect(page.getByTestId('remote-hosts-panel')).toBeVisible({ timeout: 5_000 });
    await page.getByTestId('remote-hosts-add').click();
    await expect(page.getByTestId('add-host-wizard')).toBeVisible();

    await page.getByTestId('add-host-connect-check').check();
    await page.getByTestId('add-host-next').click();
    await page.getByTestId('add-host-provision-check').check();
    await page.getByTestId('add-host-next').click();
    await expect(page.getByTestId('add-host-wizard')).toContainText('write-enabled repository deploy key');
    await page.getByTestId('add-host-deploy-key-check').check();
    await page.getByTestId('add-host-next').click();
    await page.getByTestId('add-host-provider-auth-secret').fill('fixture-playwright-provider-secret');
    await page.getByTestId('add-host-provider-auth-provision').click();
    await expect(page.getByTestId('add-host-provider-auth-status')).toHaveAttribute('data-state', 'ok');
    await page.getByTestId('add-host-codex-check').check();
    await setTheme(page, 'dark');
    await page.screenshot({ path: join(SHOT_DIR, 'remote-host-add-wizard-provider-auth-dark--mocked.png'), fullPage: false });
    await setTheme(page, 'light');
    await page.screenshot({ path: join(SHOT_DIR, 'remote-host-add-wizard-provider-auth-light--mocked.png'), fullPage: false });
    await setTheme(page, 'dark');
    await page.getByTestId('add-host-next').click();
    await page.screenshot({ path: join(SHOT_DIR, 'remote-host-add-wizard--mocked.png'), fullPage: false });
    registered = false;
    await page.getByTestId('add-host-smoke-check').check();
    await page.getByTestId('add-host-next').click();

    await expect(page.getByTestId('add-host-wizard')).toBeHidden();
    await expect(page.getByTestId('remote-hosts-refresh')).toBeEnabled();
    await expect(page.getByTestId('remote-host-primary-row').filter({ hasText: 'agent-runner-02' })).toHaveCount(0);
  });

  test('keeps an API-key renewal pending until both runner units prove a real request', async ({ page, devBackend }) => {
    void devBackend;
    let completed = false;
    await page.unroute('**/api/v1/management/remote-hosts');
    await page.route('**/api/v1/management/remote-hosts', route => {
      const now = new Date();
      return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify([{
        runnerId: 'agent-runner-02', name: 'agent-runner-02', hostId: 'agent-runner-02',
        instanceId: 'coding', runnerVersion: '1.2.0', protocolVersion: 3, status: 'active',
        registeredAt: now.toISOString(), lastSeenAt: now.toISOString(),
        hostAdmission: { hostId: 'agent-runner-02', admissionState: 'open',
          automaticDrainReason: null, automaticDrainAt: null,
          operatorDrainReason: null, operatorDrainAt: null },
        capabilities: [{ key: 'provider-auth:claude', category: 'provider-auth',
          advertisedStatus: 'ready', healthState: 'healthy', advertisedAt: now.toISOString(),
          freshUntil: new Date(now.getTime() + 120_000).toISOString(), isFresh: true,
          consecutiveFailures: 0, affectedClaims: [], recoveryHistory: [] }],
      }]) });
    });
    await page.route('**/api/v1/management/remote-hosts/provider-auth', route => {
      const request = route.request().postDataJSON() as { idempotencyKey?: string };
      expect(request.idempotencyKey).toMatch(/^renewal-/);
      return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({
        operationId: 'renewal-fixture', processEnvironmentVerified: true,
        detail: 'Installed; awaiting real requests from both units.',
      }) });
    });
    await page.route(/\/api\/v1\/management\/remote-hosts\/provider-auth-renewals\/renewal-fixture(?:\?|$)/, route =>
      route.fulfill({ status: 200, contentType: 'application/json',
        body: JSON.stringify({ step: completed ? 'complete' : 'installed' }) }));
    await page.goto('/#/workspace/settings/remote-hosts', { waitUntil: 'commit' });
    await expect(page.getByTestId('remote-hosts-panel')).toBeVisible({ timeout: 60_000 });
    await dismissDevErrorDialog(page);
    await page.getByTestId('remote-hosts-add').click();
    await page.getByTestId('add-host-connect-check').check();
    await page.getByTestId('add-host-next').click();
    await page.getByTestId('add-host-provision-check').check();
    await page.getByTestId('add-host-next').click();
    await page.getByTestId('add-host-deploy-key-check').check();
    await page.getByTestId('add-host-next').click();
    await page.getByTestId('add-host-provider-auth-kind').selectOption('ANTHROPIC_API_KEY');
    await page.getByTestId('add-host-provider-auth-secret').fill('fixture-api-key-renewal-value');
    await page.getByTestId('add-host-provider-auth-provision').click();
    const status = page.getByTestId('add-host-provider-auth-status');
    await expect(status).toHaveAttribute('data-state', 'waiting');
    await setTheme(page, 'dark');
    await page.screenshot({ path: join(SHOT_DIR, 'api-key-renewal-pending-dark--mocked.png') });
    completed = true;
    await expect(status).toHaveAttribute('data-state', 'ok', { timeout: 30_000 });
    await setTheme(page, 'light');
    await page.screenshot({ path: join(SHOT_DIR, 'api-key-renewal-verified-light--mocked.png') });
  });

  test('renders on the light theme too (R5)', async ({ page }) => {
    await page.goto('/#/workspace/settings/remote-hosts');
    await page.waitForLoadState('domcontentloaded');
    await setTheme(page, 'light');
    await expect(page.getByTestId('remote-hosts-panel')).toBeVisible({ timeout: 5_000 });
    await expect(page.getByTestId('remote-host-card').first()).toBeVisible();
    await page.getByTestId('remote-host-primary-row').filter({ hasText: 'agent-runner-01' }).first().click();
    await page.getByTestId('remote-host-card').filter({ hasText: 'agent-runner-01' }).scrollIntoViewIfNeeded();
    await page.screenshot({ path: join(SHOT_DIR, 'remote-hosts-section-light--mocked.png'), fullPage: false });

    await page.getByTestId('remote-host-primary-row').filter({ hasText: 'agent-runner-01' }).first().click();
    const remote = page.getByTestId('remote-host-card').filter({ hasText: 'agent-runner-01' });
    await expandHost(remote);
    await remote.getByTestId('remote-host-action-setup').click();
    await expect(page.getByTestId('runner-setup-dialog')).toBeVisible();
    await page.screenshot({ path: join(SHOT_DIR, 'remote-host-runner-setup-light--mocked.png'), fullPage: false });
  });

  test('shows daily provider refusals in both themes', async ({ page }) => {
    await page.goto('/#/workspace/settings/remote-hosts');
    await page.getByTestId('environment-history-toggle').click();
    const summary = page.getByTestId('provider-refusal-summary');
    await expect(summary).toContainText('gpt-6-astra');
    await expect(summary).toContainText('unsupported_parameter access_programs.cyber');
    mkdirSync(SHOT_DIR, { recursive: true });
    for (const theme of ['dark', 'light'] as const) {
      await setTheme(page, theme);
      await summary.screenshot({
        path: join(SHOT_DIR, `provider-request-refusals-${theme}--mocked.png`),
      });
    }
  });

  test('never renders stale CPU as live and captures dark-theme evidence', async ({ page }) => {
    await page.unroute('**/api/clients');
    await page.route('**/api/clients', route => route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify([{
      id: 'agent-runner-01', displayName: 'agent-runner-01', kind: 'service', registeredAt: '2026-07-09T09:00:00Z',
      lastSeenAt: '2026-07-09T09:00:00Z', runnerGitStatus: 'ready', runnerGitCheckedAt: '2026-07-09T09:00:00Z',
      runnerDaemonState: 'running', runnerActiveSlots: 2, runnerAvailableSlots: 0,
    }]) }));
    await page.goto('/#/workspace/settings/remote-hosts');
    await setTheme(page, 'dark');
    await page.getByTestId('remote-host-primary-row').filter({ hasText: 'agent-runner-01' }).first().click();
    const remote = page.getByTestId('remote-host-card').filter({ hasText: 'agent-runner-01' });
    await expandHost(remote);
    await expect(remote.getByTestId('remote-host-stale')).toContainText('last slot sample is marked stale');
    await expect(remote.getByTestId('remote-host-vitals')).toHaveCount(0);
    await expect(remote).not.toContainText('54%');
    await page.screenshot({ path: join(SHOT_DIR, 'remote-hosts-stale-dark.png'), fullPage: false });
  });

  test('shows a down supervised link, raises one notification, and reconnects it', async ({ page }) => {
    const lastHeartbeatAt = '2026-09-06T08:00:00Z';
    let reconnectCalls = 0;
    const downLink = {
      runnerId: 'agent-runner-01', kind: 'ssh-reverse', state: 'reconnecting',
      since: '2026-09-06T08:03:00Z', lastHeartbeatAt,
      lastProbe: { at: '2026-09-06T08:04:00Z', kind: 'late-heartbeat', succeeded: false, exitCode: 255, detail: 'ssh route probe exited with code 255.' },
      lastError: 'ssh route probe exited with code 255.', attempt: 7,
      nextRetryAt: '2026-09-06T08:05:00Z', childPid: null,
      notificationRaisedAt: '2026-09-06T08:08:00Z',
    };
    await page.unroute('**/api/v1/management/links');
    await page.route('**/api/v1/management/links', route => route.fulfill({
      status: 200, contentType: 'application/json', body: JSON.stringify([downLink]),
    }));
    await page.route('**/api/v1/management/links/agent-runner-01/reconnect', route => {
      reconnectCalls++;
      return route.fulfill({
        status: 200, contentType: 'application/json', body: JSON.stringify({
          ...downLink, state: 'reconnecting', since: '2026-09-06T08:09:00Z', attempt: 8,
        }),
      });
    });

    await page.goto('/#/workspace/settings/remote-hosts');
    const attention = page.getByTestId('environment-attention');
    await expect(attention).toBeVisible();
    await page.getByTestId('remote-host-detail-toggle-connection').click();
    const linkStatus = page.getByTestId('remote-host-link-state-detail').getByTestId('status-indicator');
    await expect(linkStatus).toHaveAttribute('data-tone', 'warning');
    await expect(linkStatus).toHaveAttribute('data-icon', 'warn');
    await expect(linkStatus).toContainText('reconnecting');
    await attention.getByRole('button').first().click();
    await expect(attention).toContainText('ssh route probe exited with code 255');
    await setTheme(page, 'light');
    await page.screenshot({ path: join(SHOT_DIR, 'remote-host-link-down-notification-light--mocked.png'), fullPage: false });
    await setTheme(page, 'dark');
    await page.screenshot({ path: join(SHOT_DIR, 'remote-host-link-down-notification-dark--mocked.png'), fullPage: false });

    await page.getByTestId('remote-host-link-reconnect').click();
    await expect.poll(() => reconnectCalls).toBe(1);
    await expect(page.getByTestId('environment-attention')).toBeVisible();
  });

  test('dims a stale active-slot sample while a fresh heartbeat remains online', async ({ page }) => {
    const now = new Date();
    const staleSample = new Date(now.getTime() - 10 * 60_000).toISOString();
    await page.unroute('**/api/clients');
    await page.unroute('**/api/clients/*/telemetry?window=*');
    await page.route('**/api/clients', route => route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify([{
        id: 'agent-runner-01',
        displayName: 'agent-runner-01',
        kind: 'service',
        registeredAt: now.toISOString(),
        lastSeenAt: now.toISOString(),
        runnerGitStatus: 'ready',
        runnerDaemonState: 'running',
        runnerActiveSlots: 3,
        runnerAvailableSlots: 0,
      }]),
    }));
    await page.route('**/api/clients/agent-runner-01/telemetry?window=*', route => route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify({
        clientId: 'agent-runner-01',
        window: '14d',
        findings: [],
        points: [{
          timestamp: staleSample,
          cpuPercent: 53,
          load1: 4.2,
          load5: 4,
          load15: 3.8,
          memoryUsedBytes: 34_000_000_000,
          memoryTotalBytes: 64_000_000_000,
          swapInBytesPerSecond: 0,
          swapOutBytesPerSecond: 0,
          cpuStealPercent: 0,
          ioWaitPercent: 1,
          cpuCores: 12,
          activeSlots: 3,
        }],
      }),
    }));

    await page.goto('/#/workspace/settings/remote-hosts');
    await page.getByTestId('remote-host-primary-row').filter({ hasText: 'agent-runner-01' }).first().click();
    const remote = page.getByTestId('remote-host-card').filter({ hasText: 'agent-runner-01' });
    await expandHost(remote);
    const runPool = remote.getByTestId('remote-host-run-pool');
    await expect(remote.getByTestId('remote-host-status')).toContainText('Online');
    await expect(runPool).toContainText('3 active · stale');
    await expect(runPool).toHaveClass(/workload--stale/);
    await expect(remote.getByTestId('remote-host-slots-context')).toHaveClass(/telemetry__context--stale/);
    await setTheme(page, 'dark');
    await remote.scrollIntoViewIfNeeded();
    await page.screenshot({ path: join(SHOT_DIR, 'remote-host-slots-stale-dark--mocked.png'), fullPage: false });
    await setTheme(page, 'light');
    await page.screenshot({ path: join(SHOT_DIR, 'remote-host-slots-stale-light--mocked.png'), fullPage: false });
  });

  test('retired and active list rows keep equal height and calm retired tint', async ({ page }) => {
    await stubGroupedHostApis(page);
    await page.goto('/#/workspace/settings/execution-hosts');
    await page.getByTestId('remote-hosts-retired-filter').click();
    await expect(page.getByTestId('remote-host-role-row').filter({ hasText: 'e2e-retired-' })).toHaveCount(4);
    const geometry = await page.getByTestId('remote-hosts-table').locator('[data-host-row]').evaluateAll(rows => rows.map(row => ({
      height: row.getBoundingClientRect().height, status: row.getAttribute('data-status'),
      background: getComputedStyle(row).backgroundColor,
    })));
    expect(new Set(geometry.map(row => row.height)).size).toBe(1);
    expect(geometry[0]?.height).toBeGreaterThanOrEqual(34);
    expect(geometry.find(row => row.status === 'retired')?.background)
      .not.toBe(geometry.find(row => row.status === 'online')?.background);
  });

  test('capability admission renders one column of hairline rows, not tiles (ADM-01/ADM-03)', async ({ page, devBackend: _devBackend }) => {
    void _devBackend;
    await stubGroupedHostApis(page);
    await page.goto('/#/workspace/settings/execution-hosts');
    await page.getByTestId('remote-host-primary-row').filter({ hasText: 'agent-runner-01' }).first().click();
    const machine = page.getByTestId('remote-host-card').filter({ hasText: 'agent-runner-01' }).first();
    await expandHost(machine);

    const columns = await machine.getByTestId('remote-host-capability-health').locator('.health__list')
      .evaluate(el => getComputedStyle(el).gridTemplateColumns.trim().split(/\s+/).length);
    expect(columns).toBe(1);

    const connectionSection = machine.getByTestId('remote-host-detail-section-connection');
    await connectionSection.scrollIntoViewIfNeeded();
    await setTheme(page, 'dark');
    await page.screenshot({ path: join(SHOT_DIR, 'expanded-detail-flat-dark--mocked.png'), fullPage: false });
    await setTheme(page, 'light');
    await page.screenshot({ path: join(SHOT_DIR, 'expanded-detail-flat-light--mocked.png'), fullPage: false });
  });

  test('deletes one retired runner from its role-row menu; the row disappears without a reload', async ({ page, devBackend: _devBackend }) => {
    void _devBackend;
    await stubGroupedHostApis(page);
    await page.goto('/#/workspace/settings/execution-hosts');
    await page.getByTestId('remote-hosts-retired-filter').click();

    let deleteCalled = false;
    await page.route('**/api/clients/e2e-retired-1/permanent', route => {
      deleteCalled = true;
      return route.fulfill({ status: 204 });
    });
    // A reload would re-list every host; fail loudly if the row removal relies on it.
    await page.route('**/api/clients', route => route.abort(), { times: 1 });

    const row = page.getByTestId('remote-host-role-row').filter({ hasText: 'e2e-retired-1' });
    await row.click();
    await page.getByTestId('remote-host-action-delete').click();

    await expect(page.getByTestId('remote-host-confirm')).toBeVisible();
    await expect(page.getByTestId('remote-host-confirm')).toContainText('e2e-retired-1');
    await page.getByTestId('remote-host-confirm-submit').click();

    await expect(page.getByTestId('remote-host-role-row').filter({ hasText: 'e2e-retired-1' })).toHaveCount(0);
    await expect(page.getByTestId('remote-hosts-retired-filter')).toContainText('3');
    expect(deleteCalled).toBe(true);
  });

  test('purges retired hosts by prefix from the toolbar dry-run dialog', async ({ page, devBackend: _devBackend }) => {
    void _devBackend;
    await stubGroupedHostApis(page);
    await page.goto('/#/workspace/settings/execution-hosts');

    await page.route('**/api/clients/retired/purge', async route => {
      const body = route.request().postDataJSON() as { prefix: string; dryRun: boolean };
      const candidates = [1, 2, 3, 4].map(n => ({
        id: `e2e-retired-${n}`,
        displayName: `e2e-retired-${n}`,
        eligible: true,
        refusalReason: null,
        deleted: !body.dryRun,
      }));
      await route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify({
          dryRun: body.dryRun,
          candidates,
          deletedCount: body.dryRun ? 0 : candidates.length,
        }),
      });
    });

    await page.getByTestId('remote-hosts-purge-retired').click();
    await expect(page.getByTestId('purge-retired-dialog')).toBeVisible();
    await expect(page.getByTestId('purge-retired-prefix')).toHaveValue('e2e-');
    await setTheme(page, 'light');
    await page.screenshot({ path: join(SHOT_DIR, 'purge-retired-dialog-light--mocked.png') });
    await setTheme(page, 'dark');
    await page.screenshot({ path: join(SHOT_DIR, 'purge-retired-dialog-dark--mocked.png') });

    await page.getByTestId('purge-retired-preview').click();
    await expect(page.getByTestId('purge-retired-list').locator('li')).toHaveCount(4);

    await page.getByTestId('purge-retired-confirm').click();
    await expect(page.getByTestId('purge-retired-report')).toContainText('4');
    await page.getByTestId('purge-retired-close').click();

    // Every retired host was purged: the header's retired-filter toggle disappears.
    await expect(page.getByTestId('remote-hosts-retired-filter')).toHaveCount(0);
  });

  test('deep-link opens the Execution Hosts section directly', async ({ page }) => {
    await page.goto('/#/workspace/settings/execution-hosts');
    await page.waitForLoadState('domcontentloaded');
    await expect(settingsHome(page)).toBeVisible({ timeout: 5_000 });
    await expect(page.getByTestId('workspace-settings-rail-remote-hosts')).toHaveAttribute('aria-current', 'page');
    await expect(page.getByTestId('remote-hosts-panel')).toBeVisible();
    await expect(page.getByTestId('remote-hosts-panel').getByRole('heading', { level: 2 }))
      .toHaveText('Environment');
  });

  test('hosts come before the cards graded by another build, which stay folded (AGT-5680)', async ({ page }) => {
    await stubThreeHostsAndGradedCards(page);
    await page.goto('/#/workspace/settings/remote-hosts');
    await page.reload();
    const panel = page.getByTestId('remote-hosts-panel');
    const grades = panel.getByTestId('off-stable-grades');
    const rows = panel.getByTestId('remote-host-primary-row');
    // The three runners and the API host of the measured file systems.
    await expect(rows).toHaveCount(4);
    await expect(grades).toContainText(String(GRADED_CARDS));
    for (const [width, height] of [[1400, 900], [390, 844]]) {
      await page.setViewportSize({ width, height });
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await page.screenshot({ path: join(SHOT_DIR, `hosts-${EVIDENCE_PHASE}-${width}-${theme}.png`), animations: 'disabled' });
      }
      for (let index = 0; index < 4; index++) await expect(rows.nth(index)).toBeInViewport({ ratio: 1 });
      const lastHost = (await rows.last().boundingBox())!;
      expect((await grades.boundingBox())!.y, `${width} wide`).toBeGreaterThan(lastHost.y);
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `page ${width} wide`).toBe(true);
    }
    const cards = grades.getByTestId('off-stable-grade-row');
    await expect(cards).toHaveCount(0);

    await grades.getByTestId('off-stable-grades-toggle').click();
    await expect(cards).toHaveCount(20);
    await expect(cards.first()).toHaveAttribute('data-task-key', 'AGT-5600');
    await expect(grades.getByTestId('off-stable-grade-lane').filter({ hasText: 'Accepted' })).toHaveCount(0);
    await expect(grades.getByTestId('off-stable-grades-settled')).toContainText(String(GRADED_CARDS - OPEN_GRADED_CARDS));
    for (const [width, height] of [[1400, 900], [390, 844]]) {
      await page.setViewportSize({ width, height });
      await grades.evaluate(element => element.scrollIntoView({ block: 'start' }));
      expect(await grades.evaluate(element => element.scrollWidth <= element.clientWidth), `${width} wide`).toBe(true);
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await page.screenshot({ path: join(SHOT_DIR, `graded-cards-open-${EVIDENCE_PHASE}-${width}-${theme}.png`), animations: 'disabled' });
      }
    }
    const more = grades.getByTestId('off-stable-grades-more');
    await more.click();
    await expect(cards).toHaveCount(40);
    await expect(more).toHaveText('Show 3 more');
    await more.click();
    await expect(cards).toHaveCount(OPEN_GRADED_CARDS);
    await expect(more).toHaveCount(0);
    await grades.getByTestId('off-stable-grades-toggle').click();
    await grades.getByTestId('off-stable-grades-toggle').click();
    await expect(cards).toHaveCount(20);
    await more.click();
    await expect(cards).toHaveCount(40);
    const refreshed = page.waitForResponse('**/host-releases/off-stable-grades');
    await panel.getByTestId('remote-hosts-refresh').click();
    await refreshed;
    await expect(cards).toHaveCount(20);
  });

  test('a link opens one host at its credentials, also on a narrow screen (AGT-5680)', async ({ page }) => {
    // The clients answer first; the host ids and the Codex sign-ins follow with the capabilities.
    await stubThreeHostsAndGradedCards(page, 1_500);
    const panel = page.getByTestId('remote-hosts-panel');
    const card = panel.getByTestId('remote-host-card');
    const section = card.getByTestId('remote-host-detail-section-credentials');
    const credentialsToggle = section.getByTestId('remote-host-detail-toggle-credentials');
    const add = section.getByRole('button', { name: 'Add Codex sign-in' });
    const settings = '/#/workspace/settings/remote-hosts';
    const link = (id: string) => `${settings}?host=${id}&section=credentials`;
    for (const [width, height] of [[1400, 900], [390, 844]]) {
      await page.setViewportSize({ width, height });
      // Boot directly on the host link, then change only the hash on the mounted panel.
      await page.goto(link('kori-1'));
      await page.reload();
      for (const navigation of ['fresh', 'in-page']) {
        if (navigation === 'in-page') {
          await page.goto(`${settings}?host=agent-runner-01&link=tunnel`);
          await expect(card).toHaveAttribute('data-host', 'agent-runner-01');
          await expect(card.getByTestId('remote-host-detail-toggle-connection')).toBeInViewport();
          await page.goto(link('kori-coding-runner'));
        }
        await expect(card.getByTestId('remote-host-detail-row')).toContainText('kori-1');
        await expect(credentialsToggle).toHaveAttribute('aria-expanded', 'true');
        await expect(add).toBeInViewport({ ratio: 1 });
        await expect(credentialsToggle).toBeInViewport({ ratio: 1 });
        await expect(credentialsToggle).toContainText('Codex: 1 of 1 signed in');
        await expect(section.getByTestId('host-credentials-empty')).toHaveCount(0);
        if (navigation === 'fresh') {
          for (const theme of ['light', 'dark'] as const) {
            await setTheme(page, theme);
            await page.screenshot({ path: join(SHOT_DIR, `credentials-link-${EVIDENCE_PHASE}-${width}-${theme}.png`), animations: 'disabled' });
          }
        }
      }
      await expect(panel.getByTestId('remote-hosts-table')).toBeVisible({ visible: width === 1400 });
    }

    // A second link on the open page moves on to the next host, which reports no Codex sign-in entry.
    await page.goto('/#/workspace/settings/environment?host=agent-runner-02&section=credentials');
    await expect(card.getByTestId('remote-host-detail-row')).toContainText('agent-runner-02');
    await expect(section.getByTestId('host-codex-sign-ins-missing')).toBeInViewport({ ratio: 1 });
    await expect(section.getByRole('button', { name: 'Add Codex sign-in' })).toHaveCount(0);
    for (const [width, height] of [[390, 844], [1400, 900]]) {
      await page.setViewportSize({ width, height });
      await section.evaluate(element => element.scrollIntoView({ block: 'start' }));
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await page.screenshot({ path: join(SHOT_DIR, `no-codex-sign-in-${width}-${theme}.png`), animations: 'disabled' });
      }
    }

    for (const [width, height] of [[1400, 900], [390, 844]]) {
      await page.setViewportSize({ width, height });
      for (const [query, name] of [['view=telemetry', 'load'], ['link=tunnel', 'connection'],
        [`capability=${encodeURIComponent('executor:coding')}`, 'capabilities']]) {
        await page.goto(`/#/workspace/settings/environment?host=agent-runner-01&${query}`);
        const toggle = card.getByTestId(`remote-host-detail-toggle-${name}`);
        await expect(toggle, `${query} at ${width}`).toHaveAttribute('aria-expanded', 'true');
        await expect(toggle, `${query} at ${width}`).toBeInViewport();
      }
    }
  });
});
