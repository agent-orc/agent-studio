/**
 * Boot stubs for specs that mock the whole backend with a catch-all
 * `**\/api/**` route (AGT-5019).
 *
 * The Increment 3 shell always mounts the Studio header and runs the
 * first-run launch, so a catch-all that answers every GET with `[]` shows the
 * sign-in gate (the auth status is not an authenticated session) or opens
 * Workspace settings on First run (the registry lists no project). The header
 * and board actions also read the credential inventory and the workspace quota
 * admission as objects, and the board the shell opens on a fresh boot reads its
 * archive lane as a page, so a `[]` answer there throws in the shell. Call this
 * AFTER the spec's catch-all route: Playwright uses the last registered match,
 * so routes the spec registers afterwards still win.
 */
import type { Page, Route } from '@playwright/test';

function json(route: Route, body: unknown): Promise<void> {
  return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) });
}

/**
 * Which boot answers to stub. A spec whose catch-all already answers the auth
 * status or the project registry itself turns that part off, so its own answer
 * stays in force.
 */
export interface MockedStudioSessionOptions {
  auth?: boolean;
  /** The credential inventory, the workspace quota admission and the board archive page the shell reads. */
  shellReads?: boolean;
  projects?: boolean;
  /** Project Hub URLs resolve projects through the workspace registry. */
  workspaces?: boolean;
  projectName?: string;
  storagePath?: string;
}

/** Answer the auth status as a signed-in local session and register one project in the registry. */
export async function stubMockedStudioSession(page: Page, options: MockedStudioSessionOptions = {}): Promise<void> {
  const { auth = true, shellReads = true, projects = true, workspaces = false,
    projectName = 'Fixture Project', storagePath = '/tmp/fixture-project' } = options;
  if (auth) {
    const session = { profile: 'local', bootstrapRequired: false, authenticated: true, user: null };
    await page.route('**/api/v1/studio/auth/status', route => json(route, session));
    await page.route('**/api/auth/status', route => json(route, session));
  }
  if (shellReads) {
    await page.route('**/api/v1/management/credential-inventory', route => route.request().method() === 'GET'
      ? json(route, { generatedAt: '2026-01-01T00:00:00Z', items: [] }) // fixed-date: inventory fixture
      : route.fallback());
    await page.route('**/api/workspaces/*/quota/admission', route => {
      const workspaceId = decodeURIComponent(new URL(route.request().url()).pathname.split('/')[3] ?? '');
      return json(route, {
        workspaceId,
        workspace: { projectId: null, project: null, status: 'ok', message: null, overrideActive: false,
          codingAllowed: true, hostingAllowed: true, limited: false },
        projects: [],
      });
    });
    await page.route('**/api/tasks/archive**', route => route.request().method() === 'GET'
      ? json(route, { items: [], total: 0 })
      : route.fallback());
  }
  if (!projects) return;
  const project = {
    id: 'PROJ-001', displayName: projectName, shortCode: 'FIX', workspaceId: 'ws-default', color: null,
    cliDefault: null, modelDefault: null, sortOrder: 0, storageLocation: storagePath,
    repositoryPath: storagePath, rootPath: storagePath, repositoryUrl: null, sourceType: 'local-folder',
    urls: [], archived: false, createdAt: '2026-01-01T00:00:00Z', // fixed-date: registry fixture
  };
  await page.route(/\/api\/v1\/projects(?:\?[^/]*)?$/, route => {
    if (route.request().method() !== 'GET') return route.fallback();
    return json(route, [project]);
  });
  if (workspaces) {
    await page.route(/\/api\/v1\/workspaces(?:\?[^/]*)?$/, route => {
      if (route.request().method() !== 'GET') return route.fallback();
      return json(route, [{
        id: project.workspaceId, displayName: 'Workspace', color: null, sortOrder: 0, isDefault: true,
        createdAt: project.createdAt, projects: [project],
      }]);
    });
  }
}

/** A connected hub: without one the app blocks every write after a few seconds. */
export async function mockConnectedHub(page: Page): Promise<void> {
  await page.route('**/hubs/v1/studio/negotiate**', route => route.fulfill({ json: {
    negotiateVersion: 1, connectionId: 'mocked-hub', connectionToken: 'mocked-hub',
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }] } }));
  await page.routeWebSocket('**/hubs/v1/studio**', socket => {
    let keepAlive: ReturnType<typeof setInterval> | undefined;
    socket.onMessage(message => {
      if (typeof message === 'string' && message.includes('"protocol":"json"')) {
        socket.send('{}\u001e');
        keepAlive ??= setInterval(() => socket.send('{"type":6}\u001e'), 5000);
      }
    });
    socket.onClose(() => clearInterval(keepAlive));
  });
}
