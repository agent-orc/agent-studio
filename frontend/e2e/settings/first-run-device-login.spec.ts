import { mkdirSync } from 'node:fs';
import { join, resolve } from 'node:path';
import type { Page, Route } from '@playwright/test';
import { test, expect } from '../fixtures/dev-backend';
import { setTheme } from '../helpers/theme';

test.describe.configure({ timeout: 150_000 });

const shots = resolve(process.env.JOB_RESULTS_DIR ?? '../results', 'first-run-device-login');
const json = (body: unknown) => (route: Route) => route.fulfill({
  status: 200, contentType: 'application/json', body: JSON.stringify(body),
});

/** The networked Owner, installation and one host whose Claude probe reports signed out. */
async function mockSignedOutClaudeHost(page: Page): Promise<void> {
  const now = new Date().toISOString();
  const owner = {
    profile: 'networked', bootstrapRequired: false, authenticated: true,
    user: { id: 'owner', username: 'owner', displayName: 'Owner', role: 'owner',
      projects: [], disabled: false, mustChangePassword: false },
  };
  await page.route('**/api/auth/status', json(owner));
  await page.route('**/api/v1/studio/auth/status', json(owner));
  // The Owner's session list answers 401 from the isolated backend, which would end the mocked session.
  await page.route('**/api/auth/sessions', json([]));
  await page.route('**/api/clients', json([]));
  await page.route('**/api/auth/iam/operator-agents', json([]));
  await page.route('**/api/v1/installation', json({ installationId: 'install-a', ownerBootstrapped: true }));
  await page.route('**/api/v1/projects', json([]));
  await page.route('**/api/v1/management/links', json([]));
  // A live studio socket keeps the offline guard from refusing the cancel POST on leave.
  await page.route('**/hubs/v1/studio/negotiate**', json({
    negotiateVersion: 1, connectionId: 'first-run', connectionToken: 'first-run',
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }],
  }));
  await page.routeWebSocket('**/hubs/v1/studio**', socket => {
    socket.onMessage(message => {
      if (typeof message === 'string' && message.includes('"protocol"')) socket.send('{}\u001e');
    });
  });
  await page.route('**/api/v1/management/remote-hosts', json([{
    runnerId: 'coding-a', name: 'Coding host A', hostId: 'host-a', instanceId: 'i-1',
    runnerVersion: '0.9.5', protocolVersion: 1, status: 'active', registeredAt: now, lastSeenAt: now,
    hostAdmission: {}, capabilities: [{
      key: 'provider-auth:claude', category: 'provider-auth', advertisedStatus: 'unavailable',
      healthState: 'unhealthy', advertisedAt: now, freshUntil: now, isFresh: true,
      consecutiveFailures: 2, signal: 'signed-out', detail: 'Claude is signed out.',
    }],
  }]));
}

test('coding join requires owner step-up before requesting a token', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await mockSignedOutClaudeHost(page);
  let verified = false;
  let issues = 0;
  await page.route('**/api/v1/studio/auth/step-up', route => {
    verified = route.request().postDataJSON().code === '654321';
    return route.fulfill({ status: verified ? 200 : 401,
      json: verified ? { verified } : { code: 'invalid-second-factor' } });
  });
  await page.route('**/api/v1/management/host-join-tokens', route => {
    expect(verified).toBe(true);
    verified = false;
    issues++;
    expect(route.request().postDataJSON()).toEqual({
      serverUrl: 'https://tasks.example.test', runnerName: 'coding-b', role: 'coding',
    });
    return route.fulfill({ status: 201, json: {
      joinToken: 'mock-join-receipt', runnerId: 'coding-b', expiresAt: '2026-11-28T12:15:00Z',
    } });
  });
  await page.goto('/#/workspace/settings/first-run', { waitUntil: 'domcontentloaded' });
  const form = page.getByTestId('first-run-join-host');
  const issue = form.getByTestId('first-run-generate-join');
  const factor = form.getByTestId('first-run-join-factor');
  await form.getByTestId('first-run-join-url').fill('https://tasks.example.test');
  await form.getByTestId('first-run-join-name').fill('coding-b');
  await expect(issue).toBeDisabled();
  await expect(form.getByTestId('first-run-join-passkey')).toBeEnabled();
  mkdirSync(shots, { recursive: true });
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await form.screenshot({ path: join(shots, `coding-join-${theme}.png`) });
  }
  await factor.fill('123456');
  await issue.click();
  await expect(form.getByRole('alert')).toHaveText(/Owner verification failed/);
  expect(issues).toBe(0);
  await expect(factor).toHaveValue('');
  await factor.fill('654321');
  await issue.click();
  await expect(form.getByTestId('first-run-download-join')).toBeVisible();
  await expect(form.getByTestId('first-run-join-command')).toContainText('--runner-name coding-b --role coding');
  expect(issues).toBe(1);
  await form.getByTestId('first-run-join-role').selectOption('review');
  await expect(factor).toHaveCount(0);
  await expect(form.getByTestId('first-run-download-join')).toHaveCount(0);
});

// AGT-3225: the first-run checklist starts provider sign-in through the same Task Server
// device-login API as the Access and Execution Hosts actions.
test('networked first-run provider sign-in uses the shared device-login API', async ({ page }) => {
  mkdirSync(shots, { recursive: true });
  await page.setViewportSize({ width: 1440, height: 900 });
  await mockSignedOutClaudeHost(page);
  const started: unknown[] = [];
  await page.route('**/api/v1/management/device-logins', route => {
    started.push(route.request().postDataJSON());
    return json({
      handle: 'dlogin_first_run', state: 'queued', sessionKey: 'browser-session',
      verificationUrl: null, userCode: null, expiresAt: new Date(Date.now() + 900_000).toISOString(),
    })(route);
  });
  const sessionKeys: (string | undefined)[] = [];
  await page.route('**/api/v1/management/device-logins/*', route => {
    sessionKeys.push(route.request().headers()['x-device-login-session']);
    return json({
      handle: 'dlogin_first_run', state: 'running', detail: null, sessionKey: null,
      verificationUrl: 'https://claude.ai/oauth/authorize', userCode: null,
      expiresAt: new Date(Date.now() + 900_000).toISOString(),
    })(route);
  });
  const cancelKeys: (string | undefined)[] = [];
  await page.route('**/api/v1/management/device-logins/*/cancel', route => {
    cancelKeys.push(route.request().headers()['x-device-login-session']);
    return route.fulfill({ status: 200 });
  });
  let legacyCalls = 0;
  await page.route('**/api/v1/management/runner-device-logins**', route => {
    legacyCalls += 1;
    return route.fulfill({ status: 404 });
  });

  await page.goto('/#/workspace/settings/first-run', { waitUntil: 'domcontentloaded' });
  const row = page.getByTestId('first-run-provider-coding-a:claude');
  await expect(row).toBeVisible({ timeout: 60_000 });
  await row.getByRole('button', { name: 'Sign in' }).click();
  await expect(page.getByTestId('first-run-device-url')).toHaveAttribute('href', 'https://claude.ai/oauth/authorize');
  await expect(page.getByTestId('first-run-device-login')).toContainText('Claude on Coding host A: running');
  expect(started).toEqual([{ hostId: 'host-a', provider: 'claude', targetRunnerId: 'coding-a' }]);
  expect(sessionKeys[0]).toBe('browser-session');
  await expect.poll(() => sessionKeys.length).toBeGreaterThanOrEqual(2);
  expect(sessionKeys[1]).toBe('browser-session');
  expect(legacyCalls).toBe(0);
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.getByTestId('first-run-providers').screenshot({ path: join(shots, `first-run-device-login-${theme}--mocked.png`) });
  }
  // Leaving the checklist cancels the running session with its key (AGT-3225 follow-up).
  await page.getByRole('complementary', { name: 'Settings sections' }).getByRole('button', { name: 'Overview' }).click();
  await expect(page.getByTestId('first-run-device-login')).toHaveCount(0);
  await expect.poll(() => cancelKeys).toEqual(['browser-session']);
});

// AGT-3243: headless `claude setup-token` waits for the authorization code of its callback page.
// The Owner pastes it into the checklist; a wrong code ends the session with a clear message.
test('networked first-run Claude sign-in takes the authorization code back once', async ({ page }) => {
  mkdirSync(shots, { recursive: true });
  await page.setViewportSize({ width: 1440, height: 900 });
  await mockSignedOutClaudeHost(page);
  const signInUrl = 'https://claude.com/cai/oauth/authorize?code=true&client_id=studio&response_type=code&state=s1';
  const expiresAt = new Date(Date.now() + 900_000).toISOString();
  const rightCode = `code-${Date.now()}#state-${Date.now()}`;
  let attempt = 0;
  let phase: 'awaiting' | 'submitted' | 'failed' | 'completed' = 'awaiting';
  const submissions: { key: string | undefined; body: unknown; handle: string }[] = [];
  await page.route('**/api/v1/management/device-logins', route => {
    attempt += 1;
    phase = 'awaiting';
    return json({ handle: `dlogin_claude_${attempt}`, state: 'queued', sessionKey: `browser-session-${attempt}`,
      verificationUrl: null, userCode: null, expiresAt })(route);
  });
  await page.route('**/api/v1/management/device-logins/*', route => {
    const handle = `dlogin_claude_${attempt}`;
    // The host reports the outcome on the poll after it wrote the code to the CLI.
    if (phase === 'submitted') phase = submissions.at(-1)?.body === JSON.stringify({ code: rightCode })
      ? 'completed' : 'failed';
    if (phase === 'awaiting') return json({ handle, state: 'running', detail: null, sessionKey: null,
      verificationUrl: signInUrl, userCode: null, expiresAt, codeState: 'awaiting' })(route);
    return json({ handle, state: phase, sessionKey: null, verificationUrl: null, userCode: null, expiresAt,
      codeState: null, detail: phase === 'failed' ? 'Claude did not accept the authorization code.'
        : 'Claude login and a real provider request succeeded.' })(route);
  });
  await page.route('**/api/v1/management/device-logins/*/code', route => {
    submissions.push({ key: route.request().headers()['x-device-login-session'],
      body: route.request().postData(), handle: new URL(route.request().url()).pathname.split('/').at(-2)! });
    phase = 'submitted';
    return route.fulfill({ status: 200 });
  });
  await page.route('**/api/v1/management/device-logins/*/cancel', route => route.fulfill({ status: 200 }));

  await page.goto('/#/workspace/settings/first-run', { waitUntil: 'domcontentloaded' });
  const row = page.getByTestId('first-run-provider-coding-a:claude');
  const login = page.getByTestId('first-run-device-login');
  const code = page.getByTestId('device-login-auth-code');
  const send = page.getByTestId('device-login-auth-code-submit');
  await expect(row).toBeVisible({ timeout: 60_000 });

  await row.getByRole('button', { name: 'Sign in' }).click();
  await expect(page.getByTestId('first-run-device-url')).toHaveAttribute('href', signInUrl);
  await expect(code).toBeVisible();
  await expect(send).toBeDisabled();
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.getByTestId('first-run-providers').screenshot({ path: join(shots, `first-run-claude-code-awaiting-${theme}--mocked.png`) });
  }
  await code.fill('wrong-code#state');
  await send.click();
  await expect(login).toContainText('Claude did not accept the authorization code. Start it again on this host.');
  await expect(code).toHaveCount(0);
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.getByTestId('first-run-providers').screenshot({ path: join(shots, `first-run-claude-code-rejected-${theme}--mocked.png`) });
  }

  await row.getByRole('button', { name: 'Sign in' }).click();
  await expect(code).toBeVisible();
  await expect(code).toHaveValue('');
  await code.fill(rightCode);
  await code.press('Enter');
  await expect(login).toContainText('Claude on Coding host A: completed');
  await expect(code).toHaveCount(0);
  expect(submissions).toEqual([
    { key: 'browser-session-1', body: JSON.stringify({ code: 'wrong-code#state' }), handle: 'dlogin_claude_1' },
    { key: 'browser-session-2', body: JSON.stringify({ code: rightCode }), handle: 'dlogin_claude_2' },
  ]);
});

test('sample checks registered origin access on the coding and review runners', async ({ page }) => {
  await mockSignedOutClaudeHost(page);
  const now = new Date().toISOString();
  const receipt = (runnerId: string, verdict: string) => ({
    runnerId, verdict, admitted: verdict.startsWith('admitted'), detail: null, observedAt: now,
  });
  const registration = { projectId: 'demo', repositoryUrl: 'https://github.com/example/demo.git',
    integrationRef: 'main', releaseRef: null, deliveryPolicy: 'reviewed-publication' };
  let review = receipt('review', 'admitted-read');
  await page.route('**/api/v1/projects', json([{ projectId: 'demo', workspaceId: 'ws', name: 'Demo', taskKeyPrefix: 'DM' }]));
  await page.route('**/api/v1/projects/demo/repository', route => json({ registration, reviewProviders: [],
    codingPlacement: { pinnedRunnerId: 'coding' },
    probes: [receipt('coding', 'admitted'), review] })(route));
  const capability = (key: string, working = true) => ({ key, category: key.split(':')[0],
    advertisedStatus: working ? 'ready' : 'unavailable', healthState: working ? 'healthy' : 'unhealthy',
    advertisedAt: now, freshUntil: new Date(Date.now() + 300_000).toISOString(), isFresh: true });
  const freshUntil = new Date(Date.now() + 300_000).toISOString();
  let codexExecutionReady = false;
  let authorizationVeto = false;
  const vetoReason = "Provider authorization for 'codex' is blocked on this host.";
  const executionReason = "Required capability 'cli-execution:codex' is not ready on runner 'coding'.";
  await page.route('**/api/v1/management/remote-hosts', route => json(['coding', 'review'].map(role => ({
    runnerId: role, name: role, hostId: 'box', instanceId: role, status: 'active', lastSeenAt: new Date().toISOString(),
    hostAdmission: { admissionState: 'open' },
    providerAuthorizationVetoes: authorizationVeto ? ['codex'] : [],
    pinnedCodingProviders: role === 'coding' ? [{
      provider: 'codex',
      readyUntil: codexExecutionReady && !authorizationVeto ? freshUntil : null,
      refusal: !codexExecutionReady ? executionReason : authorizationVeto ? vetoReason : null,
    }] : [],
    capabilities: [capability('executor:' + role),
      capability('provider-auth:claude', false), ...(role === 'coding'
        ? [capability('provider-auth:codex'), capability('cli-execution:claude'),
          ...(codexExecutionReady ? [capability('cli-execution:codex')] : [])]
        : [])],
  })))(route));
  await page.goto('/#/workspace/settings/first-run', { waitUntil: 'domcontentloaded' });
  const confirm = page.getByTestId('first-run-demo-confirm');
  await expect(confirm).toBeVisible({ timeout: 60_000 });
  await confirm.check();
  const create = page.getByTestId('first-run-create-proof');
  const providers = page.getByTestId('first-run-providers');
  const refresh = page.getByTestId('first-run-refresh');
  await expect(providers).toContainText('cli-execution:codex');
  await expect(create).toBeDisabled();
  mkdirSync(shots, { recursive: true });
  await providers.screenshot({ path: join(shots, 'sample-coding-cli-missing.png') });
  const proof = page.getByTestId('first-run-proof');
  const capture = async (state: string) => {
    const previousViewport = page.viewportSize();
    for (const [viewport, width, height] of [['desktop', 1440, 900], ['phone', 390, 844]] as const) {
      await page.setViewportSize({ width, height });
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await providers.screenshot({ path: join(shots, `sample-${state}-providers-${viewport}-${theme}.png`) });
        await proof.screenshot({ path: join(shots, `sample-${state}-create-${viewport}-${theme}.png`) });
      }
    }
    if (previousViewport) await page.setViewportSize(previousViewport);
  };
  codexExecutionReady = true;
  authorizationVeto = true;
  await refresh.click({ timeout: 45_000 });
  await expect(providers).toContainText(vetoReason);
  await expect(providers.getByTestId('first-run-provider-state').filter({ hasText: 'ok' })).toBeVisible();
  await expect(create).toBeDisabled();
  await providers.screenshot({ path: join(shots, 'sample-provider-authorization-blocked.png') });
  await capture('authorization-blocked');

  authorizationVeto = false;
  await refresh.click({ timeout: 45_000 });
  await expect(create).toBeEnabled({ timeout: 45_000 });
  await expect(providers).toContainText('Codex for coding');
  await providers.screenshot({ path: join(shots, 'sample-provider-ready.png') });
  await capture('ready');
  review = receipt('review', 'origin-mismatch');
  await page.getByTestId('first-run-refresh-git').click({ timeout: 45_000 });
  await expect(create).toBeDisabled();
  await expect(page.getByTestId('first-run-git')).toContainText('Review (review): The observed remote differs');
  await page.getByTestId('first-run-git').screenshot({ path: join(shots, 'sample-review-wrong-origin.png') });
});

test('the first-run receipt follows the pinned coding runner and its reviewed publication', async ({ page }) => {
  await mockSignedOutClaudeHost(page);
  const a = 'coding-a';
  const b = 'coding-b';
  const projectId = 'demo';
  const repositoryUrl = 'https://github.com/example/demo.git';
  const integrationRef = 'refs/heads/main';
  const project = { projectId, workspaceId: 'ws', name: 'Demo', taskKeyPrefix: 'DM' };
  const registryProject = { id: projectId, workspaceId: 'ws', displayName: 'Demo', shortCode: 'DM',
    sourceType: 'task-server', storageLocation: '/fixtures/demo', repositoryPath: null, archived: false,
    urls: [], ownershipMappings: [], sortOrder: 0 };
  let placement = { pinnedRunnerId: a, requiredCapabilities: ['platform:linux'], maxParallelism: 2, version: 1 };
  let bEvidence: 'wrong-host' | 'missing-handoff' | 'wrong-fence' | 'missing-integration' | 'same-reviewer' | 'published' = 'wrong-host';
  const cards = new Map<string, string>();
  let creations = 0;
  const now = new Date().toISOString();
  const freshUntil = new Date(Date.now() + 300_000).toISOString();
  const capability = (key: string) => ({ key, category: key.split(':')[0], advertisedStatus: 'ready',
    healthState: 'healthy', advertisedAt: now, freshUntil, isFresh: true });
  const snapshots = [a, b, 'review', 'publisher'].map(runnerId => {
    const coding = runnerId === a || runnerId === b;
    const role = coding ? 'coding' : runnerId === 'review' ? 'review' : 'integration';
    return { runnerId, name: runnerId, hostId: 'host-' + runnerId, instanceId: runnerId, status: 'active', lastSeenAt: now,
      hostAdmission: { admissionState: 'open' },
      pinnedCodingProviders: coding ? [{ provider: 'codex', readyUntil: freshUntil }] : [],
      capabilities: [capability('executor:' + role), ...(coding
        ? ['provider-auth:codex', 'cli-execution:codex', 'platform:linux'].map(capability)
        : runnerId === 'publisher' ? [capability('integration-executor')] : [])] };
  });
  const taskRoot = '/api/v1/projects/demo/tasks';
  const shaA = 'a'.repeat(40);
  const shaB = 'b'.repeat(40);
  const resultSha = (target: string) => target === a ? shaA : shaB;
  const ref = (target: string, fence = 3) => `refs/heads/agent-studio/results/run-${target}/fence-${fence}/${resultSha(target)}`;
  await page.addInitScript(() => localStorage.setItem('studio-first-run-proof',
    JSON.stringify({ id: 'legacy-a', projectId: 'demo', installationId: 'install-a' })));
  await page.route('**/api/v1/projects', json([project]));
  await page.route('**/api/projects', json([registryProject]));
  await page.route('**/api/watch-paths', json([{ name: 'Demo', path: registryProject.storageLocation, rootPath: '' }]));
  await page.route('**/api/v1/workspaces**', json([{ id: 'ws', displayName: 'Workspace', sortOrder: 0,
    projects: [registryProject] }]));
  await page.route('**/api/v1/management/remote-hosts', json(snapshots));
  await page.route('**/api/v1/projects/demo/repository', route => json({
    registration: { projectId, repositoryUrl, integrationRef, deliveryPolicy: 'reviewed-publication' },
    codingPlacement: placement, reviewProviders: [], requireDifferentHostFailureDomain: true,
    requiresIntegrationExecutor: true,
    probes: [a, b, 'review'].map(runnerId => ({
      runnerId, admitted: true, verdict: runnerId === 'review' ? 'admitted-read' : 'admitted', observedAt: now,
    })),
  })(route));
  await page.route('**/api/v1/projects/demo/placement', async route => {
    if (route.request().method() === 'PUT') {
      expect(route.request().postDataJSON()).toEqual({
        pinnedRunnerId: b, expectedVersion: placement.version, requiredCapabilities: ['platform:linux'], maxParallelism: 2,
      });
      placement = { ...placement, pinnedRunnerId: b, version: placement.version + 1 };
    }
    await json(placement)(route);
  });
  await page.route('**' + taskRoot, async route => {
    if (route.request().method() !== 'POST') return json([])(route);
    const { taskId, body, state } = route.request().postDataJSON();
    expect(state).toBe('2-ready');
    expect(body).toContain(placement.pinnedRunnerId);
    expect(cards.has(taskId)).toBe(false);
    cards.set(taskId, placement.pinnedRunnerId);
    creations++;
    await route.fulfill({ status: 201, json: { taskId, taskKey: 'DM-' + creations, projectId, state } });
  });
  await page.route('**' + taskRoot + '/tsk_first_run_*', route => {
    const key = new URL(route.request().url()).pathname.split('/').at(-1)!;
    return cards.has(key) ? json({ taskId: key, taskKey: cards.get(key) === a ? 'DM-1' : 'DM-2', projectId })(route) : route.fulfill({ status: 404 });
  });
  await page.route('**' + taskRoot + '/*/attempts', route => {
    const taskId = new URL(route.request().url()).pathname.split('/').at(-2)!;
    const target = cards.get(taskId)!;
    return json([{ run: { runId: 'run-' + target, taskId, fence: 3, finishedAt: now,
      runnerId: target === b && bEvidence === 'wrong-host' ? a : target, status: 'SuccessfulCompletion',
      resultSha: resultSha(target), repositoryId: projectId,
    } }])(route);
  });
  await page.route('**/api/v1/runs/*/result-handoff', route => {
    const runId = new URL(route.request().url()).pathname.split('/').at(-2)!;
    const target = runId.slice(4);
    if (target === b && bEvidence === 'missing-handoff') return route.fulfill({ status: 404 });
    return json({ runId, envelope: { sourceRunAttemptId: runId, repositoryId: projectId,
      resultSha: resultSha(target), immutableRemoteRef: ref(target, target === b && bEvidence === 'wrong-fence' ? 2 : 3),
      artifactManifestDigest: 'c'.repeat(64),
    } })(route);
  });
  await page.route('**/api/v1/runs/*/artifacts', route => json([{
    runId: new URL(route.request().url()).pathname.split('/').at(-2), fence: 3,
  }])(route));
  await page.route('**/api/v1/integrations?taskId=*', route => {
    const taskId = new URL(route.request().url()).searchParams.get('taskId')!;
    const target = cards.get(taskId)!;
    if (target === b && bEvidence === 'missing-integration') return json([])(route);
    return json([{ taskId, projectId, repositoryId: projectId, repositoryUrl, integrationRef,
      sourceRunId: 'run-' + target, reviewAttemptId: 'review-' + target, resultRef: ref(target), resultSha: resultSha(target),
      status: 'integrated', integratedSha: 'd'.repeat(40),
    }])(route);
  });
  await page.route('**/api/v1/reviews/attempts/review-*', route => {
    const attemptId = new URL(route.request().url()).pathname.split('/').at(-1)!;
    const target = attemptId.slice(7);
    return json({ attemptId, subjectId: 'subject-' + target,
      taskId: [...cards].find(([, runner]) => runner === target)?.[0],
      status: 'cleaned', outcome: 'Pass', fence: 1, executorId: 'review',
      hostId: target === b && bEvidence === 'same-reviewer' ? 'host-' + b : 'host-review',
    })(route);
  });
  await page.route('**/api/v1/reviews/subjects/subject-*', route => {
    const subjectId = new URL(route.request().url()).pathname.split('/').at(-1)!;
    const target = subjectId.slice(8);
    return json({ subjectId, taskId: [...cards].find(([, runner]) => runner === target)?.[0],
      sourceRunId: 'run-' + target, repositoryId: projectId, expectedResultSha: resultSha(target),
      resultRef: ref(target), codingHostId: 'host-' + target,
    })(route);
  });

  const proof = page.getByTestId('first-run-proof');
  const receipt = page.getByTestId('first-run-proof-receipt');
  const refresh = page.getByTestId('first-run-refresh');
  const create = async () => {
    await page.getByTestId('first-run-demo-confirm').check();
    await page.getByTestId('first-run-create-proof').click();
    await expect(page.getByTestId('first-run-proof-id')).toBeVisible();
  };
  await page.goto('/#/workspace/settings/first-run');
  await expect(proof).toHaveAttribute('data-state', 'pending');
  await create();
  await expect(proof).toHaveAttribute('data-state', 'ready');
  await expect(receipt).toContainText('run-' + a);

  await page.getByRole('button', { name: 'Review project setup' }).click();
  const select = page.getByTestId('project-execution-host-select');
  await expect(select).toHaveValue(a);
  await select.selectOption(b);
  await expect(page.getByTestId('project-execution-save-confirmation')).toContainText('Execution location saved');
  mkdirSync(shots, { recursive: true });
  await page.getByTestId('project-execution-card').screenshot({ path: join(shots, 'host-receipt-placement--mocked.png') });
  await page.goto('/#/workspace/settings/first-run');
  await expect(page.getByTestId('first-run-proof-runner')).toContainText(b);
  await expect(proof).toHaveAttribute('data-state', 'pending');
  await expect(receipt).toHaveCount(0);
  await create();

  for (const [phase, path] of [
    ['wrong-host', /\/attempts$/], ['missing-handoff', /\/result-handoff$/], ['wrong-fence', /\/result-handoff$/],
    ['missing-integration', /\/integrations\?taskId=/], ['same-reviewer', /\/reviews\/subjects\//],
  ] as const) {
    bEvidence = phase;
    const read = page.waitForResponse(response => path.test(response.url()));
    await refresh.click();
    await read;
    await expect(proof).toHaveAttribute('data-state', 'pending');
    if (phase === 'missing-integration' || phase === 'same-reviewer') await expect(receipt).toContainText('run-' + b);
    else await expect(receipt).toHaveCount(0);
  }

  bEvidence = 'published';
  // A new document load has only server evidence, plus an obsolete browser proof for A.
  await page.reload();
  await expect(proof).toHaveAttribute('data-state', 'ready');
  await expect(receipt).toContainText('run-' + b);
  await expect(receipt).toContainText('review-' + b);
  await expect(receipt).toContainText('fence 3');
  await refresh.click();
  await expect(proof).toHaveAttribute('data-state', 'ready');
  await expect(page.getByTestId('first-run-create-proof')).toHaveCount(0);
  expect(creations).toBe(2);

  for (const [viewport, width, height] of [['desktop', 1440, 900], ['phone', 390, 844]] as const) {
    await page.setViewportSize({ width, height });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await proof.screenshot({ path: join(shots, `host-receipt-${viewport}-${theme}--mocked.png`) });
    }
  }
});
