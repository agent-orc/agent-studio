import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { expect, test, type Page, type Route } from '@playwright/test';
import { readinessItem } from '../../src/app/features/acceptance-readiness/testing/acceptance-readiness.fixtures';
import { mockConnectedHub, stubMockedStudioSession } from '../helpers/mocked-shell';
import { openPane } from '../helpers/task-panes';
import { dismissDevErrorDialog, setSettledTheme, type Theme } from '../helpers/theme';

/**
 * AGT-5859: the frame of the card page (head, tab row, status panels) measured
 * in every lane that changes it. Fully mocked, no backend.
 * PICTURE_STAGE=before takes the pictures of a build without the fixes and
 * checks nothing.
 */
const STAGE = process.env['PICTURE_STAGE'] === 'before' ? 'before' : 'after';
const CHECKED = STAGE === 'after';
const RESULTS = process.env['JOB_RESULTS_DIR'] ?? '';
const WATCH_PATH = '/fixtures/card-page-frame';
const PROJECT = 'Demo App';
const NOW = '2026-12-14T09:00:00Z';
const SHA = 'abcdef0123456789abcdef0123456789abcdef01';
const THEMES: readonly Theme[] = ['light', 'dark'];
const WIDTHS = [390, 1024, 1280, 1440] as const;
const CONCERN = 'The 830-card first-paint target remains unmet and lacks an idle-host confirmation.';
const REFUSAL = 'Completion refused: requirement-fit verdict was concerns.';

type Card = Record<string, unknown> & { id: string; key: string; state: string };

function card(key: string, state: string, title: string, extra: Record<string, unknown> = {}): Card {
  const id = key.toLowerCase();
  return {
    id, key, displayKey: key, taskKey: `${WATCH_PATH}::${id}`, title, state, order: 1, kind: 'task',
    mode: 'coding', taskType: 'feature', agent: 'codex', cliType: 'codex', model: 'gpt-5.2-codex',
    createdAt: '2026-12-12T09:00:00Z', lastActivity: NOW, watchPath: WATCH_PATH, projectName: PROJECT,
    folderPath: `${WATCH_PATH}/${state}/${id}`, sessionName: null, useOwnSession: null, lastUsage: null,
    execution: null, commit: null, commits: [], tags: [], ownerClientId: 'local-default', estimatedTokens: 0, ...extra,
  };
}

const delivered = {
  commit: { sha: SHA, shortSha: 'abcdef0', message: 'feat: delivery', filesChanged: 12, files: [], at: NOW },
  integration: { status: 'integrated', integrationBranch: 'develop', sha: SHA,
    deliveryRef: 'runner/agent-runner-01/DEMO-3', detail: null },
};
const queued = { attempt: 1, activeStep: null, queue: null, latestEventAt: NOW,
  nextSteps: [{ stepId: 'core-agent-run', displayName: 'Agent execution' }] };

const HELD = card('DEMO-1', '2-ready', 'Remove the duplicate CLI invocation paths from the runner and its tests', {
  liveStatus: queued,
  pickupHold: {
    classification: 'unsatisfiable', mechanism: 'dependency-gate', unsatisfiable: true, sinceUtc: '2026-11-11T09:00:00Z',
    reason: 'DEMO-90 is archived and was never released, so no run is left that could open this gate.',
    resolutions: [
      { kind: 'drop-dependency', label: 'Drop the dependency', targetKey: 'DEMO-90',
        detail: 'Remove this waits-on edge. The platform never takes this decision automatically.',
        action: { kind: 'api', target: 'edit-waits-on', project: PROJECT } },
      { kind: 'archive-waiting-card', label: 'Archive this waiting card', targetKey: 'DEMO-90',
        detail: 'Close the waiting card without changing the prerequisite.',
        action: { kind: 'api', target: 'archive-task', project: PROJECT } },
    ],
  },
});
const WAITING = card('DEMO-2', '3-progress', 'Show the remaining quota of every account in the status bar', { liveStatus: queued });
const REVIEW = card('DEMO-3', '5-human-review', 'Load the first page of a large board in less than one second', delivered);
const ESCALATED = card('DEMO-4', '5e-escalated', 'Choose connector or LAN deployment', {
  orchestratorVerdict: 'escalate',
  needsInput: {
    message: 'Which deployment strategy should I implement?\n\n- Option A: managed connector. Recommended for simpler operations.\n- Option B: direct LAN deployment. Requires customer network access.\n\nReply with A or B to continue.',
    firstLine: 'Which deployment strategy should I implement?',
    runAttemptId: 'run_4e53d6d6', salvageBranch: 'runner/agent-runner-01/DEMO-4', artifactPath: 'results/needs-input.md',
  },
});
const DONE = card('DEMO-5', '6-completed', 'Record the delivery verdict on the card', delivered);
const PENDING = card('DEMO-6', '5-human-review', 'Keep the review receipt with the task and link it from the release', {
  integration: { status: 'pending', integrationBranch: 'develop', sha: null,
    deliveryRef: 'runner/agent-runner-01/DEMO-6', detail: 'Not in develop yet.' },
});
const CARDS = [HELD, WAITING, REVIEW, ESCALATED, DONE, PENDING];

function json(route: Route, body: unknown, status = 200): Promise<void> {
  return route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });
}

function core(c: Card) {
  return {
    state: 'ready', projectId: PROJECT, projectName: PROJECT, id: c.id, taskKey: c['taskKey'], key: c.key,
    watchPath: WATCH_PATH, folderPath: c['folderPath'], title: c['title'], kind: 'task', taskType: 'feature',
    lane: c.state, archiveState: null, enteredLaneAt: NOW, order: 1, mode: 'coding', released: false,
    pendingIntent: false, coreVersion: '1',
    pins: { model: 'gpt-5.2-codex', modelExplicit: true, thinkingLevel: null, thinkingLevelExplicit: false,
      cliType: 'codex', contextMode: null, useOwnSession: null, allowWebAccess: false, noBranchExpected: false },
    actions: { canEdit: true, canMove: true, canDelete: true, canContinue: true },
    blocking: { blockerType: null, blockerCondition: null, blockerStatus: null, blockerDescription: null,
      needsInput: c['needsInput'] ?? null, dependencyBlocked: false, dependencyState: 'ready', dependencies: [] },
    runtime: { attemptId: null, runnerId: null, runnerName: null, hostname: null, executionStatus: null,
      location: 'none', heartbeatAt: null, leaseState: 'none', leaseId: null },
    runtimeVersion: 'v1',
    statusSummary: { state: 'ready', text: 'Ready.', originalBytes: 6, hash: 'status', cursor: null },
    prompt: { state: 'ready', text: '# Brief', originalBytes: 7, hash: 'prompt', cursor: null, continuationUrl: null },
    timeline: { state: 'ready', events: [], cursor: null, continuationUrl: null },
  };
}

interface Traffic { analysis: string[]; moves: number }

async function mockApplication(page: Page): Promise<Traffic> {
  const traffic: Traffic = { analysis: [], moves: 0 };
  page.on('request', request => {
    const { pathname } = new URL(request.url());
    if (/\/token-usage\/analysis(\/|$)/.test(pathname)) traffic.analysis.push(pathname);
  });
  await page.clock.setFixedTime(new Date(NOW));
  await page.addInitScript(() => localStorage.setItem('atp.studio.tabs.v1', JSON.stringify({
    v: 1, tabs: [{ kind: 'board', projectName: '__all__' }], activeKey: 'board:__all__',
  })));
  await page.route('**/api/**', route => json(route, []));
  await mockConnectedHub(page);
  await stubMockedStudioSession(page, { workspaces: true, projectName: PROJECT, storagePath: WATCH_PATH });
  await page.route('**/api/environment**', route => json(route, { isDev: false, devTools: {} }));
  await page.route('**/api/watch-paths**', route => json(route, [
    { name: PROJECT, path: WATCH_PATH, rootPath: WATCH_PATH, repositoryPath: WATCH_PATH },
  ]));
  await page.route('**/api/operator/coding-capacity**', route => json(route, { projects: [] }));
  await page.route('**/api/cli/usage**', route => json(route, { items: [] }));
  await page.route('**/api/usage/cockpit**', route => json(route, {}, 503));
  await page.route('**/api/cli/quota**', route => json(route, { at: NOW, snapshots: [] }));
  await page.route('**/api/projects/*/workbenches**', route => json(route, { items: [] }));
  await page.route('**/api/projects/*/milestones**', route => json(route, {
    milestones: [], days: [], summary: { openCourseCorrections: [], teamMemberDecisions: 0, ownerDecisions: 0, codeChangeByArea: [] },
  }));
  // Another card runs in the project, so a Run button is disabled with a long reason.
  await page.route(/\/api\/v1\/studio\/runner\/status(\?|$)/, route => json(route, {
    projects: { [PROJECT]: { activeJobId: 'demo-77' } },
  }));
  await page.route('**/api/tasks', route => json(route, CARDS));
  const lane = (state: string) => CARDS.filter(c => c.state === state);
  await page.route('**/api/v1/studio/board**', route => json(route, {
    backlog: [], preparation: [], orchestratorPrep: [], ready: lane('2-ready'), progress: lane('3-progress'),
    failedPickup: [], codeNotComplete: [], autoReview: [], humanReview: lane('5-human-review'),
    escalated: lane('5e-escalated'), completed: lane('6-completed'), archive: [],
  }));
  await page.route('**/api/tasks/acceptance-readiness**', route => json(route, {
    checkedAtUtc: NOW, counts: {},
    // The dry run agrees with the server once the server has refused the card.
    items: [readinessItem(REVIEW.id, traffic.moves ? 'review-concerns' : 'ready', {
      taskKey: String(REVIEW['taskKey']), key: REVIEW.key, projectName: PROJECT,
      ...(traffic.moves ? { concern: CONCERN, reason: `The requirement-fit review returned concerns: ${CONCERN}` } : {}) })],
  }));
  for (const c of CARDS) await mockCard(page, c);
  await page.route(/\/tasks\/[^/]+\/move(\?|$)/, route => {
    traffic.moves++;
    return json(route, { error: REFUSAL, code: 'completion-content-gap' }, 409);
  });
  return traffic;
}

async function mockCard(page: Page, c: Card): Promise<void> {
  const at = `**/api/tasks/${c.id}`;
  await page.route(new RegExp(`/api/(?:v1/projects/[^/]+/)?tasks/(?:${c.id}|${c.key})(\\?|$)`), route => json(route, {
    info: c, promptMarkdown: '# Brief', statusMarkdown: 'Ready.', log: [], promptHistory: [], reviewEvidence: [],
  }));
  await page.route(new RegExp(`/api/tasks/(?:${c.id}|${c.key})/core(\\?|$)`), route => json(route, core(c)));
  await page.route(`${at}/details/**`, route => {
    const url = new URL(route.request().url());
    const name = url.pathname.split('/').at(-1) ?? '';
    const data: Record<string, unknown> = {
      documents: { name: url.searchParams.get('name'), markdown: 'Ready.', summaryState: null },
      usage: { tokenSummary: null, lastUsage: null, contextUsage: null },
      review: { reviewProjection: null, evidence: null },
      history: { promptHistory: [], titleHistory: [], log: [] },
      git: { mergeSignal: null, integration: c['integration'] ?? null, publishSignal: null, testEvidence: null,
        commit: c['commit'], commits: [], provenance: null },
      overview: { decision: null, planningSpawn: null, conceptDossier: null, olderBriefDelivery: null,
        relatedWikiPages: [], creationSource: 'operator', completionClaim: null, parkedBlocker: null,
        needsInput: c['needsInput'] ?? null, waitsOn: null, acceptanceAttemptGap: null,
        references: { dependsOn: [], relatedTo: [], blockedBy: [], supersedes: [] } },
    };
    return json(route, { id: c.id, taskKey: c['taskKey'], projectId: PROJECT, attemptId: null, coreVersion: '1',
      resource: name, version: 'v1', computedAt: NOW, state: 'ready', data: data[name] ?? {}, reason: null });
  });
  await page.route(`${at}/runs**`, route => json(route, { runCount: 0, firstStartedAt: null, lastActivityAt: null,
    hasActiveRun: false, runs: [], promptEntries: [], refinements: [], runnerEvents: [] }));
  await page.route(`${at}/session-events**`, route => json(route, { events: [], sessionChain: [] }));
  await page.route(`${at}/plan**`, route => json(route, { hasPlan: false, source: null, snapshotCount: 0,
    activeItemId: null, items: [], unassignedSubActions: [] }));
  await page.route(`${at}/pipeline**`, route => json(route, {
    pipeline: { id: 'fixture', displayName: 'Fixture', version: 1, pre: [], core: [], post: [], allSteps: [] },
    execution: null, executions: [], config: {}, cost: null }));
  await page.route(`${at}/artifacts**`, route => json(route, { files: [] }));
  await page.route(`${at}/pictures?**`, route => json(route, { error: 'offline' }, 503));
  await page.route(`${at}/code-review/list**`, route => json(route, { entries: [] }));
  await page.route(`${at}/provenance**`, route => json(route, { branch: null, base: null, transitions: [],
    merge: null, landedState: 'on-branch-only', ladder: null, commits: [] }));
  await page.route(`${at}/quality-studio**`, route => json(route, { state: 'not-registered', repositoryId: null,
    currentHead: null, rounds: [], landedSha: null, landedBaseSha: null, landedPatchEqualsReviewedPatch: null }));
}

async function openCard(page: Page, c: Card, width: number): Promise<void> {
  await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
  await page.goto(`/#/tasks/${c.key}`, { waitUntil: 'domcontentloaded', timeout: 60_000 });
  await expect(page.getByTestId('task-header-key')).toContainText(c.key, { timeout: 30_000 });
  await expect(page.getByTestId('card-figures')).toBeVisible({ timeout: 15_000 });
  await dismissDevErrorDialog(page);
  await page.evaluate(() => document.fonts.ready);
}

async function picture(page: Page, view: string, width: number): Promise<void> {
  if (!RESULTS) return;
  mkdirSync(path.join(RESULTS, view), { recursive: true });
  await page.mouse.move(0, 0);
  for (const theme of THEMES) {
    await setSettledTheme(page, theme);
    await page.screenshot({ path: path.join(RESULTS, view, `${STAGE}-${width}-${theme}.png`), animations: 'disabled' });
  }
}

/** Text lines of the head: every visible control and text, grouped by its vertical centre. */
function headRows(page: Page): Promise<{ centres: number[]; overflow: number; clipped: string[]; covered: string[] }> {
  return page.getByTestId('task-header').evaluate(head => {
    const bounds = head.getBoundingClientRect();
    const items = [...head.querySelectorAll<HTMLElement>(
      'button, h1, [data-testid="acceptance-refusal"], [data-testid="task-header-run-disabled-reason"], [data-testid="task-header-key"], [data-testid="task-header-project"]')]
      .filter(item => item.checkVisibility() && item.getBoundingClientRect().width > 0 && !item.closest('dialog'));
    const centres: number[] = [];
    for (const item of items) {
      const box = item.getBoundingClientRect();
      const centre = box.top + box.height / 2;
      if (!centres.some(known => Math.abs(known - centre) < 8)) centres.push(centre);
    }
    return {
      centres, overflow: head.scrollWidth - head.clientWidth,
      clipped: items.filter(item => item.tagName === 'BUTTON' && item.getBoundingClientRect().right > bounds.right + 1)
        .map(item => item.textContent?.trim() ?? ''),
      covered: items.flatMap((item, index) => items.slice(index + 1)
        .filter(other => !item.contains(other) && !other.contains(item))
        .filter(other => {
          const a = item.getBoundingClientRect();
          const b = other.getBoundingClientRect();
          return Math.min(a.right, b.right) - Math.max(a.left, b.left) > 1
            && Math.min(a.bottom, b.bottom) - Math.max(a.top, b.top) > 1;
        })
        .map(other => `${item.textContent?.trim()} / ${other.textContent?.trim()}`)),
    };
  });
}

/** Free space between the visible content of neighbouring tabs. */
function tabGaps(page: Page): Promise<number[]> {
  return page.getByRole('tablist', { name: 'Task panes' }).getByRole('tab').evaluateAll(tabs => {
    const content = tabs.map(tab => {
      const range = document.createRange();
      range.selectNodeContents(tab);
      return range.getBoundingClientRect();
    });
    return content.slice(1).map((box, index) => box.left - content[index].right);
  });
}

/** Words of the panel labels that a line break splits. */
function brokenWords(page: Page, selector: string): Promise<string[]> {
  return page.locator(selector).evaluateAll(roots => {
    const broken: string[] = [];
    for (const root of roots) {
      const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
      for (let node = walker.nextNode(); node; node = walker.nextNode()) {
        for (const match of (node.textContent ?? '').matchAll(/\S+/g)) {
          const range = document.createRange();
          range.setStart(node, match.index);
          range.setEnd(node, match.index + match[0].length);
          const lines = new Set([...range.getClientRects()].filter(box => box.width > 0).map(box => Math.round(box.top)));
          if (lines.size > 1) broken.push(match[0]);
        }
      }
    }
    return broken;
  });
}

async function expectFrame(page: Page, width: number): Promise<void> {
  if (!CHECKED) return;
  expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0);
  const rows = await headRows(page);
  expect(rows.overflow, 'the head has no sideways overflow').toBeLessThanOrEqual(0);
  expect(rows.clipped, 'no control leaves the head').toEqual([]);
  expect(rows.covered, 'no control or text covers another').toEqual([]);
  if (width >= 1024) expect(rows.centres, 'the head has two rows').toHaveLength(2);
  const gaps = await tabGaps(page);
  expect(gaps.length).toBeGreaterThanOrEqual(9);
  expect(Math.max(...gaps) - Math.min(...gaps), `equal gaps between tabs: ${gaps.join(', ')}`).toBeLessThanOrEqual(1);
}

test.describe('Frame of the card page (AGT-5859)', () => {
  test.use({ serviceWorkers: 'block', reducedMotion: 'reduce' });

  for (const width of WIDTHS) {
    test(`the head, the tabs and the status panels keep their shape at ${width} px`, async ({ page }) => {
      test.setTimeout(180_000);
      await mockApplication(page);

      await openCard(page, HELD, width);
      const live = page.getByTestId('task-live-status');
      await expect(live.getByTestId('pickup-hold')).toBeVisible();
      await expectFrame(page, width);
      if (CHECKED) {
        expect(await brokenWords(page, '[data-testid="task-live-status"]')).toEqual([]);
        await expect(live.getByTestId('pickup-hold')).toHaveCSS('border-top-width', '0px');
      }
      await picture(page, 'held', width);

      await openCard(page, WAITING, width);
      await expect(page.getByTestId('task-header-run')).toBeDisabled();
      await expectFrame(page, width);
      if (CHECKED) expect(await brokenWords(page, '[data-testid="task-live-status"]')).toEqual([]);
      await picture(page, 'run-blocked', width);

      await openCard(page, ESCALATED, width);
      const question = page.getByTestId('needs-input-question');
      await expect(question).toBeVisible();
      await expectFrame(page, width);
      if (CHECKED) await expect(question).toHaveCSS('border-top-width', '0px');
      await question.scrollIntoViewIfNeeded();
      await picture(page, 'question', width);

      await openCard(page, PENDING, width);
      await expect(page.getByTestId('acceptance-refusal')).toBeVisible({ timeout: 15_000 });
      await expectFrame(page, width);
      await picture(page, 'accept-held', width);

      await openCard(page, DONE, width);
      await expectFrame(page, width);
      await openPane(page, 'pictures');
      const alert = page.getByTestId('pane-pictures').getByRole('alert');
      if (CHECKED) {
        await expect(alert).toBeVisible();
        const edges = await page.getByTestId('pane-pictures').evaluate(panel => [
          panel.querySelector('[role="alert"] p')!, panel.querySelector('button')!,
        ].map(element => {
          const style = getComputedStyle(element);
          const inset = element.tagName === 'BUTTON' ? 0 : parseFloat(style.paddingLeft);
          return Math.round(element.getBoundingClientRect().left + inset);
        }));
        expect(new Set(edges).size, `one left edge: ${edges.join(', ')}`).toBe(1);
      } else {
        await expect(page.getByText('The pictures could not be read.')).toBeVisible();
      }
      await expectFrame(page, width);
      await picture(page, 'pictures-error', width);
    });

    test(`a refused Accept is shown without covering the head at ${width} px`, async ({ page }) => {
      test.setTimeout(120_000);
      const traffic = await mockApplication(page);
      await openCard(page, REVIEW, width);
      const accept = page.getByTestId('studio-triage-action-mark-done');
      await expect(accept).toBeEnabled({ timeout: 15_000 });
      await expectFrame(page, width);
      await accept.click();
      await expect.poll(() => traffic.moves).toBe(1);
      await expect(page.getByTestId('acceptance-refusal').first()).toBeVisible({ timeout: 15_000 });
      await expect(page.getByTestId('acceptance-refusal-form')).toBeVisible();
      await expectFrame(page, width);
      if (CHECKED && width === 390) {
        await expect(page.getByTestId('task-move-refusal')).toHaveCount(0);
        await expect(page.getByTestId('notification-stack-below-toolbar').locator('[data-testid^="notification-warning"]')).toHaveCount(0);
        await expect(page.getByTestId('acceptance-refusal')).toHaveCount(1);
        for (const id of ['task-header-back', 'task-chat', 'studio-triage-overflow-btn', 'task-pane-tab-overview']) {
          const reachable = await page.getByTestId(id).evaluate(element => {
            const box = element.getBoundingClientRect();
            return element.contains(document.elementFromPoint(box.left + box.width / 2, box.top + box.height / 2));
          });
          expect(reachable, `${id} is not covered`).toBe(true);
        }
      }
      await picture(page, 'refused', width);
      if (CHECKED && width === 390) {
        await page.getByTestId('acceptance-refusal-cancel').click();
        await expect(page.getByTestId('acceptance-refusal-form')).toHaveCount(0);
        await expect(page.getByTestId('acceptance-refusal-action')).toHaveText('Review again');
        await expect(page.getByTestId('acceptance-refusal-override')).toHaveText('Accept with a reason…');
      }
    });
  }

  test('a count that appears later moves the next tabs by its own width only', async ({ page }) => {
    test.skip(!CHECKED);
    await mockApplication(page);
    let release = (): void => undefined;
    const counted = new Promise<void>(resolve => { release = resolve; });
    await page.route(`**/api/tasks/${DONE.id}/pictures?**`, async route => { await counted; await json(route, { scenes:
      Array.from({ length: 24 }, (_, index) => ({ id: `shot-${index}`, title: `Shot ${index}`, description: null, pictures: [{ path: `results/shot-${index}.png`, url: 'data:,',
        stage: 'after', device: 'desktop', viewWidth: 1440, theme: 'light', width: 1440, height: 900, sizeBytes: 1, seen: 'yes', takenAt: NOW, attempt: 1, source: 'real', marks: [] }] })) }); });
    await openCard(page, DONE, 1440);
    const left = (id: string) => page.getByTestId(`task-pane-tab-${id}`).evaluate(tab => tab.getBoundingClientRect().left);
    // Selected first: the selected label is bolder, and only the count is measured here.
    await openPane(page, 'pictures');
    await expect(page.getByTestId('task-pane-tab-pictures-badge')).toHaveCount(0);
    const before = { pictures: await left('pictures'), team: await left('team'), related: await left('related') };
    release();
    const badge = page.getByTestId('task-pane-tab-pictures-badge');
    await expect(badge).toBeVisible();
    const own = await badge.evaluate(element => element.closest('.pane-tab__count')!.getBoundingClientRect().width);
    expect(await left('pictures') - before.pictures).toBeCloseTo(0, 0);
    expect(await left('team') - before.team).toBeLessThanOrEqual(own + 0.5);
    expect(await left('related') - before.related).toBeLessThanOrEqual(own + 0.5);
  });

  test('a card opened from the board starts on Overview, also after another card was open on Cost', async ({ page }) => {
    test.skip(!CHECKED);
    await mockApplication(page);
    await openCard(page, DONE, 1440);
    await openPane(page, 'cost');
    await page.getByTestId('task-header-back').click();
    await page.getByTestId('task-card').filter({ hasText: String(ESCALATED['title']) })
      .getByRole('heading').click();
    await expect(page.getByTestId('task-header-key')).toContainText(ESCALATED.key);
    await expect(page.getByTestId('task-pane-tab-overview')).toHaveAttribute('aria-selected', 'true');
  });

  test('Overview asks for no usage analysis, the state is no link and Tests shows no count', async ({ page }) => {
    test.skip(!CHECKED);
    const traffic = await mockApplication(page);
    await openCard(page, DONE, 1440);
    await page.waitForLoadState('networkidle');
    expect(traffic.analysis).toEqual([]);
    await expect(page.getByTestId('task-pane-tab-tests-badge')).toHaveCount(0);
    await expect(page.getByTestId('card-now')).toBeVisible();
    await expect(page.getByTestId('card-now').getByRole('link')).toHaveCount(0);
    // The recorder sees the address, so the empty list above means no request.
    await page.evaluate(() => fetch('/api/projects/demo/token-usage/analysis/cards/probe'));
    expect(traffic.analysis).toEqual(['/api/projects/demo/token-usage/analysis/cards/probe']);
    await openPane(page, 'cost');
    await expect(page.getByTestId('chat-compose-model')).toBeVisible();
  });
});
