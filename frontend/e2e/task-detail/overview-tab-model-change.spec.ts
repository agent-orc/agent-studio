import { test, expect } from '@playwright/test';
import { api } from '../helpers/api';
import { createJob, getJob } from '../helpers/jobs';

/**
 * Regression spec for the operator complaint:
 *
 *   "Auf dem Overview vom Task-Detail kann ich das Modell nicht aendern.
 *    Der Dialog geht zwar auf, aber ich kann es nicht setzen."
 *
 * The Cost tab renders the same model selector as the chat
 * composer. The badge's Done button must drive the canonical
 * `PUT /api/tasks/{id}/model` round-trip via the Cost ->
 * task-detail event forwarding chain, AND the rendered
 * badge text must reflect the new model after the parent re-fetches
 * the detail (no manual reload required).
 */

interface WatchPath { path: string; name?: string }

async function pickWatchPath(): Promise<string> {
  const paths = await api<WatchPath[]>('/api/watch-paths');
  if (!paths.length) throw new Error('No watch paths configured');
  return paths[0].path;
}

async function deleteJob(id: string, watchPath: string): Promise<void> {
  try {
    await api(`/api/tasks/${encodeURIComponent(id)}?watchPath=${encodeURIComponent(watchPath)}`, {
      method: 'DELETE',
    });
  } catch { /* best-effort cleanup */ }
}

test.describe('Related tab model picker', () => {
  test('clicking a model in the Related picker persists immediately', async ({ page }, testInfo) => {
    // Operator expectation, per the bug report: "Klick anderes Modell ->
    // Overview zeigt neuen Wert + reload bestaetigt". The picker must
    // auto-commit on model click when no CLI change is pending - no Done
    // click required. The atomic-Done flow is reserved for CLI switches.
    const watchPath = await pickWatchPath();
    const job = await createJob({
      title: `overview-model-change-${Date.now()}`,
      watchPath,
      cliType: 'claude',
      agent: 'claude',
      model: 'claude-opus-4-7',
      promptMarkdown: '# overview model change',
      targetState: '2-ready',
    });

    try {
      // Reproduce the short viewport from the clipping report. The picker is
      // taller than the space above the Overview trigger and must stay inside
      // the viewport by flipping or constraining its height.
      await page.setViewportSize({ width: 1280, height: 420 });

      // Wait for the response (not just the request) so the backend has
      // actually written the new model before we poll for it.
      const modelPutResponsePromise = page.waitForResponse((res) =>
        res.request().method() === 'PUT' &&
        /\/api\/(?:jobs|tasks)\/.+\/model(\?|$)/.test(res.url()),
      );

      await page.goto(`/?job=${encodeURIComponent(job.id)}&watchPath=${encodeURIComponent(watchPath)}`);
      await page.getByTestId('studio-triage-overflow-btn').click();
      await page.getByTestId('studio-triage-overflow-item-change-model').click();
      await expect(page.getByTestId('task-pane-tab-cost')).toHaveAttribute('aria-selected', 'true');

      // Scope to the agent settings on Cost so we don't accidentally
      // grab the chat-composer badge that lives in the protocol pane.
      const agentBadge = page.getByTestId('overview-agent').getByTestId('chat-compose-model');
      await expect(agentBadge).toBeVisible({ timeout: 10_000 });
      const modelName = page.getByTestId('overview-agent').getByTestId('card-model-name');
      await expect(modelName).toContainText(/opus[\s-]+4[.-]7/i);


      const picker = page.getByTestId('chat-model-picker');
      await expect(picker).toBeVisible({ timeout: 5_000 });

      await expect.poll(async () => {
        const box = await picker.boundingBox();
        return box ? box.y + box.height : Infinity;
      }).toBeLessThanOrEqual(page.viewportSize()!.height - 7);
      const triggerBox = await agentBadge.boundingBox();
      const pickerBox = await picker.boundingBox();
      expect(triggerBox).not.toBeNull();
      expect(pickerBox).not.toBeNull();
      const naturalPickerHeight = await picker.evaluate((element) => element.scrollHeight);
      expect(naturalPickerHeight, 'fixture must not fit above the trigger').toBeGreaterThan(
        triggerBox!.y - 14,
      );
      expect(pickerBox!.y, 'picker top stays inside the viewport').toBeGreaterThanOrEqual(7);
      expect(
        pickerBox!.y + pickerBox!.height,
        'picker bottom stays inside the viewport',
      ).toBeLessThanOrEqual(page.viewportSize()!.height - 7);

      await testInfo.attach('overview-model-picker-short-viewport.png', {
        body: await page.screenshot({ fullPage: false }),
        contentType: 'image/png',
      });

      // Click a different model. Auto-commit fires; picker closes.
      const sonnetPill = page
        .getByTestId('chat-model-picker-model-claude-sonnet-4-6');
      await expect(sonnetPill).toBeVisible();
      await sonnetPill.click();
      await expect(picker).toBeHidden({ timeout: 5_000 });

      // PUT round-trip completes successfully (200) before we check the
      // persisted state. Without this gate the GET races the PUT and may
      // see the pre-change snapshot.
      const res = await modelPutResponsePromise;
      expect(res.url()).toContain(`/api/tasks/${encodeURIComponent(job.id)}/model`);
      expect(res.status()).toBe(200);

      // Related badge re-renders to the new model. The operator-visible
      // bit: the open Related tab updates without a manual reload.
      await expect(modelName).toContainText(/sonnet[\s-]+4[.-]6/i, { timeout: 10_000 });

      // And the backend actually persisted it.
      const persisted = await getJob(job.id, watchPath);
      expect(persisted.model).toBe('claude-sonnet-4-6');
    } finally {
      await deleteJob(job.id, watchPath);
    }
  });

  test('Delivered tasks show the recorded agent selection without reopening the picker', async ({ page }, testInfo) => {
    const watchPath = await pickWatchPath();
    const job = await createJob({
      title: `overview-model-readonly-${Date.now()}`,
      watchPath,
      cliType: 'codex',
      agent: 'codex',
      model: 'gpt-5.6-sol',
      mode: 'concept',
      requiresIntegration: false,
      promptMarkdown: '# delivered model is read-only',
      targetState: '2-ready',
    });

    try {
      await api(`/api/tasks/${encodeURIComponent(job.id)}/concept-dossier?watchPath=${encodeURIComponent(watchPath)}`, {
        method: 'POST',
        body: JSON.stringify({ noDossierNeeded: true, reason: 'Code-free model selection fixture.' }),
      });
      await api(`/api/tasks/${encodeURIComponent(job.id)}/move?watchPath=${encodeURIComponent(watchPath)}`, {
        method: 'POST',
        body: JSON.stringify({ targetState: '6-completed', operatorOverride: true, reason: 'Read-only model selection fixture.' }),
      });
      const configWrites: string[] = [];
      page.on('request', (request) => {
        if (
          request.method() === 'PUT'
          && /\/api\/(?:jobs|tasks)\/.+\/(?:cli-type|model|thinking-level)(\?|$)/.test(request.url())
        ) {
          configWrites.push(request.url());
        }
      });

      await page.goto(`/?job=${encodeURIComponent(job.id)}&watchPath=${encodeURIComponent(watchPath)}`);
      await page.getByTestId('task-pane-tab-cost').click();
      const agentBadge = page.getByTestId('overview-agent').getByTestId('chat-compose-model');
      await expect(agentBadge).toBeVisible({ timeout: 10_000 });
      await expect(page.getByTestId('overview-agent').getByTestId('card-model-name')).toContainText(/5\.6[\s-]sol/i);
      await expect(agentBadge).toBeDisabled();

      // Native click() on a disabled button is a no-op. This mirrors the
      // operator interaction while still allowing the negative assertion.
      await agentBadge.evaluate((button: HTMLButtonElement) => button.click());
      await expect(page.getByTestId('chat-model-picker')).toHaveCount(0);
      expect(configWrites).toEqual([]);

      await testInfo.attach('overview-delivered-agent-readonly.png', {
        body: await page.screenshot({ fullPage: false }),
        contentType: 'image/png',
      });
    } finally {
      await deleteJob(job.id, watchPath);
    }
  });
});
