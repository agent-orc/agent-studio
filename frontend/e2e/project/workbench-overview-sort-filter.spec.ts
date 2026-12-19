import { expect, test, type Page, type Route, type TestInfo } from '@playwright/test';
import * as fs from 'node:fs';
import * as path from 'node:path';
import { setTheme } from '../helpers/theme';
import { serverDocumentState } from '../../src/app/models/testing/document-lifecycle.fixtures';
import type { WorkbenchStatus } from '../../src/app/models/project-docs.model';
import { openProjectDirectory, openDocumentsList } from '../helpers/studio-nav';
import { stubMockedStudioSession } from '../helpers/mocked-shell';

const PROJECT = 'Dossier Demo';
const PROJECT_ID = 'project-dossier-demo';
const OTHER_PROJECT = 'Other Project';
const WATCH_PATH = '/fixtures/dossier-demo';
const NOW = '2026-10-16T12:00:00Z';
const CREATED_AT_UTC: Record<string, string> = {
  'decision-four': '2026-10-15T11:00:00Z',
  'decision-one': '2026-10-16T10:00:00Z',
  'active-new': '2026-10-10T08:00:00Z',
  tracking: '2026-09-25T08:00:00Z',
  archived: '2026-08-07T08:00:00Z',
};

test.use({ serviceWorkers: 'block' });

const EMPTY_GROUPED = {
  backlog: [], preparation: [], orchestratorPrep: [],
  ready: [], progress: [], failedPickup: [], codeNotComplete: [],
  review: [], autoReview: [], humanReview: [], escalated: [],
  completed: [], archive: [],
};

const items = [
  dossier('decision-four', 'DDA-4', 'Decision routing', 'decision-pending', '2026-08-08T08:00:00Z', 4),
  dossier('decision-one', 'DDA-1', 'Release boundary', 'decision-pending', '2026-08-10T08:00:00Z', 1),
  dossier('active-new', 'DDA-9', 'Active delivery', 'active', '2026-08-11T08:00:00Z'),
  dossier('tracking', 'DDA-7', 'Tracked delivery', 'decided', '2026-08-09T08:00:00Z'),
  dossier('archived', 'DDA-2', 'Discarded direction', 'archived', '2026-08-07T08:00:00Z'),
  dossier('other-active', 'OTH-3', 'Other project delivery', 'active', '2026-08-06T08:00:00Z', 0, OTHER_PROJECT),
];

function dossier(
  id: string,
  key: string,
  title: string,
  status: string,
  updatedAtUtc: string,
  openDecisionCount = 0,
  projectName = PROJECT,
) {
  return {
    projectName,
    workbench: {
      id,
      key,
      title,
      summary: `${title} summary for the overview proof.`,
      status,
      phase: status === 'active' ? 'Testing' : null,
      updatedAtUtc,
      createdAtUtc: CREATED_AT_UTC[id] ?? null,
      entryPath: `docs/operations/${id}/index.html`,
      valid: true,
      error: null,
      sourceTaskKeys: [],
      tags: id === 'decision-one' ? ['decision-b'] : id === 'decision-four' ? ['decision-a'] : [],
      openDecisionCount,
      review: id === 'decision-one' ? {
        verdict: 'partially-superseded',
        supersededBy: ['DDA-W51'],
        reviewedAt: '2026-09-09T10:00:00Z',
        reviewedBy: 'AGT-2784',
        note: 'The delivery boundary remains current.',
      } : null,
      reviewDue: id === 'archived',
      ...serverDocumentState(status as WorkbenchStatus),
    },
  };
}

function json(route: Route, body: unknown) {
  return route.fulfill({
    status: 200,
    contentType: 'application/json',
    body: JSON.stringify(body),
  });
}

function evidencePath(testInfo: TestInfo, fileName: string): string {
  const resultRoot = process.env['JOB_RESULTS_DIR']?.trim();
  const directory = resultRoot ? path.resolve(resultRoot) : testInfo.outputDir;
  fs.mkdirSync(directory, { recursive: true });
  return path.join(directory, fileName);
}

async function applyPreDeliveryCardLayout(page: Page): Promise<void> {
  await page.addStyleTag({ content: `
    .workbench-overview__row {
      grid-template-columns: minmax(0, 1fr) auto !important;
      align-items: center !important;
      gap: var(--studio-spacing-4) var(--studio-spacing-6) !important;
    }
    .workbench-overview__row-main { display: block !important; }
    .workbench-overview__meta { margin-top: var(--studio-spacing-2) !important; }
    .workbench-overview__references > span:first-child,
    app-copyable-task-key { display: none !important; }
    .workbench-overview__excerpt {
      display: block !important;
      max-width: 76ch !important;
      margin-top: var(--studio-spacing-2) !important;
      overflow: visible !important;
      -webkit-line-clamp: unset !important;
    }
    .workbench-overview__footer { display: none !important; }
  ` });
  await page.locator('[data-testid^="workbench-overview-item-"]').evaluateAll(rows => {
    for (const row of rows) {
      const actions = row.querySelector('[data-testid^="workbench-overview-actions-"]');
      if (actions) row.append(actions);
    }
  });
}

async function installMocks(page: Page): Promise<void> {
  await page.route('**/healthz', route => route.fulfill({ status: 200, body: 'Healthy' }));
  await page.route('**/api/**', route => json(route, []));
  await stubMockedStudioSession(page);
  await page.route('**/api/v1/studio/auth/status', route => json(route, {
    profile: 'local', bootstrapRequired: false, authenticated: true, user: null,
  }));
  await page.route('**/api/v1/management/credential-inventory', route => json(route, {
    generatedAt: NOW, items: [],
  }));
  await page.route('**/api/watch-paths', route => json(route, [
    { name: PROJECT, path: WATCH_PATH, rootPath: WATCH_PATH, repositoryPath: WATCH_PATH },
  ]));
  await page.route('**/api/v1/workspaces**', route => json(route, [{
    id: 'workspace-dossier-demo',
    displayName: 'Dossier evidence',
    sortOrder: 0,
    isDefault: true,
    projects: [{
      id: PROJECT_ID,
      displayName: PROJECT,
      shortCode: 'DDA',
      workspaceId: 'workspace-dossier-demo',
      storageLocation: WATCH_PATH,
      sortOrder: 0,
      archived: false,
      urls: [],
    }],
  }]));
  await page.route('**/api/workspaces/workspace-dossier-demo/quota/admission', route => json(route, {
    workspaceId: 'workspace-dossier-demo',
    workspace: {
      projectId: null, project: null, status: 'ok', message: null,
      overrideActive: false, codingAllowed: true, hostingAllowed: true, limited: false,
    },
    projects: [],
  }));
  await page.route('**/api/environment**', route => json(route, {
    isDev: false,
    devTools: { updateStableEnabled: false, deleteE2EJobsEnabled: false },
  }));
  await page.route('**/api/v1/studio/runner/status**', route => json(route, { projects: {} }));
  await page.route('**/api/cli/quota**', route => json(route, {
    at: '2026-08-11T10:00:00Z', snapshots: [], ttlSeconds: 600,
  }));
  await page.route('**/api/cli/usage**', route => json(route, {
    at: '2026-08-11T10:00:00Z', sessions: [],
  }));
  await page.route('**/api/usage/cockpit**', route => route.fulfill({
    status: 503, contentType: 'text/plain', body: 'Unavailable',
  }));
  await page.route(/\/api\/cli\/[^/]+\/models(?:\?.*)?$/, route => json(route, {
    models: [], source: 'dossier-overview-evidence',
  }));
  await page.route('**/api/crash-recovery/pending**', route => json(route, { pending: [] }));
  await page.route('**/api/projects/*/milestones**', route => json(route, {
    milestones: [], days: [], summary: {
      unreadCount: 0, openCourseCorrections: [], autonomyShare: null,
      teamMemberDecisions: 0, ownerDecisions: 0, codeChangeByArea: [],
    },
  }));
  await page.route('**/api/tasks/archive**', route => json(route, {
    items: [], total: 0, offset: 0, limit: 50,
  }));
  await page.route('**/api/v1/studio/board**', route => json(route, EMPTY_GROUPED));
  await page.route('**/api/tasks', route => json(route, []));
  await page.route('**/api/tags', route => json(route, [
    { id: 'decision-a', label: 'Decision', color: '#888', description: '', kind: 'facet' },
    { id: 'decision-b', label: 'Decision', color: '#777', description: '', kind: 'facet' },
  ]));
  await page.route(/\/api\/projects\/[^/]+\/workbenches(?:\?.*)?$/, route => {
    const projectItems = items.filter(item => item.projectName === PROJECT).map(item => item.workbench);
    return json(route, {
      projectName: PROJECT,
      includesHistory: true,
      count: projectItems.length,
      items: projectItems,
    });
  });
  await page.route(/\/api\/workbenches(?:\?.*)?$/, route => {
    const requestedProject = new URL(route.request().url()).searchParams.get('project');
    const overviewItems = requestedProject
      ? items.filter(item => item.projectName === requestedProject)
      : items;
    return json(route, {
      projectName: requestedProject,
      count: overviewItems.length,
      currentCount: overviewItems.filter(item => !['archived', 'documented'].includes(item.workbench.status)).length,
      historyCount: overviewItems.filter(item => ['archived', 'documented'].includes(item.workbench.status)).length,
      items: overviewItems,
    });
  });
}

test('Dossier sort and live filter share URL and session state across both overview scopes', async ({ page }, testInfo) => {
  test.setTimeout(90_000);
  await page.clock.setFixedTime(new Date(NOW));
  await installMocks(page);
  await page.goto('/');
  await page.addStyleTag({ content: '[data-testid="offline-banner"] { display: none !important; }' });
  await openDocumentsList(page);
  await expect(page.getByTestId('workbench-overview')).toBeVisible();
  await expect(page.getByTestId('workbench-overview-sort-select')).toBeVisible();

  const pending = page.getByTestId('workbench-overview-decision-pending')
    .locator('[data-testid^="workbench-overview-item-"]');
  await expect(pending.nth(0)).toHaveAttribute('data-testid', `workbench-overview-item-${PROJECT}-decision-four`);
  await expect(pending.nth(1)).toHaveAttribute('data-testid', `workbench-overview-item-${PROJECT}-decision-one`);

  for (const key of ['status', 'updatedAt', 'createdAt', 'project', 'key', 'openDecisions', 'reviewAge']) {
    const select = page.getByTestId('workbench-overview-sort-select');
    await select.selectOption(key);
    await expect(select).toHaveValue(key);
  }

  const createdFilter = page.getByTestId('workbench-overview-created-filter');
  for (const [preset, count] of [['24h', 1], ['7d', 3], ['30d', 4], ['all', 6]] as const) {
    await createdFilter.selectOption(preset);
    await expect(page.locator('[data-testid^="workbench-overview-item-"]')).toHaveCount(count);
  }
  await createdFilter.selectOption('30d');
  const sortSelect = page.getByTestId('workbench-overview-sort-select');
  await sortSelect.selectOption('createdAt');
  await expect(pending.nth(0)).toHaveAttribute('data-testid', `workbench-overview-item-${PROJECT}-decision-one`);
  await expect(pending.nth(1)).toHaveAttribute('data-testid', `workbench-overview-item-${PROJECT}-decision-four`);
  await page.getByTestId('workbench-overview-sort-direction').click();
  await expect(pending.nth(0)).toHaveAttribute('data-testid', `workbench-overview-item-${PROJECT}-decision-four`);
  await expect.poll(() => decodeURIComponent(new URL(page.url()).hash))
    .toContain('created=30d&sort=createdAt&dir=asc');
  await page.reload();
  await expect(createdFilter).toHaveValue('30d');
  await expect(sortSelect).toHaveValue('createdAt');
  await createdFilter.selectOption('all');

  const tagInput = page.getByTestId('workbench-overview-controls').getByTestId('shared-facet-filter');
  await expect(page.locator('#dossier-tag-options option')).toHaveCount(2);
  await tagInput.fill('Decision (2 of 2, decision-b)');
  await expect(page.getByTestId(`workbench-overview-item-${PROJECT}-decision-one`)).toBeVisible();
  await expect(page.getByTestId(`workbench-overview-item-${PROJECT}-decision-four`)).toHaveCount(0);
  await tagInput.fill('');

  const reviewFilter = page.getByTestId('workbench-overview-review-filter');
  await reviewFilter.selectOption('never-reviewed');
  await expect(page.getByTestId(`workbench-overview-item-${PROJECT}-decision-one`)).toHaveCount(0);
  await reviewFilter.selectOption('partially-superseded');
  await expect(page.locator('[data-testid^="workbench-overview-item-"]')).toHaveCount(1);
  await page.getByTestId('workbench-review-tag').hover();
  await expect(page.getByTestId('workbench-review-tooltip')).toContainText('Review age:');
  await expect(page.getByTestId('workbench-review-tooltip').getByRole('link', { name: 'DDA-W51' })).toBeVisible();
  await reviewFilter.selectOption('all');

  const decisionSort = page.getByTestId('workbench-overview-sort-select');
  await decisionSort.selectOption('openDecisions');
  const direction = page.getByTestId('workbench-overview-sort-direction');
  await expect(direction).toHaveAttribute('aria-label', /descending/i);
  await direction.click();
  await expect(direction).toHaveAttribute('aria-label', /ascending/i);
  await direction.click();
  await expect(direction).toHaveAttribute('aria-label', /descending/i);

  await page.getByTestId('workbench-overview-filter').fill('Proposed');
  await expect(page.locator('[data-testid^="workbench-overview-item-"]')).toHaveCount(2);
  await expect(page.getByTestId('workbench-overview-current-count')).toHaveText('2 in work');
  await expect.poll(() => decodeURIComponent(new URL(page.url()).hash))
    .toContain('dossier=q=Proposed&sort=openDecisions&dir=desc');

  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.screenshot({
      path: evidencePath(testInfo, `dossier-overview-central-sort-filter-${theme}--mocked.png`),
      fullPage: true,
    });
  }

  await page.reload();
  await expect(page.getByTestId('workbench-overview-filter')).toHaveValue('Proposed');
  await expect(decisionSort).toHaveValue('openDecisions');

  const projectRoute = `/#/projects/${PROJECT_ID}/workbenches?view=list`;
  await openProjectDirectory(page);
  const projectRow = page.getByTestId(`studio-explorer-project-${PROJECT}`);
  if (await projectRow.getAttribute('aria-expanded') === 'false') await projectRow.click();
  await page.getByTestId(`studio-explorer-project-workbenches-${PROJECT}`).click();
  await page.getByRole('group', { name: 'Documents view' }).getByRole('button', { name: 'List' }).click();
  await expect(page.getByTestId('workbench-overview-scope')).toHaveText(PROJECT);
  const orchestratorClose = page.locator(
    'app-orchestrator-side-sheet.is-open [data-testid="sidesheet-close"]',
  );
  if (await orchestratorClose.isVisible()) await orchestratorClose.click();
  for (const size of [{ width: 1440, height: 900 }, { width: 1920, height: 1080 }]) {
    await page.setViewportSize(size);
    const panelTop = await page.getByTestId('workbench-overview').evaluate(element => element.getBoundingClientRect().top);
    const groupTop = await page.getByTestId('workbench-overview-decision-pending')
      .evaluate(element => element.getBoundingClientRect().top);
    expect(groupTop - panelTop).toBeLessThanOrEqual(140);
    await page.screenshot({
      path: evidencePath(testInfo, `dossier-toolbar-${size.width}x${size.height}.png`),
    });
    if (size.width === 1920) {
      const rows = await page.getByTestId('workbench-overview-controls').evaluate(element =>
        [...element.children].map(child => child.getBoundingClientRect().top)
          .sort((a, b) => a - b).reduce<number[]>((starts, top) => {
            if (!starts.length || top - starts[starts.length - 1] > 16) starts.push(top);
            return starts;
          }, []).length);
      expect(rows).toBe(1);
    }
  }
  await page.setViewportSize({ width: 1280, height: 900 });
  const rowsAt1280 = await page.getByTestId('workbench-overview-controls').evaluate(element =>
    [...element.children].map(child => child.getBoundingClientRect().top)
      .sort((a, b) => a - b).reduce<number[]>((starts, top) => {
        if (!starts.length || top - starts[starts.length - 1] > 16) starts.push(top);
        return starts;
      }, []).length);
  expect(rowsAt1280).toBeLessThanOrEqual(2);
  await page.setViewportSize({ width: 375, height: 812 });
  const toolbarOverflow = await page.getByTestId('workbench-overview-controls')
    .evaluate(element => element.scrollWidth - element.clientWidth);
  expect(toolbarOverflow).toBeLessThanOrEqual(0);
  await page.setViewportSize({ width: 1440, height: 900 });
  await expect(page.getByTestId('workbench-overview-filter')).toHaveValue('');
  await page.getByTestId('workbench-overview-filter').fill('DDA-');
  const movementSort = page.getByTestId('workbench-overview-sort-select');
  await movementSort.selectOption('updatedAt');
  await page.getByTestId('workbench-overview-sort-direction').click();
  await expect(page.getByTestId('workbench-overview-sort-direction')).toHaveAttribute('aria-label', /ascending/i);

  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.screenshot({
      path: evidencePath(testInfo, `dossier-overview-project-sort-filter-${theme}--mocked.png`),
      fullPage: true,
    });
  }

  await page.goto(projectRoute);
  await expect(page.getByTestId('workbench-overview-filter')).toHaveValue('DDA-');
  await expect(page.getByTestId('workbench-overview-sort-select')).toHaveValue('updatedAt');
  await expect.poll(() => decodeURIComponent(new URL(page.url()).hash))
    .toContain('dossier=q=DDA-&sort=updatedAt&dir=asc');

  await page.getByTestId('workbench-overview-reset').click();
  await expect(page.getByTestId('workbench-overview-filter')).toHaveValue('');
  await expect(page).toHaveURL(new RegExp(`${PROJECT_ID}/workbenches[?]view=list$`, 'i'));
  await expect(pending.nth(0)).toHaveAttribute('data-testid', `workbench-overview-item-${PROJECT}-decision-four`);
});

test('collapsing pending decisions brings the active Dossiers into the first viewport and persists', async ({ page }, testInfo) => {
  await installMocks(page);
  const crowdedItems = [
    ...Array.from({ length: 10 }, (_, index) => dossier(
      `decision-${index}`,
      `DDA-${index + 20}`,
      `Pending decision ${index + 1}`,
      'decision-pending',
      `2026-08-${String(index + 1).padStart(2, '0')}T08:00:00Z`,
      1,
    )),
    dossier('active-first-viewport', 'DDA-99', 'Active Dossier in view', 'active', '2026-08-11T08:00:00Z'),
  ];
  await page.route(/\/api\/workbenches(?:\?.*)?$/, route => json(route, {
    projectName: PROJECT,
    count: crowdedItems.length,
    currentCount: crowdedItems.length,
    historyCount: 0,
    items: crowdedItems,
  }));
  await page.setViewportSize({ width: 1280, height: 720 });
  await page.goto('/');
  await page.evaluate(key => localStorage.removeItem(key),
    `dossier-overview:${PROJECT_ID}:needs-decision`);
  await page.addStyleTag({ content: '[data-testid="offline-banner"] { display: none !important; }' });
  await openProjectDirectory(page);
  const projectRow = page.getByTestId(`studio-explorer-project-${PROJECT}`);
  await expect(projectRow).toBeVisible();
  if (await projectRow.getAttribute('aria-expanded') === 'false') await projectRow.click();
  await page.getByTestId(`studio-explorer-project-workbenches-${PROJECT}`).click();
  await page.getByRole('group', { name: 'Documents view' }).getByRole('button', { name: 'List' }).click();
  await expect(page.getByTestId('workbench-overview-scope')).toHaveText(PROJECT);

  const decisionHeader = page.getByTestId('workbench-overview-decision-toggle');
  const activeList = page.getByTestId('workbench-overview-active-list');
  await expect(decisionHeader).toHaveAttribute('aria-expanded', 'true');
  await decisionHeader.click();
  await expect(decisionHeader).toHaveAttribute('aria-expanded', 'false');
  await expect(page.locator('#workbench-overview-decision-list')).toHaveCount(0);
  await expect(activeList).toBeInViewport();
  expect(await activeList.evaluate(element => element.getBoundingClientRect().top < window.innerHeight)).toBe(true);

  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.screenshot({
      path: evidencePath(testInfo, `dossier-overview-collapsed-decisions-${theme}--mocked.png`),
      fullPage: true,
    });
  }

  await page.reload();
  await expect(decisionHeader).toHaveAttribute('aria-expanded', 'false');
  await expect(activeList).toBeInViewport();
});

test('Dossier cards keep long and short summaries readable across widths and themes', async ({ page }, testInfo) => {
  test.setTimeout(90_000);
  const phase = process.env['DOSSIER_EVIDENCE_PHASE'] === 'before' ? 'before' : 'after';
  await installMocks(page);
  const longSummary = Array.from({ length: 21 }, (_, index) =>
    `Isolation checkpoint ${index + 1} keeps preparation, execution, recovery, and operator evidence connected.`
  ).join(' ');
  const visualItems = [
    {
      ...dossier('isolated-execution', 'AGT-W51', 'Isolated execution', 'decision-pending', '2026-09-12T12:00:00Z', 3),
      workbench: {
        ...dossier('isolated-execution', 'AGT-W51', 'Isolated execution', 'decision-pending', '2026-09-12T12:00:00Z', 3).workbench,
        summary: longSummary,
        relatedTaskKeys: ['AGT-2783', 'AGT-2778', 'AGT-404'],
      },
    },
    {
      ...dossier('supply-chain', 'AGT-W48', 'Supply-chain boundary', 'active', '2026-09-12T11:00:00Z'),
      workbench: {
        ...dossier('supply-chain', 'AGT-W48', 'Supply-chain boundary', 'active', '2026-09-12T11:00:00Z').workbench,
        summary: 'Build inputs remain explicit, reviewable, and recoverable.',
      },
    },
  ];
  await page.route('**/api/tasks/reference-status', route => json(route, {
    items: [
      {
        key: 'AGT-2783', exists: true, taskKey: 'Agent Studio::agt-2783',
        title: 'Dossiers list visual improvement round', lane: '3-progress',
        projectId: PROJECT_ID, projectName: PROJECT, projectColor: '#6c8cff', merge: null, reviewGrade: null,
      },
      {
        key: 'AGT-2778', exists: true, taskKey: 'Agent Studio::agt-2778',
        title: 'Runner isolation review', lane: '5-human-review',
        projectId: PROJECT_ID, projectName: PROJECT, projectColor: '#6c8cff', merge: null, reviewGrade: 'A',
      },
      {
        key: 'AGT-404', exists: false, taskKey: null, title: null, lane: null,
        projectId: PROJECT_ID, projectName: PROJECT, projectColor: '#6c8cff', merge: null, reviewGrade: null,
      },
    ],
  }));
  await page.route(/\/api\/workbenches(?:\?.*)?$/, route => json(route, {
    projectName: PROJECT,
    count: visualItems.length,
    currentCount: visualItems.length,
    historyCount: 0,
    items: visualItems,
  }));
  await page.route(
    `**/api/projects/${encodeURIComponent(PROJECT)}/workbenches/isolated-execution`,
    route => json(route, {
      workbench: {
        ...visualItems[0].workbench,
        decision: null,
        documentation: null,
      },
      html: '<!doctype html><html><body><main><h1>Isolated execution</h1><section data-decision-id="route" data-decision-kind="single"><span data-option-id="direct">Direct</span></section></main></body></html>',
      branch: 'task/agt-2783',
      revision: 'agt2783evidence',
      workingTreeModified: false,
      fingerprint: 'a'.repeat(64),
    }),
  );
  await page.route(
    `**/api/projects/${encodeURIComponent(PROJECT)}/workbenches/AGT-W51/references`,
    route => json(route, {
      projectName: PROJECT,
      workbenchKey: 'AGT-W51',
      workbenchId: 'isolated-execution',
      legacyTaskKeys: [],
      items: [],
    }),
  );

  for (const width of [1536, 900]) {
    await page.setViewportSize({ width, height: 1100 });
    await page.goto('/');
    await page.addStyleTag({ content: '[data-testid="offline-banner"] { display: none !important; }' });
    await openDocumentsList(page);
    const longCard = page.getByTestId(`workbench-overview-item-${PROJECT}-isolated-execution`);
    await expect(longCard).toBeVisible();
    if (phase === 'before') {
      await applyPreDeliveryCardLayout(page);
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await page.screenshot({
          path: evidencePath(
            testInfo,
            `agt-2783--dossier-cards--before--${width}px--${theme}--composite.png`,
          ),
          fullPage: true,
        });
      }
      continue;
    }
    await expect(longCard.getByTestId(`workbench-overview-key-${PROJECT}-isolated-execution`))
      .toContainText('AGT-W51');
    await expect(longCard.getByText('Linked cards:')).toBeVisible();
    const toggle = longCard.getByTestId(`workbench-overview-excerpt-toggle-${PROJECT}-isolated-execution`);
    await expect(toggle).toHaveText('Show more');
    await expect(page.getByTestId(`workbench-overview-excerpt-toggle-${PROJECT}-supply-chain`)).toHaveCount(0);
    const excerptId = 'workbench-overview-excerpt-Dossier-Demo-isolated-execution';
    const excerpt = page.locator(`#${excerptId}`);
    await expect(excerpt).toHaveCSS('-webkit-line-clamp', '8');
    const actionRow = longCard.getByTestId(`workbench-overview-actions-${PROJECT}-isolated-execution`);
    expect(await actionRow.evaluate((actions, excerptId) => {
      const summary = document.getElementById(excerptId as string);
      return !!summary && actions.getBoundingClientRect().top >= summary.getBoundingClientRect().bottom;
    }, excerptId)).toBe(true);

    await toggle.click();
    await expect(toggle).toHaveText('Show less');
    await expect(excerpt).toHaveClass(/workbench-overview__excerpt--expanded/);
    await toggle.click();
    const linkedCard = page.getByTestId(`workbench-overview-task-${PROJECT}-isolated-execution-AGT-2783`);
    await linkedCard.hover();
    const linkedTooltip = page.getByTestId(
      `workbench-overview-task-${PROJECT}-isolated-execution-AGT-2783-tooltip`,
    );
    await expect(linkedTooltip)
      .toContainText('Key: AGT-2783\nTitle: Dossiers list visual improvement round\nLane: In Progress\nState:');
    if (width === 1536) {
      await setTheme(page, 'light');
      await page.screenshot({
        path: evidencePath(testInfo, 'agt-2783--linked-card-tooltip--1536px--light--mocked.png'),
        fullPage: true,
      });
    }
    await page.mouse.move(width - 16, 96);
    await expect(linkedTooltip).toHaveCount(0);
    if (width === 1536) {
      const reviewButton = longCard.getByTestId(
        `workbench-overview-open-${PROJECT}-isolated-execution`,
      );
      await reviewButton.click();
      await expect(page.getByTestId('workbench-viewer')).toBeVisible();
      await expect(page.getByTestId('workbench-inline-decision-action')).toBeVisible();
      // Back returns to the workspace-wide Dossier overview.
      await page.goBack();
    }

    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.screenshot({
        path: evidencePath(
          testInfo,
          `agt-2783--dossier-cards--${phase}--${width}px--${theme}--mocked.png`,
        ),
        fullPage: true,
      });
    }
  }

  if (phase === 'before') return;

  await page.setViewportSize({ width: 720, height: 900 });
  await page.goto('/');
  await page.addStyleTag({ content: '[data-testid="offline-banner"] { display: none !important; }' });
  await openDocumentsList(page);
  const narrowActions = page.getByTestId(
    `workbench-overview-actions-${PROJECT}-isolated-execution`,
  );
  expect(await narrowActions.evaluate(actions =>
    getComputedStyle(actions.parentElement as HTMLElement).flexDirection
  )).toBe('column');
});
