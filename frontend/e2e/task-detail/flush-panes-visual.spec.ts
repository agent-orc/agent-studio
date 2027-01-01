import { test, expect } from '@playwright/test';
import { listJobs } from '../helpers/jobs';
import { api } from '../helpers/api';
import { openPane } from '../helpers/task-panes';

interface JobDetail {
  info: { id: string; watchPath: string };
  statusMarkdown: string | null;
}

async function pickJobWithProtocol(): Promise<JobDetail | null> {
  for (const j of await listJobs()) {
    try {
      const detail = await api<JobDetail>(
        `/api/tasks/${encodeURIComponent(j.id)}?watchPath=${encodeURIComponent(j.watchPath)}`
      );
      if (detail.statusMarkdown && detail.statusMarkdown.length > 10) return detail;
    } catch { /* skip */ }
  }
  return null;
}

/**
 * Pane frame: visual verification.
 *
 * AGT-5021: the Increment 3 task detail frames each pane as one quiet card
 * (a 1 px border and a small radius, as in the prototype) instead of the
 * earlier flush panes. Confirms the Runs pane's two columns carry that one
 * frame and no shadow, and that pane headers stay transparent.
 */
test.describe('Pane frame: one quiet card', () => {
  test('panes have a 1 px border, a small radius and no box-shadow', async ({ page }) => {
    await page.setViewportSize({ width: 1600, height: 1100 });
    const detail = await pickJobWithProtocol();
    if (!detail) {
      test.skip(true, 'No job with status.md found');
      return;
    }

    await page.goto(
      `/?job=${encodeURIComponent(detail.info.id)}&watchPath=${encodeURIComponent(detail.info.watchPath)}`
    );

    await openPane(page, 'runs', 10_000);
    const promptPane = page.getByTestId('pane-prompt');
    const protocolPane = page.getByTestId('pane-protocol');
    await expect(promptPane).toBeVisible({ timeout: 10_000 });
    await expect(protocolPane).toBeVisible();

    // Verify no card chrome on prompt pane
    const promptStyles = await promptPane.evaluate(el => {
      const cs = getComputedStyle(el);
      return {
        border: cs.border,
        borderRadius: cs.borderRadius,
        boxShadow: cs.boxShadow,
        background: cs.background,
      };
    });
    expect(parseFloat(promptStyles.borderRadius)).toBeGreaterThan(0);
    expect(parseFloat(promptStyles.borderRadius)).toBeLessThanOrEqual(12);
    expect(promptStyles.boxShadow).toBe('none');
    expect(promptStyles.border).toMatch(/^1px solid /);

    // Verify no card chrome on protocol pane
    const protocolStyles = await protocolPane.evaluate(el => {
      const cs = getComputedStyle(el);
      return {
        border: cs.border,
        borderRadius: cs.borderRadius,
        boxShadow: cs.boxShadow,
        background: cs.background,
      };
    });
    expect(protocolStyles.borderRadius).toBe(promptStyles.borderRadius);
    expect(protocolStyles.boxShadow).toBe('none');
    expect(protocolStyles.border).toMatch(/^1px solid /);

    // Verify pane headers have transparent background
    const promptHeader = page.getByTestId('pane-prompt-header');
    if (await promptHeader.count() > 0) {
      const headerBg = await promptHeader.evaluate(el => {
        return getComputedStyle(el).backgroundColor;
      });
      // transparent = rgba(0, 0, 0, 0)
      expect(headerBg).toBe('rgba(0, 0, 0, 0)');
    }

    // Screenshot — light theme
    await page.screenshot({
      path: 'test-results/pane-frame-light.png',
      fullPage: false,
    });

    // Dismiss any notification toasts that might block clicks
    for (const dismiss of await page.locator('[data-testid*="notification"] button:has-text("×"), [data-testid*="notification"] button:has-text("Dismiss")').all()) {
      await dismiss.click({ force: true }).catch(() => {});
    }
    await page.waitForTimeout(200);

    // Switch theme for the second screenshot
    const themeToggle = page.getByRole('button', { name: /Switch to/ });
    if (await themeToggle.count() > 0) {
      await themeToggle.first().click({ force: true });
      await page.waitForTimeout(500);
      await page.screenshot({
        path: 'test-results/pane-frame-alt-theme.png',
        fullPage: false,
      });
      // Switch back
      await themeToggle.first().click({ force: true });
    }
  });
});
