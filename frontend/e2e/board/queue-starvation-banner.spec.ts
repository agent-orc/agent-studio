import { expect, test, type Page, type Route } from '@playwright/test';
import { dismissDevErrorDialog, setSettledTheme } from '../helpers/theme';
import { stubMockedStudioSession } from '../helpers/mocked-shell';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';

/**
 * AGT-5684: the banner names why tasks wait, whether a person has to act, and
 * where. The snapshots follow the live response of 29 December 2026.
 */
const PROJECT = 'Agent Studio';
const WATCH_PATH = '/fixtures/agent-studio';
const RESULTS = process.env['JOB_RESULTS_DIR']
  ? join(process.env['JOB_RESULTS_DIR'], 'banner')
  : join(process.cwd(), '..', 'results', 'banner');

const signInBusy = {
  code: 'codex-sign-in-busy', runnerId: 'agent-runner-01', runnerName: 'agent-runner-01',
  reason: 'All Codex sign-ins on the connected hosts are in use.', rejectedAtUtc: '2026-12-29T11:18:00Z',
};
const modelUnavailable = {
  code: 'host-model-unavailable', runnerId: 'kori-coding', runnerName: 'kori-coding',
  reason: 'Host model unavailable on kori-coding: model-acceptance:codex:gpt-6.3-astra. Repair the host login or model access.',
  capability: 'model-acceptance:codex:gpt-6.3-astra', rejectedAtUtc: '2026-12-29T11:19:00Z',
};

function waiting(first: number, count: number, lastRejection: Record<string, unknown>) {
  return Array.from({ length: count }, (_, index) => ({
    taskKey: `AGT-${first + index}`, taskId: `task-${first + index}`, projectName: PROJECT,
    title: `Waiting task ${first + index}`, enteredLaneAt: '2026-12-29T09:00:00Z', lastRejection,
    blockReasonCode: null, blockReason: null, claimSkipped: false, waitsBehind: [],
  }));
}

function snapshot(items: ReturnType<typeof waiting>) {
  return {
    active: true, signal: 'stalled', waitingTaskCount: items.length, availableSlots: 9, thresholdMinutes: 30,
    claimProgressStalled: false, lastSuccessfulClaimAt: '2026-12-29T11:10:00Z', hasRejections: true,
    buildProfileGateBlockedTaskCount: 0, oldestEnteredLaneAt: '2026-12-29T09:00:00Z',
    observedAt: '2026-12-29T11:20:00Z', items, providerLimits: [], pickupPauses: [],
  };
}

const SCENARIOS = {
  'ends-by-itself': snapshot(waiting(5601, 7, signInBusy)),
  'needs-a-person': snapshot(waiting(5530, 1, modelUnavailable)),
  'two-groups': snapshot([...waiting(5601, 7, signInBusy), ...waiting(5530, 2, modelUnavailable)]),
};

const readyTask = {
  id: 'task-5530', taskKey: `${WATCH_PATH}::task-5530`, key: 'AGT-5530', title: 'Waiting task 5530', state: '2-ready',
  order: 1, agent: 'codex', cliType: 'codex', createdAt: '2026-12-29T09:00:00Z', watchPath: WATCH_PATH,
  projectName: PROJECT, folderPath: `${WATCH_PATH}/task-5530`, lastActivity: '2026-12-29T09:00:00Z',
  sessionName: null, model: 'gpt-6.3-astra', useOwnSession: null, lastUsage: null, commit: null,
  ownerClientId: 'local-default', tags: [],
};

function json(route: Route, body: unknown) {
  return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) });
}

async function openBoard(page: Page, queue: unknown): Promise<void> {
  await page.addInitScript(() => localStorage.setItem('atp.studio.tabs.v1', JSON.stringify({
    v: 1, tabs: [{ kind: 'board', projectName: '__all__' }], activeKey: 'board:__all__',
  })));
  await page.route('**/api/**', route => {
    const url = route.request().url();
    if (url.includes('/api/runner/queue-starvation')) return json(route, queue);
    if (url.includes('/api/tasks/archive')) return json(route, { items: [], total: 0 });
    if (url.includes('/api/v1/studio/auth/status')) return json(route, {
      profile: 'local', bootstrapRequired: false, authenticated: true, user: null,
    });
    if (/\/api\/v1\/projects\/[^/]+\/tasks\/task-5530$/.test(new URL(url).pathname)) return json(route, {
      info: readyTask, promptMarkdown: null, promptHistory: [], titleHistory: [], statusMarkdown: null,
      contextUsage: null, log: [], summaryState: null, reviewEvidence: [],
    });
    if (url.includes('/api/v1/studio/board')) return json(route, {
      backlog: [], preparation: [], orchestratorPrep: [], ready: [readyTask], progress: [], failedPickup: [],
      codeNotComplete: [], review: [], autoReview: [], humanReview: [], escalated: [], completed: [], archive: [],
    });
    if (/\/api\/(?:tasks|jobs)(\?|$)/.test(url)) return json(route, [readyTask]);
    if (url.includes('/api/watch-paths')) return json(route, [{ name: PROJECT, path: WATCH_PATH, rootPath: WATCH_PATH }]);
    if (url.includes('/api/clients')) return json(route, [{ id: 'local-default', displayName: 'Local', kind: 'agent-instance' }]);
    if (url.includes('/api/v1/studio/runner/status')) return json(route, { projects: {} });
    if (url.includes('/api/pipeline/accepted-integration-alert')) return json(route, { active: false, items: [] });
    if (url.includes('/api/environment')) return json(route, { isDev: false, devTools: {} });
    if (url.includes('/api/cli/')) return json(route, { snapshots: [], sessions: [] });
    return json(route, []);
  });
  await stubMockedStudioSession(page, { projectName: PROJECT, storagePath: WATCH_PATH });
  await page.goto('/?includeFixtures=true#/board');
  // Shell features outside this spec read empty values from the broad mock.
  await page.addStyleTag({ content: '.dialog__overlay { display: none !important; }' });
}

const EXPECTED: Record<keyof typeof SCENARIOS, { kind: 'info' | 'warning'; headline: string; others: string | null }> = {
  'ends-by-itself': { kind: 'info', headline: '7 tasks wait: all Codex sign-ins are in use.', others: null },
  'needs-a-person': { kind: 'warning', headline: '1 task waits: no host offers the model gpt-6.3-astra.', others: null },
  'two-groups': { kind: 'warning', headline: '7 tasks wait: all Codex sign-ins are in use.',
    others: 'Also waiting: 2 tasks, no host offers the model gpt-6.3-astra.' },
};

/** Elements of the banner that leave the viewport or hide a part of their text. */
function cutOff(page: Page): Promise<string[]> {
  return page.getByTestId('remote-queue-starvation-banner').evaluate(banner =>
    [banner, ...banner.querySelectorAll<HTMLElement>('*')].filter(element => {
      const box = element.getBoundingClientRect();
      const style = getComputedStyle(element);
      const hides = style.overflowX !== 'visible' || style.overflowY !== 'visible';
      return box.left < 0 || box.right > window.innerWidth
        || hides && (element.scrollWidth > element.clientWidth || element.scrollHeight > element.clientHeight);
    }).map(element => `${element.tagName}.${element.className}`));
}

for (const name of Object.keys(SCENARIOS) as (keyof typeof SCENARIOS)[]) {
  for (const width of [1400, 390]) {
    test(`${name}: reason, style and full text at ${width} px`, async ({ page }) => {
      mkdirSync(join(RESULTS, name), { recursive: true });
      await page.setViewportSize({ width, height: 800 });
      await openBoard(page, SCENARIOS[name]);
      const banner = page.getByTestId('remote-queue-starvation-banner');
      const expected = EXPECTED[name];
      await expect(banner).toHaveClass(new RegExp(`notification--${expected.kind}`));
      await expect(banner.getByTestId('notice-bar-headline')).toHaveText(expected.headline);
      const others = banner.getByTestId('notice-bar-other-groups');
      if (expected.others) await expect(others).toContainText(expected.others);
      else await expect(others).toHaveCount(0);
      expect(await cutOff(page)).toEqual([]);
      for (const theme of ['light', 'dark'] as const) {
        await setSettledTheme(page, theme);
        await dismissDevErrorDialog(page);
        await page.screenshot({ path: join(RESULTS, name, `after-${width}-${theme}.png`) });
      }
    });
  }
}

test('the links open the card and the host', async ({ page }) => {
  await page.setViewportSize({ width: 1400, height: 800 });
  await openBoard(page, SCENARIOS['needs-a-person']);
  const banner = page.getByTestId('remote-queue-starvation-banner');
  await banner.getByRole('link', { name: 'AGT-5530', exact: true }).click();
  await expect(page).toHaveURL(/#\/tasks\/AGT-5530/);
  await banner.getByRole('link', { name: 'Open host kori-coding' }).click();
  await expect(page).toHaveURL(/#\/workspace\/settings\/environment\?host=kori-coding/);
});
