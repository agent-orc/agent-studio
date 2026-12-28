import { defineConfig } from '@playwright/test';

const port = process.env.PW_QUICK_PORT;
if (!port || !/^\d+$/.test(port) || !process.env.QUICK_OUTPUT_DIR) {
  throw new Error('Run bash scripts/quick-check.sh with QUICK_OUTPUT_DIR set.');
}
const baseURL = `http://127.0.0.1:${port}`;

export default defineConfig({
  testDir: './e2e/quick',
  testMatch: 'quick-pages.spec.ts',
  workers: 1,
  maxFailures: 1,
  reporter: 'line',
  expect: { timeout: 10_000 },
  use: { baseURL, serviceWorkers: 'block' },
  webServer: {
    command: `node scripts/serve-prebuilt-frontend.mjs "$QUICK_OUTPUT_DIR/.work/site" ${port} http://127.0.0.1:9`,
    url: baseURL,
    reuseExistingServer: false,
  },
});
