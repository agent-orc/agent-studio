#!/usr/bin/env node
// Usage: node scripts/lint/template-lint/cli.mjs [paths...]
// Lints Angular templates under the paths (default: the `npm run lint`
// directories), prints the findings and exits 1 when any error was found.
import path from 'node:path';

import { DEFAULT_PATHS, lintTemplates } from './index.mjs';

const paths = process.argv.slice(2);
const results = lintTemplates({ paths: paths.length ? paths : DEFAULT_PATHS });

let errors = 0;
let warnings = 0;
for (const { filePath, messages, errorCount, warningCount } of results) {
  errors += errorCount;
  warnings += warningCount;
  console.log(`\n${path.relative(process.cwd(), filePath)}`);
  for (const { line, column, severity, message, ruleId } of messages) {
    console.log(`  ${line}:${column}  ${severity === 2 ? 'error' : 'warning'}  ${message}  ${ruleId ?? ''}`.trimEnd());
  }
}
const total = errors + warnings;
if (total > 0) {
  console.log(`\n${total} problem${total === 1 ? '' : 's'} (${errors} error${errors === 1 ? '' : 's'}, ${warnings} warning${warnings === 1 ? '' : 's'})`);
} else {
  console.log('Angular templates: no problems found.');
}
process.exitCode = errors > 0 ? 1 : 0;
