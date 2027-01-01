/** Observe the whole navigation, including errors raised before Studio mounts. */
export function watchPage(page) {
  const errors = [];
  const isAsset = request => ['script', 'stylesheet'].includes(request.resourceType());
  page.on('console', message => {
    if (message.type() === 'error') errors.push(message.text());
  });
  page.on('pageerror', error => errors.push(error.message));
  page.on('requestfailed', request => {
    if (isAsset(request)) {
      errors.push(`${request.failure()?.errorText} ${request.url()}`);
    }
  });
  page.on('response', response => {
    if (response.status() >= 400 && isAsset(response.request())) {
      errors.push(`HTTP ${response.status()} ${response.url()}`);
    }
  });

  return async () => {
    const { width, viewport } = await page.evaluate(() => ({
      width: document.documentElement.scrollWidth,
      viewport: window.innerWidth,
    }));
    if (width > viewport) errors.push(`Page width ${width}px exceeds viewport ${viewport}px`);
    if (errors.length) throw new Error(errors.join('\n'));
  };
}
