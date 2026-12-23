import { test, expect } from '@playwright/test';
import { api } from '../helpers/api';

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
  const registry = await api<{ id: string; projects: { id: string; displayName: string; workspaceId: string; shortCode: string }[] }[]>('/api/v1/workspaces');
  const workspace = registry.find(ws => ws.projects.some(project => project.displayName === first.name))!;
  const firstProject = workspace.projects.find(project => project.displayName === first.name)!;
  let secondProject = registry.flatMap(ws => ws.projects).find(project => project.displayName === second.name);
  if (!secondProject) {
    secondProject = { ...firstProject, id: 'PROJ-999', displayName: second.name, shortCode: 'SF', workspaceId: workspace.id };
    workspace.projects.push(secondProject);
  }
  await page.route('**/api/v1/workspaces**', route => route.fulfill({ json: registry }));
  await page.goto(`/#/projects/${slugFor(first.name)}/settings/repository`);
  await expect(page.getByTestId('project-settings-panel')).toBeVisible();
  await page.getByTestId('studio-project-picker-trigger').click();
  await page.getByTestId(`studio-project-picker-item-${second.name}`).click();
  await expect(page.getByRole('heading', { name: `${secondProject.shortCode} Settings`, exact: true })).toBeVisible();
  await expect(page.getByTestId('project-settings-panel')).toBeVisible();
  await expect(page.getByRole('combobox', { name: 'Project settings topic' })).toHaveValue('settings/repository');
  await expect(page.getByTestId('project-basics-id')).toHaveText(secondProject.id);
});
