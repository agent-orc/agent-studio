import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';
import { expect, test, type Page } from '@playwright/test';
import { installOrchestratorChatBootstrap } from '../helpers/orchestrator-chat-bootstrap';
import { stubMockedStudioSession } from '../helpers/mocked-shell';
import { setTheme } from '../helpers/theme';
import { toggleProjectChat } from '../helpers/studio-nav';
import { fixtureMilestoneList } from '../../src/app/features/progress-story/testing/milestone-fixtures';

/**
 * AGT-5168 (owner decision E3 of 19 December 2026): the artifacts a chat
 * writes show next to the conversation. The person asks for a page, v1 shows
 * in the panel, an Alt+click comment on an element becomes the next message
 * and produces v2, Compare shows v1 and v2, and the reply's metadata line
 * names the first text time. Every API route is stubbed: a sent message
 * stores the next artifact version and replays `artifact.version` before the
 * turn ends, as the streamed turn route does.
 */

const PROJECT = 'artifact-fixture';
const CONTEXT = `project:${PROJECT}`;

const PAGES = [
  `<!doctype html><html><head><meta name="studio-artifact-kind" content="prototype"><style>
body{margin:0;font:16px/1.5 system-ui,sans-serif;background:#fffaf5;color:#2b2118}
main{display:grid;gap:16px;place-items:center;padding:40px 16px}
h1{margin:0;font-size:22px}.time{font-size:64px;font-variant-numeric:tabular-nums;letter-spacing:2px}
button{padding:10px 28px;border:0;border-radius:6px;font:inherit;font-weight:600;background:#c2410c;color:#fff}
</style></head><body><main data-ref="timer"><h1>Pomodoro</h1><div class="time" data-ref="time">25:00</div>
<button data-ref="start">Start</button></main></body></html>`,
  `<!doctype html><html><head><meta name="studio-artifact-kind" content="prototype"><style>
body{margin:0;font:16px/1.5 system-ui,sans-serif;background:#f4fbf6;color:#14281d}
main{display:grid;gap:16px;place-items:center;padding:40px 16px}
h1{margin:0;font-size:22px}.time{font-size:64px;font-variant-numeric:tabular-nums;letter-spacing:2px}
button{padding:10px 28px;border:0;border-radius:6px;font:inherit;font-weight:600;background:#15803d;color:#fff}
</style></head><body><main data-ref="timer"><h1>Pomodoro</h1><div class="time" data-ref="time">25:00</div>
<button data-ref="start">Start focus</button><p>4 rounds, 5 minute breaks</p></main></body></html>`,
];

interface StoredTurn {
  id: string;
  ts: string;
  role: 'user' | 'orchestrator';
  text: string;
  model?: string;
  metadata?: Record<string, unknown>;
}

interface ChatFixture {
  turns: StoredTurn[];
  versions: { version: number; createdAt: string }[];
  sent: string[];
}

function at(seconds: number, milliseconds = 0): string {
  return new Date(Date.UTC(2026, 11, 22, 9, 0, seconds, milliseconds)).toISOString();
}

async function install(page: Page): Promise<ChatFixture> {
  const fixture: ChatFixture = { turns: [], versions: [], sent: [] };
  const pending = new Map<string, { replyId: string; version: number }>();
  await installOrchestratorChatBootstrap(page, PROJECT);
  await stubMockedStudioSession(page, { projectName: PROJECT });
  await page.route('**/api/projects/*/milestones*', route => route.fulfill({ json: fixtureMilestoneList([]) }));
  for (const list of ['/api/v1/management/links', '/api/deploy/run-hosts', '/api/auth/runners',
    '/api/v1/management/device-logins', '/api/v1/management/provider-refusals?days=14',
    '/api/v1/management/claim-gate-events?days=14', '/api/v1/management/runner-infrastructure-failures',
    '/api/v1/management/remote-hosts/provider-auth', '/api/runner/project-chat/usage']) {
    await page.route(`**${list}`, route => route.fulfill({ json: [] }));
  }
  await page.route(/\/api\/projects\/[^/]+\/chat-metadata$/, route => route.fulfill({ json: { chatMetadataEnabled: true } }));
  await page.route(/\/api\/runner\/[^?]+\/orchestrator-chat(?:\?.*)?$/, route =>
    route.fulfill({ json: { project: PROJECT, turns: fixture.turns } }));

  // The streamed turn: the 202 stores the user turn; the events route reports
  // the stored version, then the finished turn with its stored reply.
  await page.route(/\/api\/runner\/[^/]+\/orchestrator-chat\/turns(?:\/([^/?]+)\/events)?(?:\?.*)?$/, async route => {
    const request = route.request();
    const turnId = /\/turns\/([^/?]+)\/events/.exec(request.url())?.[1];
    if (!turnId) {
      const body = request.postDataJSON() as { text?: string };
      const text = body.text ?? '';
      fixture.sent.push(text);
      const round = fixture.versions.length;
      const id = `turn-${round + 1}`;
      fixture.turns.push({ id: `${id}-user`, ts: at(round * 20), role: 'user', text });
      fixture.versions.push({ version: round + 1, createdAt: at(round * 20 + 6) });
      pending.set(id, { replyId: `${id}-reply`, version: round + 1 });
      fixture.turns.push({
        id: `${id}-reply`, ts: at(round * 20 + 6), role: 'orchestrator', model: 'claude-sonnet-5-5',
        text: round === 0
          ? 'Here is a first Pomodoro page with a timer and a Start button.\n\nWrote pomodoro/v1.'
          : 'The Start button is green now and names the focus round.\n\nWrote pomodoro/v2.',
        metadata: {
          model: 'claude-sonnet-5-5', effort: 'medium', host: 'runner-01',
          queuedAt: at(round * 20), startedAt: at(round * 20, 300), firstEventAt: at(round * 20, 900),
          firstTextAt: at(round * 20 + 1, 900), finishedAt: at(round * 20 + 6),
          inputTokens: 18_400, outputTokens: 2_150,
        },
      });
      await route.fulfill({ status: 202, json: { contextKey: CONTEXT, turnId: id, status: 'running' } });
      return;
    }
    const turn = pending.get(turnId)!;
    const after = Number(new URL(request.url()).searchParams.get('after') ?? '0');
    const events = [
      { type: 'artifact.version', contextKey: CONTEXT, turnId, seq: 1, at: new Date().toISOString(),
        label: `wrote pomodoro/v${turn.version}`, stepId: `artifact:pomodoro/v${turn.version}`, kind: 'artifact', status: 'completed' },
      { type: 'turn.finished', contextKey: CONTEXT, turnId, seq: 2, at: new Date().toISOString(),
        label: 'Answer ready', status: 'completed', replyTurnId: turn.replyId },
    ].filter(event => event.seq > after);
    await route.fulfill({ json: { contextKey: CONTEXT, turnId, status: 'completed', lastSeq: 2, droppedEvents: 0, events } });
  });

  await page.route(/\/api\/projects\/[^/]+\/artifacts(?:\/.*)?$/, route => {
    const path = new URL(route.request().url()).pathname;
    const newest = [...fixture.versions].reverse();
    if (/\/artifacts$/.test(path)) {
      return route.fulfill({ json: { project: PROJECT, folder: 'artifacts', items: newest.length ? [{
        name: 'pomodoro', kind: 'prototype', latestVersion: newest[0].version, versionCount: newest.length,
        updatedAt: newest[0].createdAt, ownerMember: null,
      }] : [] } });
    }
    if (/\/artifacts\/pomodoro\/versions$/.test(path)) {
      return route.fulfill({ json: { project: PROJECT, name: 'pomodoro', items: newest.map(item => ({
        name: 'pomodoro', version: item.version, kind: 'prototype', ownerMember: null, turnId: `turn-${item.version}`,
        createdAt: item.createdAt, bytes: PAGES[item.version - 1].length, sha256: `sha-${item.version}`,
        path: `workspaces/main/projects/${PROJECT}/artifacts/pomodoro/v${item.version}`,
      })) } });
    }
    const version = Number(/\/versions\/(\d+)$/.exec(path)?.[1]);
    return PAGES[version - 1]
      ? route.fulfill({ status: 200, contentType: 'text/html; charset=utf-8', body: PAGES[version - 1] })
      : route.fulfill({ status: 404, json: { error: 'artifact-not-found' } });
  });
  return fixture;
}

async function send(page: Page, text: string): Promise<void> {
  const input = page.getByTestId('orch-side-sheet').getByTestId('chat-input');
  if (text) await input.fill(text);
  await input.press('Enter');
  await expect(input).toHaveValue('');
}

const VIEWPORTS = [
  { name: 'desktop', width: 1400, height: 900, dock: 1100 },
  { name: 'phone', width: 390, height: 844, dock: 360 },
] as const;

for (const viewport of VIEWPORTS) {
  for (const theme of ['light', 'dark'] as const) {
    test(`shows chat artifacts beside the chat, comments by Alt+click and compares versions at ${viewport.width} px in ${theme}`,
      async ({ page }) => {
        const errors: string[] = [];
        // Playwright's service worker block and init scripts also run inside the
        // artifact frames, where an opaque origin refuses them; that refusal is
        // the frame's isolation, not a Studio error.
        page.on('pageerror', error => {
          if (!error.message.includes("sandboxed and lacks the 'allow-same-origin' flag")) errors.push(error.message);
        });
        await page.setViewportSize({ width: viewport.width, height: viewport.height });
        await page.addInitScript(width => {
          if (window === window.top) localStorage.setItem('atp.studio.orchestratorWidth', String(width));
        }, viewport.dock);
        const fixture = await install(page);
        const results = process.env.JOB_RESULTS_DIR ?? test.info().outputDir;
        mkdirSync(results, { recursive: true });
        const shot = (step: string) => page.screenshot({
          path: resolve(results, `chat-artifact-panel-${step}-${viewport.width}-${theme}.png`),
        });
        const tabs = viewport.name === 'phone';

        await page.goto('/', { waitUntil: 'domcontentloaded' });
        await setTheme(page, theme);
        const sheet = page.getByTestId('orch-side-sheet');
        if (!(await sheet.isVisible())) await toggleProjectChat(page);
        await expect(sheet.getByTestId('chat-input')).toBeVisible();
        await expect(sheet.getByTestId('orch-artifact-workspace')).toHaveCount(0);

        // Ask for a page: v1 appears in the panel.
        await send(page, 'Build me a small Pomodoro page.');
        const workspace = sheet.getByTestId('orch-artifact-workspace');
        await expect(workspace).toBeVisible();
        await expect(workspace.getByTestId('artifact-workspace')).toHaveAttribute('data-layout', tabs ? 'tabs' : 'split');
        await expect(sheet.getByText('Here is a first Pomodoro page')).toBeVisible();
        if (tabs) await workspace.getByTestId('artifact-workspace-tab-artifacts').click();
        const panel = workspace.getByTestId('orch-artifact-panel');
        await expect(panel.getByTestId('artifact-version')).toHaveText(['v1']);
        const v1 = panel.locator('[data-testid="orch-artifact-frame"][data-version="v1"]');
        await expect(v1).toBeVisible();
        await expect(page.frameLocator('[data-testid="orch-artifact-frame"][data-version="v1"]').getByRole('button', { name: 'Start' }))
          .toBeVisible();
        await shot('v1');

        // An Alt+click on the Start button puts a comment line into the composer.
        await page.frameLocator('[data-testid="orch-artifact-frame"][data-version="v1"]').getByRole('button', { name: 'Start' })
          .click({ modifiers: ['Alt'] });
        const input = sheet.getByTestId('chat-input');
        await expect(input).toBeVisible();
        await expect(input).toHaveValue('Comment on Start [start] in pomodoro/v1: ');
        await expect(input).toBeFocused();
        await input.pressSequentially('make it green and name the focus round');
        await shot('comment');

        // The comment is the next message and produces v2.
        await send(page, '');
        expect(fixture.sent[1]).toBe('Comment on Start [start] in pomodoro/v1: make it green and name the focus round');
        await expect(sheet.getByText('The Start button is green now')).toBeVisible();
        if (tabs) await workspace.getByTestId('artifact-workspace-tab-artifacts').click();
        await expect(panel.getByTestId('artifact-version')).toHaveText(['v1', 'v2']);
        await expect(panel.locator('[data-testid="orch-artifact-frame"][data-version="v2"]')).toBeVisible();
        await expect(page.frameLocator('[data-testid="orch-artifact-frame"][data-version="v2"]')
          .getByRole('button', { name: 'Start focus' })).toBeVisible();
        await shot('v2');

        // Compare shows v1 and v2.
        await panel.getByTestId('artifact-compare').click();
        await expect(panel.getByTestId('artifact-slot')).toHaveCount(2);
        await expect(panel.locator('[data-testid="orch-artifact-frame"][data-version="v1"]')).toBeVisible();
        await expect(panel.locator('[data-testid="orch-artifact-frame"][data-version="v2"]')).toBeVisible();
        await expect(page.frameLocator('[data-testid="orch-artifact-frame"][data-version="v1"]')
          .getByRole('button', { name: 'Start', exact: true })).toBeVisible();
        if (!tabs) {
          const [left, right] = await panel.getByTestId('artifact-slot').evaluateAll(slots =>
            slots.map(slot => slot.getBoundingClientRect().left));
          expect(right).toBeGreaterThan(left);
        }
        await shot('compare');

        // The reply's metadata line names the first text time: 1.6 s after the start of the run.
        if (tabs) await workspace.getByTestId('artifact-workspace-tab-conversation').click();
        const conversation = sheet.getByTestId('orchestrator-conversation');
        await expect(conversation.getByText(/First text/).last()).toBeVisible();
        await expect(conversation.getByText(/1\.6\s?s/).last()).toBeVisible();
        await shot('metadata');

        const overflow = await page.evaluate(() => document.documentElement.scrollWidth > window.innerWidth);
        expect(overflow).toBe(false);
        expect(errors).toEqual([]);
      });
  }
}
