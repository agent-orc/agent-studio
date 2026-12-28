import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';
import { expect, test, type Page } from '@playwright/test';
import { installOrchestratorChatBootstrap } from '../helpers/orchestrator-chat-bootstrap';
import { stubMockedStudioSession } from '../helpers/mocked-shell';
import { setTheme } from '../helpers/theme';
import { fixtureMilestoneList } from '../../src/app/features/progress-story/testing/milestone-fixtures';

/**
 * AGT-5437: the person marks a message as an artifact request with the switch
 * below the composer. Every API route is stubbed; the spec reads the send body.
 */

const PROJECT = 'artifact-switch-fixture';
const ALLOW_LIST = {
  entries: [{ cliType: 'claude', models: ['claude-opus-5-5', 'claude-sonnet-5-5'], thinkingLevels: ['low', 'medium'] }],
  default: { cliType: 'claude', model: 'claude-opus-5-5', thinkingLevel: 'low' },
};

async function install(page: Page, sent: Record<string, unknown>[]) {
  await installOrchestratorChatBootstrap(page, PROJECT);
  await stubMockedStudioSession(page, { projectName: PROJECT });
  // The offline guard refuses a send while the live-update socket is down.
  await page.route('**/healthz', route => route.fulfill({ body: 'Healthy' }));
  await page.route('**/hubs/v1/studio/negotiate**', route => route.fulfill({ json: {
    negotiateVersion: 1, connectionId: 'artifact-switch', connectionToken: 'artifact-switch',
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }],
  } }));
  await page.routeWebSocket('**/hubs/v1/studio**', socket => socket.onMessage(message => {
    if (typeof message === 'string' && message.includes('"protocol":"json"')) socket.send('{}\u001e');
  }));
  await page.route('**/api/projects/*/milestones*', route => route.fulfill({ json: fixtureMilestoneList([]) }));
  for (const list of ['/api/v1/management/links', '/api/deploy/run-hosts', '/api/auth/runners',
    '/api/v1/management/device-logins', '/api/v1/management/provider-refusals?days=14',
    '/api/v1/management/claim-gate-events?days=14', '/api/v1/management/runner-infrastructure-failures',
    '/api/v1/management/remote-hosts/provider-auth', '/api/runner/project-chat/usage']) {
    await page.route(`**${list}`, route => route.fulfill({ json: [] }));
  }
  await page.route(/\/api\/runner\/[^?]+\/orchestrator-chat(?:\?.*)?$/, route =>
    route.fulfill({ json: { project: PROJECT, turns: [
      { id: 'ask', ts: '2026-12-22T09:00:00Z', role: 'user', text: 'Which timer lengths do our users pick?' },
      { id: 'answer', ts: '2026-12-22T09:00:06Z', role: 'orchestrator', model: 'claude-opus-5-5',
        text: 'Most sessions use 25 minutes. 50 minutes is second.' },
    ] } }));
  await page.route('**/api/runner/orchestrator-chat/model-allow-list', route => route.fulfill({ json: ALLOW_LIST }));
  await page.route(/\/orchestrator-chat\/turns$/, route => {
    sent.push(route.request().postDataJSON() as Record<string, unknown>);
    return route.fulfill({ status: 202, json: { contextKey: `project:${PROJECT}`, turnId: 'turn-1', status: 'running' } });
  });
  await page.route(/\/orchestrator-chat\/turns\/turn-1\/events/, route => route.fulfill({ json: {
    contextKey: `project:${PROJECT}`, turnId: 'turn-1', status: 'running', lastSeq: 0, droppedEvents: 0, events: [] } }));
}

for (const view of [
  { width: 1440, height: 900, theme: 'light' }, { width: 1440, height: 900, theme: 'dark' },
  { width: 390, height: 844, theme: 'light' },
] as const) {
  test(`marks a message as an artifact request at ${view.width} px in ${view.theme}`, async ({ page }) => {
    const errors: string[] = [];
    page.on('pageerror', error => errors.push(error.message));
    await page.setViewportSize({ width: view.width, height: view.height });
    const sent: Record<string, unknown>[] = [];
    await install(page, sent);
    const results = process.env.JOB_RESULTS_DIR ?? test.info().outputDir;
    mkdirSync(results, { recursive: true });
    const shot = (state: string) => page.screenshot({
      path: resolve(results, `chat-artifact-switch-${state}-${view.width}-${view.theme}.png`),
    });

    await page.goto('/', { waitUntil: 'domcontentloaded' });
    await setTheme(page, view.theme);
    const sheet = page.getByTestId('orch-side-sheet');
    if (!(await sheet.isVisible())) await page.getByTestId('orch-side-sheet-toggle').click();
    const artifact = sheet.getByRole('button', { name: 'Artifact', exact: true });
    const source = sheet.getByTestId('orch-chat-model-source');
    const input = sheet.getByTestId('chat-input');
    await expect(artifact).toHaveAttribute('aria-pressed', 'false');
    await expect(source).toContainText('claude-opus-5-5 · low');
    await shot('off');

    await artifact.click();
    await page.mouse.move(1, 1);
    await expect(artifact).toHaveAttribute('aria-pressed', 'true');
    await expect(input).toHaveAttribute('placeholder', 'Describe the prototype, app or report');
    await expect(page.getByText('This message runs in its own process.')).toBeHidden();
    await shot('on');

    // One row at every width: the switch at the left edge, the model source beside it, nothing outside the sheet.
    const [button, model, bounds] = await Promise.all([artifact.boundingBox(), source.boundingBox(), sheet.boundingBox()]);
    expect(model!.x).toBeGreaterThanOrEqual(button!.x + button!.width);
    expect(Math.abs((model!.y + model!.height / 2) - (button!.y + button!.height / 2))).toBeLessThan(4);
    expect(model!.x + model!.width).toBeLessThanOrEqual(bounds!.x + bounds!.width);

    await input.fill('Build a small Pomodoro timer');
    await input.press('Enter');
    await expect.poll(() => sent.length).toBe(1);
    expect(sent[0]).toMatchObject({ text: 'Build a small Pomodoro timer', artifact: true });
    expect(errors).toEqual([]);
  });
}
