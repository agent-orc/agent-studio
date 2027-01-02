import { expect, type Locator } from '@playwright/test';
import { join } from 'node:path';
import { dismissDevErrorDialog, setSettledTheme } from './theme';

// A native disabled control cannot take focus. The hint on its wrapper can.
async function hintAnchor(control: Locator): Promise<Locator> {
  return await control.isDisabled() ? control.locator('..') : control;
}

export async function readStudioHint(target: Locator): Promise<string> {
  const page = target.page();
  const anchor = await hintAnchor(target);
  await anchor.hover();
  const hint = page.getByRole('tooltip');
  await expect(hint).toBeVisible();
  const text = await hint.innerText();
  await page.mouse.move(0, 0);
  await expect(hint).toHaveCount(0);
  return text;
}

export async function checkStudioHint(target: Locator, text: string, view?: string) {
  const page = target.page();
  const results = process.env['JOB_RESULTS_DIR'];
  await expect(target).toBeVisible();
  const anchor = await hintAnchor(target);
  for (const theme of ['light', 'dark'] as const) {
    await dismissDevErrorDialog(page);
    await setSettledTheme(page, theme);
    await page.mouse.move(0, 0);
    await target.hover();
    await expect(target).not.toHaveAttribute('title');
    await expect(anchor).not.toHaveAttribute('title');
    const overlay = page.getByRole('tooltip');
    await expect(overlay).toHaveText(text);
    if (results && view) {
      await page.screenshot({ path: join(results, view, `after-${page.viewportSize()!.width}-${theme}.png`) });
    }
    await page.mouse.move(0, 0);
    await expect(overlay).toHaveCount(0);
    await anchor.focus();
    await expect(anchor).toBeFocused();
    await expect(overlay).toHaveText(text);
    await anchor.blur();
    await expect(overlay).toHaveCount(0);
  }
}
