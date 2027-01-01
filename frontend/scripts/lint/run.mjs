import { fileURLToPath } from 'node:url';

import { runLintSteps } from '../../../scripts/run-lint-steps.mjs';
import { lintSteps } from './steps.mjs';

const frontend = fileURLToPath(new URL('../../', import.meta.url));
const [scope = 'all', ...extraArgs] = process.argv.slice(2);
const steps = lintSteps(scope);

const selected = scope === 'all' ? steps : steps.filter((step) => step.groups.includes(scope));
if (selected.length === 0) {
  console.error(`Unknown lint scope: ${scope}`);
  process.exitCode = 1;
} else {
  selected.at(-1).args.push(...extraArgs);
  await runLintSteps(selected, frontend);
}
