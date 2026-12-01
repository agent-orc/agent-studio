import { expect, type Locator, type Page } from '@playwright/test';

// These fixtures serve their API data locally. Complete the Studio handshake
// so the disconnected banner cannot intercept touches over the header.
export async function connectStudio(page: Page) {
  await page.route('**/hubs/v1/studio/negotiate**', route => route.fulfill({ json: {
    negotiateVersion: 1, connectionId: 'fixture', connectionToken: 'fixture',
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }],
  } }));
  await page.routeWebSocket('**/hubs/v1/studio**', socket => {
    socket.onMessage(message => {
      if (typeof message !== 'string') return;
      if (message.includes('"protocol":"json"')) socket.send('{}\u001e');
      if (message.includes('"type":6')) socket.send('{"type":6}\u001e');
    });
  });
}

export const edges = ['top', 'right', 'bottom', 'left'] as const;

export async function targetBox(target: Locator, minWidth: number, minHeight: number) {
  await expect(target).toBeInViewport();
  const box = await target.boundingBox();
  expect(box, await target.getAttribute('data-testid')).not.toBeNull();
  expect(box!.width).toBeGreaterThanOrEqual(minWidth);
  expect(box!.height).toBeGreaterThanOrEqual(minHeight);
  return box!;
}

export async function tapEdge(target: Locator, edge: typeof edges[number]) {
  await target.scrollIntoViewIfNeeded();
  const point = await target.evaluate((element, side) => {
    const box = element.getBoundingClientRect();
    const x = side === 'left' ? box.left + 2 : side === 'right' ? box.right - 2 : box.left + box.width / 2;
    const y = side === 'top' ? box.top + 2 : side === 'bottom' ? box.bottom - 2 : box.top + box.height / 2;
    return { x, y, hitsTarget: element.contains(document.elementFromPoint(x, y)) };
  }, edge);
  expect(point.hitsTarget, edge + ' edge of ' + await target.getAttribute('data-testid')).toBe(true);
  await target.page().touchscreen.tap(point.x, point.y);
}

export async function expectKeyboardRing(target: Locator) {
  await target.focus();
  await target.press('Shift+Tab');
  await target.page().keyboard.press('Tab');
  await expect(target).toBeFocused();
  await expect(target).toHaveCSS('outline-style', 'solid');
  expect(await target.evaluate(el => parseFloat(getComputedStyle(el).outlineWidth))).toBeGreaterThanOrEqual(1);
}
