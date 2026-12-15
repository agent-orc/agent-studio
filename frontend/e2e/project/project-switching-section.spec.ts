import { test, expect } from '@playwright/test';
import { api } from '../helpers/api';
import type { RegistryWorkspaceListItem } from '../../src/app/models/task.model';

interface WatchPath { name: string; path: string }
const slugFor = (name: string) => name.trim().toLowerCase()
  .replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '');

test('project picker keeps Settings when switching projects', async ({ page }) => {
  const paths = await api<WatchPath[]>('/api/watch-paths');
  const first = paths[0];
  expect(first).toBeDefined();
  const second = paths[1] ?? { name: 'Second Fixture Project', path: `${first.path}/second-fixture` };
  await page.route('**/api/watch-paths**', route => route.fulfill({
    status: 200,
    contentType: 'application/json',
    body: JSON.stringify([first, second]),
  }));
  await page.route(/\/api\/v1\/workspaces(?:\?|$)/, async route => {
    const response = await route.fetch();
    const workspaces = await response.json() as RegistryWorkspaceListItem[];
    const workspace = workspaces.find(entry => entry.projects.some(project => project.displayName === first.name));
    const registered = workspace?.projects.find(project => project.displayName === first.name);
    if (workspace && registered && !workspace.projects.some(project => project.displayName === second.name)) {
      workspace.projects.push({ ...registered, id: 'PROJ-900', displayName: second.name, shortCode: 'SECOND',
        storageLocation: second.path });
    }
    await route.fulfill({ response, json: workspaces });
  });
  await page.goto(`/#/projects/${slugFor(first.name)}/settings`);
  await expect(page.getByTestId('project-settings-panel')).toBeVisible();
  await page.getByTestId('studio-project-picker-trigger').click();
  await page.getByTestId(`studio-project-picker-item-${second.name}`).click();
  await expect(page).toHaveURL(new RegExp(`#/projects/${slugFor(second.name)}/settings$`));
  await expect(page.getByTestId('studio-project-picker-trigger')).toContainText(second.name);
  await expect(page.getByTestId('project-settings-panel')).toBeVisible();
});
