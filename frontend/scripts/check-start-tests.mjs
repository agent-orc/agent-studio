#!/usr/bin/env node
/**
 * A start test fails when its component does not start (AGT-5524).
 *
 * Generated start tests once caught every error and logged one of the texts
 * below, so they passed for a broken component. This gate rejects both texts
 * in the spec files under `src` and `projects`. Stub the missing provider or
 * seed the required input instead.
 *
 * Run via `npm run lint:structure`.
 */
import { existsSync, readFileSync, readdirSync } from 'node:fs';
import { join } from 'node:path';

const ROOTS = ['src', 'projects'];
const FORBIDDEN = ['TestBed setup skipped', 'initial render skipped'];

const files = ROOTS.filter((root) => existsSync(root))
  .flatMap((root) => readdirSync(root, { recursive: true, withFileTypes: true }))
  .filter((entry) => entry.isFile() && entry.name.endsWith('.spec.ts'))
  .map((entry) => join(entry.parentPath, entry.name).replaceAll('\\', '/'))
  .sort();

const errors = files.flatMap((file) => readFileSync(file, 'utf8').split('\n')
  .flatMap((line, index) => FORBIDDEN.filter((text) => line.includes(text))
    .map((text) => `${file}:${index + 1} contains "${text}"`)));

if (errors.length > 0) {
  console.error(`\nFound ${errors.length} start test(s) that hide a failure:\n`);
  for (const error of errors) console.error(`  - ${error}`);
  console.error('\nLet creation and rendering fail the test. Stub missing providers and seed required inputs in the spec.\n');
  process.exit(1);
}

console.log(`OK: scanned ${files.length} spec files; no start test hides a failure.`);
