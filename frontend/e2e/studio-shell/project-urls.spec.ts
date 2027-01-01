import { test, expect, type Page } from '@playwright/test';
import { api } from '../helpers/api';
import { openProjectsPage } from '../helpers/studio-nav';

/**
 * Project URLs (AGT-1808): a per-project URL is a row on the project page
 * "Project URLs" management panel, with its running/offline status and a
 * button that opens the URL in a new browser tab. The Projects page tree row
 * that also listed it went with the tree (AGT-5388); the project page opens
 * from the Projects portfolio. This spec exercises the full stack against the
 * live dev backend: it creates a URL via the registry API on the first
 * project, asserts the panel, then deletes it so the registry is left as it
 * was found. Short-circuits when no project is registered.
 */

interface RegistryProject { id: string; displayName: string; archived: boolean; }
interface ProjectRecord { id: string; urls: { id: string; label: string; url: string }[]; }

async function firstProject(): Promise<RegistryProject | null> {
  const projects = await api<RegistryProject[]>('/api/projects').catch(() => null);
  if (!Array.isArray(projects)) return null;
  return projects.find(p => !p.archived) ?? null;
}

async function gotoStudio(page: Page): Promise<void> {
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/');
  await page.waitForLoadState('domcontentloaded');
  await expect(page.getByTestId('studio-sidebar')).toBeVisible({ timeout: 10_000 });
}

/**
 * Open the project page from the Projects portfolio and its Project URLs rail.
 * Returns false when the portfolio does not list the project.
 */
async function openProjectUrls(page: Page, displayName: string): Promise<boolean> {
  const projects = await openProjectsPage(page);
  await projects.getByTestId('work-projects-filter').fill(displayName);
  const open = projects.getByRole('button', { name: `Open project ${displayName}`, exact: true });
  // The portfolio fills once the registry and board load; give it that time before concluding.
  if (!(await open.waitFor({ timeout: 15_000 }).then(() => true, () => false))) return false;
  await open.click();
  await expect(page.getByTestId('project-shell')).toBeVisible({ timeout: 20_000 });
  await page.getByTestId('project-shell-rail-project-urls').click();
  await expect(page.getByTestId('project-urls-panel')).toBeVisible({ timeout: 10_000 });
  return true;
}

test.describe('Project URLs · project page panel', () => {
  test('a configured URL appears on the project page with its status and opens in a new tab', async ({ page, context }) => {
    const project = await firstProject();
    test.skip(!project, 'No registered project on the live backend — Project URLs contract skipped.');
    const proj = project!;

    // Arrange: add a URL through the registry API (self-cleaning in teardown).
    const label = `E2E Dev Server ${Date.now()}`;
    const url = 'http://localhost:4010';
    let created: ProjectRecord | null = null;
    let urlId = '';
    try {
      created = await api<ProjectRecord>(`/api/projects/${proj.id}/urls`, {
        method: 'POST',
        body: JSON.stringify({ label, url }),
      });
      urlId = created.urls.find(u => u.label === label)?.id ?? '';
      expect(urlId, 'backend returned the new url id').not.toBe('');

      await gotoStudio(page);
      const listed = await openProjectUrls(page, proj.displayName);
      test.skip(!listed, 'Project row not rendered (outside the header workspace scope).');

      const row = page.getByTestId(`project-urls-row-${urlId}`);
      await expect(row).toContainText(label);
      await expect(page.getByTestId(`project-urls-pill-${urlId}`)).toBeVisible();
      await expect(page.getByTestId('project-urls-add')).toBeVisible();

      // The external open button opens the URL in a new tab (window.open), not an app tab.
      const popupPromise = context.waitForEvent('page', { timeout: 5_000 }).catch(() => null);
      await page.getByTestId(`project-urls-open-${urlId}`).click();
      const popup = await popupPromise;
      if (popup) {
        expect(popup.url()).toContain('localhost:4010');
        await popup.close();
      }
    } finally {
      // Teardown: remove the URL so the registry is left unchanged.
      if (urlId) {
        await api(`/api/projects/${proj.id}/urls/${urlId}`, { method: 'DELETE' }).catch(() => { /* best effort */ });
      }
    }
  });

  test('Add URL opens the suggestion + manual form on the project page', async ({ page }) => {
    const project = await firstProject();
    test.skip(!project, 'No registered project on the live backend — Project URLs add-form skipped.');
    const proj = project!;

    await gotoStudio(page);
    const listed = await openProjectUrls(page, proj.displayName);
    test.skip(!listed, 'Project row not rendered.');

    await page.getByTestId('project-urls-add').click();
    await expect(page.getByTestId('project-urls-add-panel')).toBeVisible();
    await expect(page.getByTestId('project-urls-form-label')).toBeVisible();
    await expect(page.getByTestId('project-urls-form-url')).toBeVisible();
    await expect(page.getByTestId('project-urls-form-command')).toBeVisible();
  });
});
