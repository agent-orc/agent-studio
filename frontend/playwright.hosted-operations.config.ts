import { defineConfig } from '@playwright/test';

const origin = 'http://127.0.0.1:4038';

export default defineConfig({
  testDir: './e2e/prototype',
  testMatch: 'hosted-operations.spec.ts',
  workers: 1,
  use: { baseURL: origin },
  webServer: {
    command: 'python3 -m http.server 4038 --bind 127.0.0.1 --directory dist/hosted-operations-mockup/browser',
    url: origin,
    reuseExistingServer: false,
  },
});
