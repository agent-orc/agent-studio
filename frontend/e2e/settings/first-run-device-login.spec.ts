import { mkdirSync } from 'node:fs';
import { join, resolve } from 'node:path';
import type { Page, Route } from '@playwright/test';
import { test, expect } from '../fixtures/dev-backend';
import { setTheme } from '../helpers/theme';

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
  await expect(row).toBeVisible();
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
