import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { defineConfig } from 'vitest/config';

// Used by overlay-cleanup.spec.ts: one worker, one shared page, fixed file order,
// and the setup files that the Angular unit test target really registers.
const frontendRoot = new URL('../../../', import.meta.url);
const workspace = JSON.parse(readFileSync(new URL('angular.json', frontendRoot), 'utf8'));
const { setupFiles } = workspace.projects.frontend.architect.test.options;
const order = ['overlay-leftover.spec.ts', 'next-file.fixture.mjs'];
const position = file => order.findIndex(name => file.moduleId.endsWith(name));

export default defineConfig({
  root: fileURLToPath(frontendRoot),
  test: {
    // The automatic choice hides console output of passing files in agent sessions.
    reporters: ['default'],
    environment: 'jsdom',
    include: order.map(name => `src/testing/overlay-cleanup/${name}`),
    setupFiles: process.env.OVERLAY_CLEANUP_DISABLED === '1'
      ? setupFiles.filter(file => file !== 'src/test-overlay-cleanup.ts')
      : setupFiles,
    pool: 'threads',
    maxWorkers: 1,
    isolate: false,
    sequence: {
      sequencer: class {
        shard(files) { return files; }
        sort(files) { return [...files].sort((a, b) => position(a) - position(b)); }
      },
    },
  },
});
