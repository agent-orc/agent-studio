import { expect, test } from '../fixtures/dev-backend';
import type { Page, TestInfo } from '@playwright/test';
import * as fs from 'node:fs';
import * as path from 'node:path';
import { setTheme } from '../helpers/theme';
import { openProjectDirectory, viewTitle } from '../helpers/studio-nav';

interface CatalogueItem {
  id: string;
  key?: string | null;
  title: string;
  status: 'draft' | 'active' | 'decision-pending' | 'decided' | 'documented' | 'archived' | 'invalid';
  /** The stored state's English label from the backend's document lifecycle map (AGT-4766). */
  stateLabel?: string | null;
  entryPath: string;
  openDecisionCount?: number;
}

interface Catalogue {
  projectName: string;
  items: CatalogueItem[];
}

function evidencePath(testInfo: TestInfo, fileName: string): string {
  const configured = process.env['JOB_RESULTS_DIR']?.trim();
  if (!configured) return testInfo.outputPath(fileName);
  fs.mkdirSync(configured, { recursive: true });
  return path.join(configured, fileName);
}

async function closeOrchestratorIfOpen(page: Page): Promise<void> {
  const close = page.locator('app-orchestrator-side-sheet [data-testid="sidesheet-close"]');
  if (await close.isVisible()) await close.click({ force: true });
}

test('Dossier navigation focuses one catalogue path, persists disclosures, and collapses all', async ({
  page,
  devBackend,
}, testInfo) => {
  test.setTimeout(180_000);
  const paths = await (await fetch(`${devBackend.baseUrl}/api/watch-paths`)).json() as { name: string }[];
  let catalogue: Catalogue | null = null;
  for (const candidate of paths) {
    const response = await fetch(
      `${devBackend.baseUrl}/api/projects/${encodeURIComponent(candidate.name)}/workbenches?history=true`,
    );
    if (!response.ok) continue;
    const value = await response.json() as Catalogue;
    if (value.items.some(item => item.entryPath.replace(/\\/g, '/') ===
      'docs/operations/admin-design-guideline/index.html')) {
      catalogue = value;
      break;
    }
  }
  expect(catalogue, 'expected the Workbench catalogue to own the living Style Guide').not.toBeNull();
  const styleGuide = catalogue!.items.find(item => item.entryPath.replace(/\\/g, '/') ===
    'docs/operations/admin-design-guideline/index.html')!;
  const pending = catalogue!.items.find(item => item.status === 'decision-pending' && item.id !== styleGuide.id);
  const implementation = catalogue!.items.find(item => item.status === 'active' || item.status === 'decided');
  expect(pending, 'expected a decision-pending Dossier fixture').toBeTruthy();
  expect(implementation, 'expected an in-implementation Dossier fixture').toBeTruthy();
  const acceptedImplementation = {
    ...implementation!,
    status: 'decided' as const,
    phase: 'shaping',
    openDecisionCount: 0,
    decision: null,
    recordedResponses: [
      { decisionId: 'route', kind: 'single', selectedOptionIds: ['direct'] },
      { decisionId: 'density', kind: 'single', selectedOptionIds: ['compact'] },
      { decisionId: 'proof', kind: 'confirm', selectedOptionIds: ['capture'] },
    ],
  };
  catalogue!.items = catalogue!.items.map(item =>
    item.id === implementation!.id ? acceptedImplementation : item);

  await page.route('**/api/crash-recovery/pending', route => route.fulfill({
    status: 200,
    contentType: 'application/json',
    body: JSON.stringify({ pending: [] }),
  }));
  await page.route('**/api/v1/studio/auth/status', route => route.fulfill({
    status: 200,
    contentType: 'application/json',
    body: JSON.stringify({
      profile: 'local', bootstrapRequired: false, authenticated: true, user: null,
    }),
  }));
  await page.route('**/api/projects/**/workbenches/*', async route => {
    if (!route.request().url().split('?')[0].endsWith(`/${encodeURIComponent(implementation!.id)}`)) {
      await route.continue();
      return;
    }
    await route.fulfill({ status: 200, contentType: 'application/json', json: {
      workbench: acceptedImplementation,
      html: `<main><h1>Dossier fixture</h1>
        <section data-decision-id="route" data-decision-kind="single"><strong>Route</strong>
          <span data-option-id="direct">Direct</span></section>
        <section data-decision-id="density" data-decision-kind="single"><strong>Density</strong>
          <span data-option-id="compact">Compact</span></section>
        <section data-decision-id="proof" data-decision-kind="confirm"><strong>Proof</strong>
          <span data-option-id="capture">Capture</span></section></main>`,
      branch: null,
      revision: null,
      workingTreeModified: false,
      fingerprint: null,
      cards: {
        projectName: catalogue!.projectName,
        dossierKey: implementation!.key ?? null,
        dossierPath: implementation!.entryPath,
        implementationSlices: 3,
        completedSlices: 1,
        cards: [
          { key: 'AGT-3203', id: 'done', title: 'Completed delivery slice',
            lane: '6-completed', state: 'completed', environments: ['production'],
            section: '§3', decision: null, implementationIndex: 0 },
          { key: 'AGT-3204', id: 'doing', title: 'Dossier cards and grouping',
            lane: '3-progress', state: 'running', environments: ['staging'],
            section: '§4', decision: 'NV-D2', implementationIndex: 1 },
        ],
      },
    } });
  });
  await page.route(/\/api\/projects\/[^/]+\/workbenches(?:\?.*)?$/, async route => {
    await route.fulfill({ status: 200, contentType: 'application/json', json: catalogue });
  });
  await page.goto('/', { waitUntil: 'domcontentloaded' });
  await page.evaluate(() => {
    localStorage.removeItem('atp.studio.explorerSections');
    localStorage.removeItem('atp.studio.explorer.expanded');
    sessionStorage.removeItem('atp.studio.explorer.workbenches.state.v2');
  });
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.reload({ waitUntil: 'domcontentloaded' });
  await closeOrchestratorIfOpen(page);
  // The workspace tree is the Projects page of the Increment 3 shell (AGT-5019).
  const tree = await openProjectDirectory(page);

  const projectRow = page.locator('[data-testid^="studio-explorer-project-row-"]').first();
  await expect(projectRow).toBeVisible({ timeout: 20_000 });
  const projectName = (await projectRow.getAttribute('data-testid'))!
    .replace('studio-explorer-project-row-', '');

  const project = page.getByTestId(`studio-explorer-project-${projectName}`);
  await expect(project).toBeVisible({ timeout: 20_000 });
  if (await project.getAttribute('aria-expanded') === 'false') await project.click();

  const dossiers = page.getByTestId(`studio-explorer-project-workbenches-${projectName}`);
  const styleGuideRow = page.getByTestId(`studio-explorer-project-style-guide-${projectName}`);
  await expect(dossiers).toBeVisible();
  await expect(styleGuideRow).toBeVisible({ timeout: 20_000 });
  await expect(styleGuideRow).toContainText('Style Guide');
  if (styleGuide.key) {
    await expect(styleGuideRow).not.toContainText(styleGuide.key);
  }

  const dossierCount = catalogue!.items.filter(item => item.id !== styleGuide.id).length;
  await expect(dossiers).toHaveAttribute('aria-label', `Documents, ${dossierCount} documents`);

  // The row itself opens the Documents overview; its chevron expands it in place.
  if (await dossiers.getAttribute('aria-expanded') === 'false') {
    await page.getByRole('button', { name: 'Expand Documents' }).click();
  }
  const needsDecision = page.getByTestId(
    `studio-explorer-workbench-group-${projectName}-needs-decision`);
  const inImplementation = page.getByTestId(
    `studio-explorer-workbench-group-${projectName}-in-implementation`);
  const history = page.getByTestId(`studio-explorer-workbench-history-${projectName}`);
  await expect(needsDecision).toHaveAttribute('aria-expanded', 'true');
  await expect(inImplementation).toHaveAttribute('aria-expanded', 'true');
  if (await history.getAttribute('aria-expanded') === 'true') await history.click();
  await expect(history).toHaveAttribute('aria-expanded', 'false');
  await expect(page.getByTestId(`studio-explorer-workbench-status-${projectName}-${pending!.id}`))
    .toHaveAttribute('data-status', 'decision-pending');

  const pendingRow = page.getByTestId(`studio-explorer-workbench-${projectName}-${pending!.id}`);
  const pendingBox = await pendingRow.boundingBox();
  expect(pendingBox?.height).toBe(32);
  const needsDecisionBox = await needsDecision.boundingBox();
  expect(needsDecisionBox?.height).toBe(32);
  const groupChevronBox = await page.getByRole('button', { name: 'Collapse Needs a decision' }).boundingBox();
  const pendingGlyphBox = await page.getByTestId(
    `studio-explorer-workbench-${projectName}-${pending!.id}-glyph`,
  ).boundingBox();
  expect(groupChevronBox).toBeTruthy();
  expect(pendingGlyphBox).toBeTruthy();
  expect(Math.abs(groupChevronBox!.x - pendingGlyphBox!.x)).toBeLessThanOrEqual(1);
  expect(await pendingRow.evaluate(row => getComputedStyle(row).whiteSpace)).toBe('nowrap');
  await pendingRow.hover();
  const pendingTooltip = page.getByTestId(
    `studio-explorer-workbench-tooltip-${projectName}-${pending!.id}`,
  );
  await expect(pendingTooltip).toContainText(pending!.title);
  if (pending!.key) await expect(pendingTooltip).toContainText(pending!.key);
  expect(pending!.stateLabel, 'the backend labels every valid document state').toBeTruthy();
  await expect(pendingTooltip).toContainText(pending!.stateLabel!);

  const implementationItems = catalogue!.items
    .filter(item => item.status === 'active' || item.status === 'decided');
  const iconPositions: number[] = [];
  for (const item of implementationItems) {
    const row = page.getByTestId(`studio-explorer-workbench-${projectName}-${item.id}`);
    if (!await row.isVisible()) continue;
    const box = await row.boundingBox();
    const iconBox = await page.getByTestId(
      `studio-explorer-workbench-${projectName}-${item.id}-glyph`,
    ).boundingBox();
    expect(box?.height).toBe(32);
    if (iconBox) iconPositions.push(iconBox.x);
  }
  expect(new Set(iconPositions.map(value => Math.round(value))).size).toBe(1);

  const projectNameNode = page.getByTestId(`studio-explorer-project-${projectName}-name`);
  await expect(projectNameNode).toContainText(projectName);
  const projectOverlay = page.getByTestId(`studio-explorer-project-${projectName}-glyph-overlay`);
  await expect(projectOverlay.getByTestId(`studio-explorer-project-auto-pickup-${projectName}`))
    .toHaveCount(1);
  await expect(page.getByTestId(`studio-explorer-project-hub-link-${projectName}`)).toBeHidden();

  await needsDecision.click();
  await expect(needsDecision).toHaveAttribute('aria-expanded', 'false');
  const implementationRow = page.getByTestId(
    `studio-explorer-workbench-${projectName}-${implementation!.id}`);
  await expect(implementationRow).toHaveAttribute('aria-label', new RegExp(acceptedImplementation.stateLabel!));
  await expect(page.getByTestId(`studio-explorer-workbench-status-${projectName}-${implementation!.id}`))
    .toHaveAttribute('data-status', 'decided');
  const rowBox = await implementationRow.boundingBox();
  expect(rowBox?.height).toBe(32);
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await tree.screenshot({ path: evidencePath(testInfo, `workspace-tree-after-narrow-${theme}--real.png`) });
  }

  // The row opens the Dossier as the one view beside the sidebar.
  await implementationRow.click();
  await expect(page.getByTestId('studio-nav-documents')).toHaveAttribute('aria-current', 'page');
  await expect(page.getByTestId('workbench-viewer-status'))
    .toHaveAttribute('aria-label', `Status: ${acceptedImplementation.stateLabel}`);
  await expect(page.getByTestId('workbench-viewer-open-decisions'))
    .toContainText('0 open');
  const inlineDecision = page.getByTestId('workbench-inline-decision-action');
  await expect(inlineDecision.getByTestId('workbench-decision-receipt'))
    .toContainText('3 decision points recorded');
  await expect(inlineDecision.getByTestId('workbench-decision-response-receipt'))
    .toContainText('Direct');
  const cardList = page.getByTestId('dossier-card-list');
  await expect(cardList).toBeVisible();
  await expect(cardList.getByTestId('dossier-slice-progress')).toContainText('1 / 3 implementation slices complete');
  const cardsToggle = cardList.getByTestId('dossier-cards-toggle');
  await expect(cardsToggle).toHaveAttribute('aria-expanded', 'false');
  await expect(cardList.getByTestId('dossier-card-AGT-3204')).toHaveCount(0);
  const toggleBox = await cardsToggle.boundingBox();
  const frameBox = await page.getByTestId('workbench-viewer-frame-shell').boundingBox();
  expect(toggleBox).toBeTruthy();
  expect(frameBox).toBeTruthy();
  expect(frameBox!.y - (toggleBox!.y + toggleBox!.height)).toBeLessThanOrEqual(64);
  await cardsToggle.click();
  await expect(cardsToggle).toHaveAttribute('aria-expanded', 'true');
  await expect(cardList.getByTestId('dossier-card-AGT-3204')).toContainText('Dossier cards and grouping');
  await expect(cardList).toContainText('staging');
  await expect(cardList).toContainText('§4');
  await expect(cardList).toContainText('NV-D2');
  await page.mouse.move(700, 300);

  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await cardList.screenshot({ path: evidencePath(testInfo, `dossier-cards-${theme}.png`) });
    await cardsToggle.click();
    await expect(cardsToggle).toHaveAttribute('aria-expanded', 'false');
    await page.getByTestId('workbench-viewer').screenshot({
      path: evidencePath(testInfo, `dossier-cards-collapsed-${theme}.png`),
    });
    await cardsToggle.click();
  }

  const fullViewport = page.viewportSize()!;
  await page.setViewportSize({ width: 390, height: 844 });
  await setTheme(page, 'light');
  await page.screenshot({ path: evidencePath(testInfo, 'dossier-viewer-390-light.png') });
  await page.setViewportSize(fullViewport);

  // Back on the Projects page the disclosures kept their state.
  await openProjectDirectory(page);
  await expect(needsDecision).toHaveAttribute('aria-expanded', 'false');
  await page.getByRole('button', { name: 'Collapse Documents' }).click();
  await expect(dossiers).toHaveAttribute('aria-expanded', 'false');
  await styleGuideRow.click();
  await expect(viewTitle(page)).toContainText('Style Guide');

  await openProjectDirectory(page);
  await expect(dossiers).toHaveAttribute('aria-expanded', 'false');
  await page.getByTestId('studio-projects-collapse-all').click();
  const workspaceHead = page.getByTestId('studio-explorer-workspace-head');
  await expect(workspaceHead).toHaveAttribute('aria-expanded', 'false');
  await workspaceHead.click();
  await expect(page.locator('[data-testid^="studio-explorer-project-row-"]:visible')).toHaveCount(0);

  await page.reload({ waitUntil: 'domcontentloaded' });
  await closeOrchestratorIfOpen(page);
  await expect(page.getByTestId('studio-projects')).toBeVisible({ timeout: 20_000 });
});
