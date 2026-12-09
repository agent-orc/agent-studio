import { readFileSync } from 'node:fs';

import type { KnipConfig } from 'knip';

const workspace = JSON.parse(readFileSync(new URL('./angular.json', import.meta.url), 'utf8'));
const angularEntries = new Set<string>();
for (const project of Object.values(workspace.projects) as {
  architect: Record<string, {
    options?: { browser?: string; setupFiles?: string[] };
  }>;
}[]) {
  for (const { options } of Object.values(project.architect)) {
    if (options?.browser) angularEntries.add(options.browser);
    for (const setup of options?.setupFiles ?? []) angularEntries.add(setup);
  }
}

export default {
  entry: [
    // Knip's Angular plugin discovers these paths but skips their export analysis.
    ...angularEntries,
    'src/**/*.spec.ts',
    'projects/**/*.spec.ts',
    'e2e/**/*.spec.ts',
    // Playwright loads these paths only in specific run modes.
    'e2e/prebuilt-global-setup.ts',
    'e2e/helpers/job-artifact-reporter.ts',
    // The task-header slots test reads this file as text.
    'src/app/features/task-detail/task-header-slots.ts',
  ],
  project: ['src/**/*.ts', 'projects/**/*.ts', 'e2e/**/*.ts'],
  includeEntryExports: true,
  ignoreExportsUsedInFile: false,
} satisfies KnipConfig;
