import { test, expect } from '@playwright/test';
import { api } from '../helpers/api';
import { openWorkspaceManagement } from '../helpers/studio-nav';

/**
 * Regression spec for the "drag a project onto a workspace to reassign it"
 * flow. The Projects page workspace tree is gone (AGT-5388), so the gesture
 * lives in Settings > Workspaces: a project row is dropped on another
 * workspace row and the action is a single registry reassignment
 * (`PUT /api/projects/{PROJ-NNN}` with `{ workspaceId }`). No job folder is
 * moved on disk (ADR-0048).
 *
 * Backstop: the PUT is observed via a route handler and answered 200 so the
 * spec proves the UI contract (draggable rows, valid-target highlight on the
 * workspace row) without mutating the running registry.
 */

interface RegistryProject {
  id: string;
  displayName: string;
  workspaceId: string;
  storageLocation: string;
  archived: boolean;
}
interface RegistryWorkspace {
  id: string;
  displayName: string;
  projects: RegistryProject[];
}

test.describe('Settings: drag a project onto another workspace', () => {
  test('project rows are draggable, the workspace row highlights, drop reassigns via the registry', async ({ page }) => {
    const workspaces = await api<RegistryWorkspace[]>('/api/workspaces');
    test.skip(!Array.isArray(workspaces) || workspaces.length < 2,
      'Need at least two registry workspaces to test the drag-to-workspace flow.');

    // Pick a non-archived project P living in workspace A, plus any other
    // workspace B to drop it onto.
    let source: { project: RegistryProject; workspace: RegistryWorkspace } | null = null;
    let target: RegistryWorkspace | null = null;
    for (const ws of workspaces) {
      const p = (ws.projects ?? []).find(pr => !pr.archived);
      if (!p) continue;
      const other = workspaces.find(w => w.id !== ws.id);
      if (!other) continue;
      source = { project: p, workspace: ws };
      target = other;
      break;
    }
    test.skip(!source || !target, 'No movable project found across the configured workspaces.');
    const src = source!;
    const dst = target!;

    await page.setViewportSize({ width: 1440, height: 900 });
    await page.goto('/');
    await page.waitForLoadState('domcontentloaded');

    const management = await openWorkspaceManagement(page);

    const sourceRow = management.locator(`[data-testid="settings-project-row"][data-project-id="${src.project.id}"]`);
    await expect(sourceRow).toBeVisible({ timeout: 10_000 });

    const dropZone = management.locator(`[data-testid="settings-workspace-row"][data-workspace-id="${dst.id}"]`);
    await expect(dropZone).toBeVisible({ timeout: 10_000 });

    // Observe the registry reassignment as it leaves the page and answer 200
    // so the running registry is not actually mutated by the test.
    const observed: { projId: string; workspaceId: string }[] = [];
    await page.route('**/api/projects/*', async (route, request) => {
      if (request.method() !== 'PUT') { await route.continue(); return; }
      const url = new URL(request.url());
      const m = /\/api\/projects\/([^/?]+)/.exec(url.pathname);
      const projId = m ? decodeURIComponent(m[1]) : '';
      let workspaceId = '';
      try {
        const body = request.postDataJSON() as { workspaceId?: string } | null;
        workspaceId = body?.workspaceId ?? '';
      } catch { /* ignore */ }
      observed.push({ projId, workspaceId });
      await route.fulfill({ status: 200, contentType: 'application/json', body: '{}' });
    });

    // Angular CDK needs a real pointer sequence: press, pass the drag
    // threshold, then travel to the target before releasing.
    const from = await sourceRow.boundingBox();
    const to = await dropZone.boundingBox();
    expect(from).not.toBeNull();
    expect(to).not.toBeNull();
    await page.mouse.move(from!.x + from!.width / 2, from!.y + from!.height / 2);
    await page.mouse.down();
    await page.mouse.move(from!.x + from!.width / 2 + 12, from!.y + from!.height / 2 + 12, { steps: 3 });
    await page.mouse.move(to!.x + to!.width / 2, to!.y + Math.min(to!.height / 2, 16), { steps: 12 });
    await expect(dropZone).toHaveClass(/drop-target/);
    await page.mouse.up();

    await expect.poll(() => observed.length, { timeout: 5_000 }).toBeGreaterThan(0);
    expect(observed[0].projId).toBe(src.project.id);
    expect(observed[0].workspaceId).toBe(dst.id);

    await page.screenshot({
      path: 'test-results/project-drag-between-workspaces.png',
      fullPage: false,
    });
  });
});
