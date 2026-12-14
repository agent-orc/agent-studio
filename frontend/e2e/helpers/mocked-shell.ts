/**
 * Boot stubs for specs that mock the whole backend with a catch-all
 * `**\/api/**` route (AGT-5019).
 *
 * The Increment 3 shell always mounts the Studio header and runs the
 * first-run launch, so a catch-all that answers every GET with `[]` shows the
 * sign-in gate (the auth status is not an authenticated session) or opens
 * Workspace settings on First run (the registry lists no project). Call this
 * AFTER the spec's catch-all route: Playwright uses the last registered match.
 */
import type { Page, Route } from '@playwright/test';

function json(route: Route, body: unknown): Promise<void> {
  return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) });
}

/** Answer the auth status as a signed-in local session and register one project in the registry. */
export async function stubMockedStudioSession(page: Page, projectName = 'Fixture Project', storagePath = '/tmp/fixture-project'): Promise<void> {
  const session = { profile: 'local', bootstrapRequired: false, authenticated: true, user: null };
  await page.route('**/api/v1/studio/auth/status', route => json(route, session));
  await page.route('**/api/auth/status', route => json(route, session));
  await page.route(/\/api\/v1\/projects(?:\?[^/]*)?$/, route => {
    if (route.request().method() !== 'GET') return route.fallback();
    return json(route, [{
      id: 'PROJ-001', displayName: projectName, shortCode: 'FIX', workspaceId: 'ws-default', color: null,
      cliDefault: null, modelDefault: null, sortOrder: 0, storageLocation: storagePath,
      repositoryPath: storagePath, rootPath: storagePath, repositoryUrl: null, sourceType: 'local-folder',
      urls: [], archived: false, createdAt: '2026-01-01T00:00:00Z', // fixed-date: registry fixture
    }]);
  });
}
