import { fileURLToPath } from 'node:url';

import { runLintSteps } from './run-lint-steps.mjs';

const repository = fileURLToPath(new URL('../', import.meta.url));

await runLintSteps([
  { name: 'docs-index', args: ['scripts/check-doc-index.mjs'] },
  { name: 'process-spawns', args: ['--test', 'scripts/process-spawn-guard.test.mjs'] },
  { name: 'task-api-skill', args: ['--test', '.agents/skills/task-api/scripts/access.test.mjs'] },
  { name: 'product-scenario', args: ['--test', 'scripts/release/product-scenario/test/product-scenario.test.mjs'] },
  // AGT-5031: DEV/PROD identity isolation, dry-run authorization matrix.
  { name: 'environment-identities', args: ['--test', 'deploy/identities/authorization-matrix.test.mjs'] },
], repository);
